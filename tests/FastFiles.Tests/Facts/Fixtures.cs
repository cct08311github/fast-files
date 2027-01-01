using System.Diagnostics;
using System.Runtime.Versioning;

namespace FastFiles.Tests.Facts;

internal sealed class ProcessOutputTimeoutException(Exception? inner = null)
    : InvalidOperationException("The process exited, but standard output or error did not close before the deadline.", inner);

[SupportedOSPlatform("windows")]
internal static class Run
{
    /// <summary>Runs a program of Windows to its end; anything but success is a failure of the test.</summary>
    public static string Program(string file, IEnumerable<string> arguments, params (string Name, string Value)[] environment) =>
        Within(CancellationToken.None, 180_000, file, arguments, environment);

    public static string Within(CancellationToken stop, int milliseconds, string file, IEnumerable<string> arguments,
        params (string Name, string Value)[] environment)
    {
        stop.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment) start.Environment[name] = value;
        // Only the ZIP checks supply a cancellation token. Cleanup commands must still run on cancellation.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(milliseconds);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        // Either pipe can still be in use by a descendant. Observe late read failures independently
        // without waiting for the other pipe or replacing the timeout with a disposal error.
        void ObservePipes()
        {
            foreach (var read in new[] { output, errors })
                _ = read.ContinueWith(static done => { _ = done.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        var exited = false;
        try
        {
            process.WaitForExitAsync(limit.Token).GetAwaiter().GetResult();
            exited = true;
            // Descendants may keep either pipe open. Give them only what remains of the same deadline.
            if (!Task.WaitAll([output, errors], 30_000, limit.Token))
                throw new ProcessOutputTimeoutException();
        }
        catch (OperationCanceledException cancellation) when (limit.IsCancellationRequested)
        {
            var cancelled = stop.IsCancellationRequested;
            ObservePipes();
            Exception failure = cancellation;
            if (!exited)
            {
                // Kill is asynchronous. Wait only for our process. Once it exits we cannot safely
                // identify or reap any surviving descendants by their process IDs.
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception error) { failure = new AggregateException(failure, error); }
                try
                {
                    if (!process.WaitForExit(5_000)) throw new TimeoutException($"{file} did not exit after termination.");
                }
                catch (Exception error) { failure = new AggregateException(failure, error); }
            }
            if (cancelled) throw new OperationCanceledException($"{file} cancelled.", failure, stop);
            if (exited) throw new ProcessOutputTimeoutException(failure);
            throw new InvalidOperationException($"{file} did not finish.", failure);
        }
        catch
        {
            ObservePipes();
            throw;
        }
        var text = output.Result + errors.Result;
        return process.ExitCode == 0 ? text : throw new InvalidOperationException($"{file} failed ({process.ExitCode}): {text}");
    }

    /// <summary>Values reach the script through the environment, so that no path is read as part of the script.</summary>
    public static string PowerShell(string script, params (string Name, string Value)[] environment) =>
        PowerShellWithin(CancellationToken.None, 180_000, script, environment);

    public static string PowerShellWithin(CancellationToken stop, int milliseconds, string script, params (string Name, string Value)[] environment) =>
        Within(stop, milliseconds, @"WindowsPowerShell\v1.0\powershell.exe",
            ["-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference = 'Stop'; " + script], environment);
}

/// <summary>A server share of this computer. Not a real network, but the same way through Windows as one.</summary>
[SupportedOSPlatform("windows")]
internal sealed class SmbShare : IDisposable
{
    private readonly string _name = "fftest" + Guid.NewGuid().ToString("N")[..10];

    public SmbShare(string folder, bool changeOnly)
    {
        var right = changeOnly ? "-ChangeAccess" : "-FullAccess";
        Run.PowerShell($"New-SmbShare -Name $env:FF_SHARE -Path $env:FF_PATH -Temporary {right} " +
            "([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) | Out-Null", ("FF_SHARE", _name), ("FF_PATH", folder));
        Local = folder;
        Unc = @"\\localhost\" + _name;
    }

    public string Local { get; }
    public string Unc { get; }

    /// <summary>The same item by way of the share.</summary>
    public string Of(string local) => local.Length == Local.Length ? Unc : Unc + local[Local.Length..];

    public void Dispose() => Run.PowerShell("Remove-SmbShare -Name $env:FF_SHARE -Force", ("FF_SHARE", _name));
}

/// <summary>A drive letter for a share, as a user maps one.</summary>
[SupportedOSPlatform("windows")]
internal sealed class MappedDrive : IDisposable
{
    public MappedDrive(string share)
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        // From the middle, away from the letters that subst drives of other tests take.
        Drive = Enumerable.Range(0, 10).Select(i => (char)('M' + i)).First(c => !used.Contains(c)) + ":";
        Run.Program("net.exe", ["use", Drive, share, "/persistent:no"]);
    }

    public string Drive { get; }

    public void Dispose() => Run.Program("net.exe", ["use", Drive, "/delete", "/y"]);
}

/// <summary>A small virtual disk in the folder of a test, mounted into a folder there. A drive letter is opt-in.</summary>
[SupportedOSPlatform("windows")]
internal sealed class TestDisk : IDisposable
{
    private readonly string _file, _script;

    public TestDisk(Sandbox box, string fileSystem, int megabytes, bool direct = false, bool vhdx = false)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        _file = Path.Combine(box.Root, $"disk-{id}." + (vhdx ? "vhdx" : "vhd"));
        _script = Path.Combine(box.Root, $"diskpart-{id}.txt");
        Root = box.Folder("mount-" + id);
        try
        {
            List<string> steps =
            [
                $"create vdisk file=\"{_file}\" maximum={megabytes} type=expandable", "attach vdisk",
                "create partition primary", $"format fs={fileSystem} quick label=fftest",
            ];
            if (direct)
            {
                // Assign only to this new volume. DiskPart must fail if the letter was taken meanwhile.
                var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
                var letter = Enumerable.Range(0, 20).Select(i => (char)('Z' - i)).First(c => !used.Contains(c));
                steps.Add($"assign letter={letter}");
                Drive = $@"{letter}:\";
            }
            steps.Add($"assign mount=\"{Root}\"");
            DiskPart([.. steps]);
        }
        catch
        {
            try { Dispose(); }
            // The first failure says more.
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public string Root { get; }
    public string? Drive { get; }
    /// <summary>The file of the disk, for a test that takes the disk away and brings it back.</summary>
    public string Image => _file;

    private void DiskPart(params string[] lines)
    {
        File.WriteAllLines(_script, lines);
        Run.Program("diskpart.exe", ["/s", _script]);
    }

    public void Dispose()
    {
        if (!File.Exists(_file)) return;
        DiskPart($"select vdisk file=\"{_file}\"", "detach vdisk");
        File.Delete(_file);
    }
}

/// <summary>Another drive letter for a folder.</summary>
[SupportedOSPlatform("windows")]
internal sealed class Subst : IDisposable
{
    public Subst(string folder)
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        Drive = Enumerable.Range(0, 20).Select(i => (char)('Z' - i)).First(c => !used.Contains(c)) + ":";
        Run.Program("subst.exe", [Drive, folder]);
    }

    public string Drive { get; }

    public void Dispose() => Run.Program("subst.exe", [Drive, "/D"]);
}
