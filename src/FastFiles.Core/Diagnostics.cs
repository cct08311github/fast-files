using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using FastFiles.Core.Operations;

namespace FastFiles.Core;

public enum DiagnosticStage
{
    Unknown, Startup, Browsing, Preview, Planning, Copying, Comparing, Moving, Renaming, CreatingFolder,
    Deleting, Recycling, Restoring, Journal, Settings, Search, Shell, Interface, Shutdown, Background, Clipboard, Session, Menu, MenuExit, Opening, Protection,
}

/// <summary>
/// One new file per failure. No names or text from the user, the file being handled, or the exception.
/// A full set of ordinary reports still leaves space for crashes. Nothing here reopens or removes a report.
/// </summary>
public sealed class DiagnosticLog(string? localData, Version? version)
{
    internal const int ErrorSlots = 64, CrashSlots = 16, MostBytes = 1024;
    private int _errors, _crashes;
    private readonly Func<string, Stream>? _create;

    // Tests supply an in-memory CreateNew. No command line can choose another writer.
    internal DiagnosticLog(string? localData, Version? version, Func<string, Stream> create)
        : this(localData, version) => _create = create;

    /// <summary>Failure to report must never change the outcome of the operation being reported.</summary>
    public bool TryWrite(DiagnosticStage stage, Exception? error = null, int? code = null, bool crash = false,
        [CallerLineNumber] int line = 0)
    {
        var savedError = Marshal.GetLastPInvokeError();
        try
        {
            ref var next = ref (crash ? ref _crashes : ref _errors);
            var limit = crash ? CrashSlots : ErrorSlots;
            if (Volatile.Read(ref next) >= limit || localData is null || !PreviewFile.LocalPath(localData)) return false;
            if (_create is null && !OperatingSystem.IsWindows()) return false;
            var kind = crash ? "crash" : "error";
            var record = Format(kind, stage, error, code, line);
            if (record.Length > MostBytes) return false;

            // The cursor only saves work. CreateNew arbitrates between threads, processes and previous runs.
            // There is no lock for a crashing thread to wait for.
            while (Volatile.Read(ref next) is var index && index < limit)
            {
                var name = FormattableString.Invariant($"{kind}-{index + 1:D3}.log");
                Stream output;
                try
                {
                    if (_create is not null) output = _create(name);
                    else if (OperatingSystem.IsWindows()) output = LocalStateFiles.Open(localData, name, create: true, prepareFolder: true);
                    else return false;
                }
                catch (IOException e) when (unchecked((uint)e.HResult) is 0x80070050 or 0x800700B7 or NtStatus.ObjectNameCollision)
                {
                    Interlocked.CompareExchange(ref next, index + 1, index);
                    continue;
                }
                using (output)
                {
                    Interlocked.CompareExchange(ref next, index + 1, index);
                    if (output is FileStream file && OperatingSystem.IsWindows()) LocalStateFiles.CheckOutput(file);
                    output.Write(record);
                    if (output is FileStream disk) disk.Flush(flushToDisk: true);
                    else output.Flush();
                }
                return true;
            }
        }
        catch (Exception) { } // Even access checks, formatting, a full disk or closing the handle can fail.
        finally { Marshal.SetLastPInvokeError(savedError); }
        return false;
    }

    private byte[] Format(string kind, DiagnosticStage stage, Exception? error, int? code, int line)
    {
        var phase = Enum.GetName(stage) ?? nameof(DiagnosticStage.Unknown);
        code ??= error is Win32Exception native ? native.NativeErrorCode : error?.HResult;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"utc={DateTime.UtcNow:O} version={version?.ToString() ?? "unknown"} kind={kind} stage={phase}\n");
        text.Append(CultureInfo.InvariantCulture, $"code={Hex(code)} exception={Category(error)} hresult={Hex(error?.HResult)} reportLine={Math.Max(line, 0)}\n");
        if (error is not null) AddFrames(text, error);
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    private static string Hex(int? value) => value is int number ? FormattableString.Invariant($"0x{number:X8}") : "none";

    // The class name of an arbitrary exception can itself carry private information.
    internal static string Category(Exception? error) => error switch
    {
        null => "none",
        FileNotFoundException => nameof(FileNotFoundException),
        DirectoryNotFoundException => nameof(DirectoryNotFoundException),
        PathTooLongException => nameof(PathTooLongException),
        UnauthorizedAccessException => nameof(UnauthorizedAccessException),
        IOException => nameof(IOException),
        Win32Exception => nameof(Win32Exception),
        COMException => nameof(COMException),
        ArgumentException => nameof(ArgumentException),
        InvalidOperationException => nameof(InvalidOperationException),
        NotSupportedException => nameof(NotSupportedException),
        TimeoutException => nameof(TimeoutException),
        OperationCanceledException => nameof(OperationCanceledException),
        NullReferenceException => nameof(NullReferenceException),
        OutOfMemoryException => nameof(OutOfMemoryException),
        AggregateException => nameof(AggregateException),
        _ => "other",
    };

    private static void AddFrames(StringBuilder text, Exception error)
    {
        try
        {
            // No source information or reflection over trimmed methods. Names may be absent in a native build.
            var trace = new StackTrace(error, false);
            var kept = 0;
            for (var i = 0; i < Math.Min(trace.FrameCount, 32) && kept < 4; i++)
            {
                if (trace.GetFrame(i) is not { } frame || DiagnosticMethodInfo.Create(frame) is not { } info
                    || !OurMethod(info.DeclaringAssemblyName, info.DeclaringTypeName, info.Name)) continue;
                text.Append("at=").Append(info.DeclaringTypeName).Append('.').Append(info.Name);
                var offset = frame.GetILOffset();
                if (offset >= 0) text.Append(CultureInfo.InvariantCulture, $"+IL{offset:X}");
                text.Append('\n');
                kept++;
            }
        }
        catch (Exception) { } // Keep the stage and reporting line even when the runtime cannot supply frames.
    }

    internal static bool OurMethod(string? assembly, string? type, string? method)
    {
        if (assembly is null || type is not { Length: > 0 and <= 80 } || method is not { Length: > 0 and <= 48 }) return false;
        var comma = assembly.IndexOf(',');
        var prefix = (comma < 0 ? assembly : assembly[..comma]) switch
        {
            "FastFiles.Core" => "FastFiles.Core.",
            "FastFiles" => "FastFiles.App.",
            "FastFiles.Shell" => "FastFiles.Shell.",
            _ => null,
        };
        return prefix is not null && type.StartsWith(prefix, StringComparison.Ordinal)
            && type.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '+' or '<' or '>')
            && method.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '<' or '>');
    }
}
