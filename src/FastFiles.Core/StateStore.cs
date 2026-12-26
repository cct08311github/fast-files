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

    public Session Load(out StateRead result)
    {
        var session = Read(out result);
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
        _askedText = text;
        var number = Interlocked.Increment(ref _asked);
        return Task.Run(() => Write(text, number));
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
                catch (FileNotFoundException) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
                _keepOld = false;
            }
            if (!Settings.TryWrite(file, text)) return;
            _written = text;
            _failed = false;
        }
    }

    /// <summary>Removes everything that was kept, and writes no more. False when the file or its copy is still there.</summary>
    public bool Forget()
    {
        lock (_writing)
        {
            _forgotten = true;
            Delete(file);
            Delete(file + ".bak");
            Clean(TimeSpan.Zero);
            return !Path.Exists(file) && !Path.Exists(file + ".bak");
        }
    }

    /// <summary>Removes half-written files of earlier runs: only ordinary files with exactly the names this program makes.</summary>
    public void Clean(TimeSpan olderThan)
    {
        var prefix = Path.GetFileName(file) + ".";
        try
        {
            if (Path.GetDirectoryName(file) is not { } folder || !Directory.Exists(folder)) return;
            foreach (var path in Directory.GetFiles(folder, prefix + "*.tmp"))
            {
                var name = Path.GetFileName(path);
                if (name.Length != prefix.Length + 36 || !name.StartsWith(prefix, StringComparison.Ordinal)
                    || !name.EndsWith(".tmp", StringComparison.Ordinal) || !IsGuidDigits(name.AsSpan(prefix.Length, 32))) continue;
                var found = new FileInfo(path);
                if (found.LinkTarget is null && (found.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
                    && DateTime.UtcNow - found.LastWriteTimeUtc >= olderThan) Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsGuidDigits(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (!char.IsAsciiHexDigitLower(c)) return false;
        return true;
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
