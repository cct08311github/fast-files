namespace FastFiles.Tests.Facts;

internal static class TrialAccountGate
{
    // STATUS_DLL_INIT_FAILED only. The original sample location must still be verifiably unused.
    internal static bool MayTry(uint exit, bool hosted, Func<string, string?> read, Func<bool> unused) =>
        exit == 0xc0000142 && IsTestJob(hosted, read) && unused();

    internal static bool IsTestJob(bool hosted, Func<string, string?> read) =>
        hosted
        && read("GITHUB_REPOSITORY_ID") == "1509793838"
        && read("RUNNER_OS") == "Windows"
        && read("GITHUB_JOB") == "build"
        && read("GITHUB_WORKFLOW") == "Windows build"
        && read("FASTFILES_SYSTEM_TESTS") == "1";

    // Native token data starts with one pointer, then a bounded ACL with an eight-byte header.
    internal static int AclLength(ReadOnlySpan<byte> data, long offset)
    {
        if (offset < IntPtr.Size || offset > data.Length - 8 || (offset & 3) != 0) return 0;
        var header = data[(int)offset..];
        var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
        return length >= 8 && length <= header.Length && (length & 3) == 0 ? length : 0;
    }
}
