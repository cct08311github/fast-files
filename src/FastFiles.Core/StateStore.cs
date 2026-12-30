namespace FastFiles.Core;

public enum StateRead { Missing, Read, Damaged, Busy }

/// <summary>
/// The file that holds the <see cref="Session"/>. It never replaces a file it could not understand without keeping it
/// once, writes nothing while another program holds it, and has one writer at a time, so that an older state can never
/// land on top of a newer one.
/// </summary>
public sealed class StateStore(string file)
{
    private readonly Lock _writing = new();
    private long _asked;
    private bool _busy, _keepOld, _forgotten;
    private volatile bool _failed;
    private string? _askedText, _written;

    public DiagnosticEvents? Reports { get; init; }

    public Session Load(out StateRead result)
    {
        var session = Read(out result);
        if (result is StateRead.Busy or StateRead.Damaged) Reports?.Report(DiagnosticStage.Session);
        lock (_writing)
        {
            _busy = result == StateRead.Busy;
            _keepOld = result == StateRead.Damaged;
            if (result == StateRead.Read) _askedText = _written = session.Write();
        }
        return session;
    }

    private Session Read(out StateRead result)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > Session.MostBytes)
            {
                result = StateRead.Damaged;
                return new Session();
            }
            using var reader = new StreamReader(stream, Settings.StrictUtf8, detectEncodingFromByteOrderMarks: false);
            var session = Session.Parse(reader.ReadToEnd(), out var understood);
            result = understood ? StateRead.Read : StateRead.Damaged;
            return session;
        }
        catch (System.Text.DecoderFallbackException) { result = StateRead.Damaged; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { result = StateRead.Missing; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { result = StateRead.Busy; }
        return new Session();
    }

    /// <summary>Writes elsewhere and returns at once, unless the text is already there.</summary>
    public Task Save(string text)
    {
        if (text == _askedText && !_failed) return Task.CompletedTask;
        return SaveAndCheck(text);
    }

    /// <summary>Report an explicit save only after this exact view was written. Superseded requests cannot claim it.</summary>
    public Task<bool> SaveAndCheck(string text)
    {
        _askedText = text;
        var number = Interlocked.Increment(ref _asked);
        return Task.Run(() =>
        {
            Write(text, number);
            lock (_writing)
                return !_forgotten && !_failed && number == Interlocked.Read(ref _asked) && text == _written;
        });
    }

    /// <summary>For the end of the program: the text is on the disk when this returns.</summary>
    public void SaveNow(string text)
    {
        _askedText = text;
        Write(text, Interlocked.Increment(ref _asked));
    }

    internal void Write(string text, long number)
    {
        lock (_writing)
        {
            // A newer text is on its way.
            if (_forgotten || number != Interlocked.Read(ref _asked) || text == _written && !_failed) return;
            _failed = true;
            if (_busy)
            {
                Read(out var result);
                if (result == StateRead.Busy) return;
                _busy = false;
                _keepOld = result != StateRead.Missing;
            }
            if (_keepOld)
            {
                try { File.Copy(file, file + ".bak", true); }
                // Also when the folder was removed: there is nothing to keep, and writing makes the folder again.
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Reports?.Report(DiagnosticStage.Session, e);
                    return;
                }
                _keepOld = false;
            }
            if (!Settings.TryWrite(file, text))
            {
                Reports?.Report(DiagnosticStage.Session);
                return;
            }
            _written = text;
            _failed = false;
        }
    }

    /// <summary>Removes everything that was kept, and writes no more. False if any of the files could remain.</summary>
    public bool Forget()
    {
        lock (_writing)
        {
            _forgotten = true;
            var gone = Delete(file);
            gone &= Delete(file + ".bak");
            gone &= RemoveIncomplete(TimeSpan.Zero);
            gone &= !Path.Exists(file) && !Path.Exists(file + ".bak");
            if (!gone) Reports?.Report(DiagnosticStage.Session);
            return gone;
        }
    }

    /// <summary>Removes half-written files of earlier runs: only ordinary files with exactly the names this program makes.</summary>
    public void Clean(TimeSpan olderThan)
    {
        if (!RemoveIncomplete(olderThan)) Reports?.Report(DiagnosticStage.Session);
    }

    private bool RemoveIncomplete(TimeSpan olderThan)
    {
        var prefix = Path.GetFileName(file) + ".";
        var complete = true;
        try
        {
            if (Path.GetDirectoryName(file) is not { Length: > 0 } folder) return false;
            foreach (var path in Directory.GetFiles(folder, prefix + "*.tmp"))
            {
                var name = Path.GetFileName(path);
                if (name.Length != prefix.Length + 36 || !name.StartsWith(prefix, StringComparison.Ordinal)
                    || !name.EndsWith(".tmp", StringComparison.Ordinal) || !IsGuidDigits(name.AsSpan(prefix.Length, 32))) continue;
                var found = new FileInfo(path);
                // For cleaning, a time in the future says nothing about the age, and would keep the file for as long as
                // it is ahead.
                var age = DateTime.UtcNow - found.LastWriteTimeUtc;
                if (found.LinkTarget is null && (found.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
                    && (age >= olderThan || olderThan > TimeSpan.Zero && age < TimeSpan.Zero)) complete &= Delete(path);
                else if (olderThan == TimeSpan.Zero) complete = false;
            }
            return complete;
        }
        catch (DirectoryNotFoundException) { return complete; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsGuidDigits(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (!char.IsAsciiHexDigitLower(c)) return false;
        return true;
    }

    private static bool Delete(string path)
    {
        try { File.Delete(path); return !Path.Exists(path); }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
