using System.Text;
using FastFiles.Core.Operations;

namespace FastFiles.Core;

/// <summary>A Ctrl+K result is optional. Never truncate a previous result or follow a link to another file.</summary>
public static class MeasurementReport
{
    internal const int Slots = 16;
    private const int MaxBytes = 64 * 1024;

    public static string? Save(string? localData, string text) =>
        OperatingSystem.IsWindows() ? Save(localData, text, name =>
            LocalStateFiles.Open(localData!, name, create: true, prepareFolder: true)) : null;

    internal static string? Save(string? localData, string text, Func<string, Stream> create)
    {
        if (localData is null || !PreviewFile.LocalPath(localData) || text.Length is 0 or > MaxBytes
            || Encoding.UTF8.GetByteCount(text) > MaxBytes) return null;

        var bytes = Encoding.UTF8.GetBytes(text);
        for (var i = 1; i <= Slots; i++)
        {
            var name = i == 1 ? "測速結果.txt" : FormattableString.Invariant($"測速結果 ({i}).txt");
            Stream output;
            try { output = create(name); }
            catch (IOException e) when (unchecked((uint)e.HResult) is 0x80070050 or 0x800700B7 or NtStatus.ObjectNameCollision)
            {
                continue;
            }
            using (output)
            {
                if (output is FileStream file) LocalStateFiles.CheckOutput(file);
                output.Write(bytes);
                if (output is FileStream disk) disk.Flush(flushToDisk: true);
                else output.Flush();
            }
            return Path.Combine(localData, "FastFiles", name);
        }
        return null;
    }
}
