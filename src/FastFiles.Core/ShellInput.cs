using System.Text;

namespace FastFiles.Core;

/// <summary>One complete request for the Windows shell. No prefix is acted on before EOF.</summary>
public sealed class ShellInput
{
    private ShellInput(string folder, List<string> names) => (Folder, Names) = (folder, names.AsReadOnly());

    public string Folder { get; }
    public IReadOnlyList<string> Names { get; }

    public static ShellInput? Read(Stream source, bool open)
    {
        try
        {
            using var input = new StreamReader(source, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            string? folder = null;
            var names = new List<string>();
            var line = new StringBuilder();
            while (input.Read() is var next and >= 0)
            {
                if (next == '\r')
                {
                    if (input.Read() != '\n') return null;
                }
                else if (next != '\n')
                {
                    if (line.Length >= (folder is null ? Launching.FolderLimit : Launching.NameLimit)) return null;
                    line.Append((char)next);
                    continue;
                }

                var value = line.ToString();
                line.Clear();
                if (folder is null)
                {
                    if (!Launching.CanSendFolder(value)) return null;
                    folder = value;
                }
                else
                {
                    if (names.Count >= (open ? 1 : Launching.MenuLimit) || !Launching.CanSendName(value)) return null;
                    names.Add(value);
                }
            }

            return folder is not null && names.Count != 0 && line.Length == 0 ? new(folder, names) : null;
        }
        catch (Exception e) when (e is DecoderFallbackException or IOException or ObjectDisposedException
            or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
