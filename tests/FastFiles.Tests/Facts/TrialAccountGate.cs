namespace FastFiles.Tests.Facts;

internal static class TrialAccountGate
{
    // STATUS_DLL_INIT_FAILED only. The original sample location must still be verifiably unused.
    internal static bool MayTry(uint exit, bool hosted, Func<string, string?> read, Func<bool> unused) =>
        exit == 0xc0000142 && hosted
        && read("GITHUB_REPOSITORY_ID") == "1509793838"
        && read("RUNNER_OS") == "Windows"
        && read("GITHUB_JOB") == "build"
        && read("GITHUB_WORKFLOW") == "Windows build"
        && read("FASTFILES_SYSTEM_TESTS") == "1"
        && unused();
}
