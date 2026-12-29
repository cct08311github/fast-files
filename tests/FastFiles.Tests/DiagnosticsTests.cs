using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class DiagnosticsTests
{
    private const string Folder = @"C:\Grove\Seed";
    private static readonly Version Build = new(1, 2, 3);

    private sealed class Reports
    {
        public readonly ConcurrentDictionary<string, MemoryStream> Files = new();
        public DiagnosticLog Start() => new(Folder, Build, Create);
        public string Read(string name) => Encoding.ASCII.GetString(Files[name].ToArray());

        private Stream Create(string name)
        {
            var file = new MemoryStream();
            if (Files.TryAdd(name, file)) return file;
            file.Dispose();
            throw new IOException("occupied", unchecked((int)0x80070050));
        }
    }

    [Fact]
    public void StartingDoesNotCreateReportsAndOrdinaryErrorsCannotCrowdOutCrashes()
    {
        var reports = new Reports();
        var log = reports.Start();
        Assert.Empty(reports.Files);
        for (var i = 0; i < 64; i++) Assert.True(log.TryWrite(DiagnosticStage.Copying, code: i));
        Assert.False(log.TryWrite(DiagnosticStage.Copying));
        for (var i = 0; i < 16; i++) Assert.True(log.TryWrite(DiagnosticStage.Startup, crash: true));
        Assert.False(log.TryWrite(DiagnosticStage.Startup, crash: true));
        Assert.False(reports.Start().TryWrite(DiagnosticStage.Preview));
        Assert.False(reports.Start().TryWrite(DiagnosticStage.Startup, crash: true));
        Assert.Equal(80, reports.Files.Count);
        Assert.Contains("code=0x0000003F", reports.Read("error-064.log"));
        Assert.Contains("kind=crash", reports.Read("crash-016.log"));
        Assert.All(reports.Files.Values, file => Assert.InRange(file.ToArray().Length, 1, 1024));
    }

    [Fact]
    public void TheReportKeepsNumbersAndStageButNoNamesOrFreeText()
    {
        var reports = new Reports();
        var error = new FileNotFoundException("example\r\nstage=Settings", @"C:\Grove\ink.txt", new Exception("secret"));
        error.Data["content"] = "outside";
        Assert.True(reports.Start().TryWrite(DiagnosticStage.Browsing, error, 5, line: 31));
        var report = reports.Read("error-001.log");
        Assert.Matches(@"\Autc=\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{7}Z version=1\.2\.3 kind=error stage=Browsing\n"
            + @"code=0x00000005 exception=FileNotFoundException hresult=0x[0-9A-F]{8} reportLine=31\n\z", report);
    }

    [Fact]
    public void InterfaceErrorsWhileClosingAZipDoNotReportItsPathOrName()
    {
        var reports = new Reports();
        var error = new IOException(@"Cannot close C:\Orchard\private-harvest.zip", unchecked((int)0x80070020));
        Assert.True(reports.Start().TryWrite(DiagnosticStage.Interface, error));
        var text = reports.Read("error-001.log");
        Assert.Contains("kind=error stage=Interface", text);
        Assert.Contains("code=0x80070020 exception=IOException", text);
        Assert.DoesNotContain("Orchard", text);
        Assert.DoesNotContain("private-harvest", text);
        Assert.DoesNotContain(".zip", text);
    }

    private sealed class SecretName : Exception
    {
        public override string Message => throw new InvalidOperationException();
        public override string StackTrace => throw new InvalidOperationException();
        public override string ToString() => throw new InvalidOperationException();
    }

    [Fact]
    public void AnUnknownExceptionCannotSupplyItsOwnNameMessageOrStack()
    {
        var reports = new Reports();
        Assert.True(reports.Start().TryWrite((DiagnosticStage)(-1), new SecretName(), crash: true, line: -1));
        var text = reports.Read("crash-001.log");
        Assert.Contains("kind=crash stage=Unknown", text);
        Assert.Contains("exception=other", text);
        Assert.Contains("reportLine=0", text);
        Assert.DoesNotContain("SecretName", text);
    }

    [Fact]
    public void ASystemErrorUsesItsNativeNumberAndAnOrdinaryExceptionItsHResult()
    {
        var reports = new Reports();
        var log = reports.Start();
        Assert.True(log.TryWrite(DiagnosticStage.Shell, new Win32Exception(123, "sample")));
        Assert.Contains("code=0x0000007B exception=Win32Exception", reports.Read("error-001.log"));
        Assert.True(log.TryWrite(DiagnosticStage.Moving, new IOException("sample", unchecked((int)0x80070020))));
        Assert.Contains("code=0x80070020 exception=IOException", reports.Read("error-002.log"));
    }

    [Fact]
    public void OnlyProgramMethodsRemainFromAThrownStack()
    {
        var reports = new Reports();
        var error = Assert.Throws<InvalidOperationException>(() => Launching.Lines(Folder, ["bad:name"]));
        Assert.True(reports.Start().TryWrite(DiagnosticStage.Shell, error));
        var report = reports.Read("error-001.log");
        Assert.Contains("at=FastFiles.Core.Launching.Lines", report);
        Assert.DoesNotContain("Tests", report);
        Assert.DoesNotContain(".cs", report);
        Assert.DoesNotContain("bad:name", report);
    }

    [Theory]
    [InlineData("FastFiles", "FastFiles.App.Program", "Main", true)]
    [InlineData("FastFiles.Core, Version=1.2.3.0", "FastFiles.Core.PreviewFile", "Read", true)]
    [InlineData("FastFiles.Shell", "FastFiles.Shell.Program", "Main", true)]
    [InlineData("Elsewhere", "FastFiles.Core.Reader", "Read", false)]
    [InlineData("FastFiles.Core", "FastFiles.App.Reader", "Read", false)]
    [InlineData("FastFiles.Core.Extra", "FastFiles.Core.Reader", "Read", false)]
    [InlineData("FastFiles.Core", "FastFiles.Core.Reader", "Read\nother", false)]
    [InlineData("FastFiles.Core", "FastFiles.Core.Reader", @"C:\Grove\ink", false)]
    [InlineData("FastFiles.Core", "FastFiles.Core.Reader[External]", "Read", false)]
    [InlineData(null, null, null, false)]
    public void MethodMetadataMustBeFromTheRightAssembly(string? assembly, string? type, string? method, bool accept) =>
        Assert.Equal(accept, DiagnosticLog.OurMethod(assembly, type, method));

    [Fact]
    public void OverlongNamesAreNotTruncatedIntoTheReport()
    {
        Assert.False(DiagnosticLog.OurMethod("FastFiles.Core", "FastFiles.Core.Reader", new string('R', 49)));
        Assert.False(DiagnosticLog.OurMethod("FastFiles.Core", "FastFiles.Core." + new string('R', 81), "Read"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Grove")]
    [InlineData(@"\\grove\seed")]
    [InlineData(@"\\?\C:\Grove")]
    [InlineData(@"C:\Grove\..\Pine")]
    [InlineData(@"C:\Grove:seed")]
    public void InvalidFoldersNeverReachTheWriter(string? folder)
    {
        var called = false;
        var log = new DiagnosticLog(folder, Build, _ => { called = true; return new MemoryStream(); });
        Assert.False(log.TryWrite(DiagnosticStage.Settings, crash: true));
        Assert.False(called);
    }

    [Theory]
    [InlineData(0x80070050u)]
    [InlineData(0x800700B7u)]
    [InlineData(0xC0000035u)]
    public void ANameCollisionOnlyTriesTheNextFixedName(uint status)
    {
        var tried = new List<string>();
        var log = new DiagnosticLog(Folder, Build, name =>
        {
            tried.Add(name);
            if (tried.Count == 1) throw new IOException("occupied", unchecked((int)status));
            return new MemoryStream();
        });
        Assert.True(log.TryWrite(DiagnosticStage.Journal, crash: true));
        Assert.Equal(["crash-001.log", "crash-002.log"], tried);
    }

    [Fact]
    public async Task ConcurrentWritersAndRestartsNeverReplaceAnOccupiedName()
    {
        var reports = new Reports();
        var first = reports.Start();
        Assert.True(first.TryWrite(DiagnosticStage.Preview, code: 999));
        var original = reports.Read("error-001.log");
        var other = reports.Start();
        var writes = Enumerable.Range(0, 96).Select(i => Task.Run(() =>
            (i % 2 == 0 ? first : other).TryWrite(DiagnosticStage.Search, code: i)));
        Assert.Equal(63, (await Task.WhenAll(writes)).Count(ok => ok));
        Assert.Equal(original, reports.Read("error-001.log"));
        Assert.Equal(64, reports.Files.Count);
        Assert.Equal(64, reports.Files.Keys.Select(reports.Read).Distinct().Count());
    }

    private sealed class BrokenStream(string when) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (when == "write") throw new IOException("occupied", unchecked((int)0x80070050));
            base.Write(buffer);
        }

        public override void Flush()
        {
            if (when == "flush") throw new IOException();
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (when == "close" && disposing) throw new InvalidOperationException();
        }
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("open")]
    [InlineData("write")]
    [InlineData("flush")]
    [InlineData("close")]
    public void AFailedReportDoesNotRetryWritesOrReplaceTheOperationError(string when)
    {
        var calls = 0;
        var log = new DiagnosticLog(Folder, Build, _ =>
        {
            calls++;
            return when switch
            {
                "denied" => throw new UnauthorizedAccessException(),
                "open" => throw new IOException(),
                _ => new BrokenStream(when),
            };
        });
        var original = new IOException("operation");
        void Operation()
        {
            try { throw original; }
            catch (IOException error)
            {
                Assert.False(log.TryWrite(DiagnosticStage.Renaming, error));
                throw;
            }
        }
        var caught = Assert.Throws<IOException>(Operation);
        Assert.Same(original, caught);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheWriterCannotChangeTheOperationsLastNativeError(bool fail)
    {
        var log = new DiagnosticLog(Folder, Build, _ =>
        {
            Marshal.SetLastPInvokeError(123);
            return fail ? throw new IOException() : new MemoryStream();
        });
        var previous = Marshal.GetLastPInvokeError();
        try
        {
            Marshal.SetLastPInvokeError(5);
            var written = log.TryWrite(DiagnosticStage.Comparing);
            var actual = Marshal.GetLastPInvokeError();
            Assert.Equal(5, actual);
            Assert.Equal(!fail, written);
        }
        finally { Marshal.SetLastPInvokeError(previous); }
    }

    [Theory]
    [InlineData(true, "crash-001.log")]
    [InlineData(false, "error-001.log")]
    public void RuntimeNotificationsAreRecordedBeforeTheHandlerReturns(bool terminating, string name)
    {
        var reports = new Reports();
        var events = new DiagnosticEvents(reports.Start);
        Assert.Empty(reports.Files);
        events.Unhandled(null, new UnhandledExceptionEventArgs(new IOException(@"C:\Grove\spruce.txt"), terminating));
        var text = reports.Read(name);
        Assert.Contains("stage=Startup", text);
        Assert.Contains("exception=IOException", text);
        Assert.DoesNotContain("spruce", text);
        Assert.DoesNotContain("Grove", text);
        events.Stage = DiagnosticStage.Interface;
        events.Unhandled(null, new UnhandledExceptionEventArgs(new object(), true));
        Assert.Contains("stage=Interface", reports.Read(terminating ? "crash-002.log" : "crash-001.log"));
    }

    [Fact]
    public void TheCrashHandlerCanFailToFindTheProfileOrBeCalledRecursively()
    {
        var calls = 0;
        var args = new UnhandledExceptionEventArgs(new IOException(), true);
        DiagnosticEvents? events = null;
        events = new DiagnosticEvents(() =>
        {
            if (++calls == 1) events!.Unhandled(null, args);
            Marshal.SetLastPInvokeError(222);
            throw new UnauthorizedAccessException();
        });
        Marshal.SetLastPInvokeError(111);
        events.Unhandled(null, args);
        var original = Marshal.GetLastPInvokeError();
        Assert.Equal(111, original);
        Assert.Equal(1, calls);
        events.Unhandled(null, args);
        Assert.Equal(2, calls);
    }

    private sealed class Written(TaskCompletionSource<string> ready) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) ready.TrySetResult(Encoding.ASCII.GetString(ToArray()));
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task ABackgroundFailureIsNotMarkedAsObserved()
    {
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new DiagnosticEvents(() => new DiagnosticLog(Folder, Build, _ => new Written(received)));
        var args = new UnobservedTaskExceptionEventArgs(new AggregateException(new UnauthorizedAccessException("pine.txt")));
        events.Unobserved(null, args);
        var report = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("kind=error stage=Background", report);
        Assert.Contains("exception=UnauthorizedAccessException", report);
        Assert.DoesNotContain("pine", report);
        Assert.False(args.Observed);
    }

    [Fact]
    public async Task ACrashDoesNotWaitForAnOrdinaryReportThatCannotBeWritten()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allow = new ManualResetEventSlim();
        var reports = new Reports();
        var calls = 0;
        var events = new DiagnosticEvents(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                try { allow.Wait(TimeSpan.FromSeconds(10)); }
                finally { released.TrySetResult(); }
                throw new IOException("full");
            }
            return reports.Start();
        });
        try
        {
            events.Report(DiagnosticStage.Copying);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            events.Unhandled(null, new UnhandledExceptionEventArgs(new InvalidOperationException(), true));
            Assert.False(released.Task.IsCompleted);
            Assert.Contains("kind=crash", reports.Read("crash-001.log"));
        }
        finally
        {
            allow.Set();
            await released.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task AReportFailureDoesNotChangeTheRealFolderReadOrItsExplanation()
    {
        using var box = Facts.Sandbox.Create();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new DiagnosticEvents(() =>
        {
            attempted.TrySetResult();
            throw new IOException();
        });
        var missing = Path.Combine(box.Root, "juniper");
        var previous = FolderReader.Read(missing, default, null, default);
        var after = FolderReader.Read(missing, default, null, default, events);
        Assert.NotNull(previous.Problem);
        Assert.Equal(previous.Problem, after.Problem);
        Assert.False(after.Complete);
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(Directory.Exists(missing));
        Assert.True(FolderReader.Read(box.Root, default, null, default, events).Complete);
    }

    [Fact]
    public async Task ForgettingCannotClaimSuccessIfASessionTemporaryFileRemains()
    {
        using var box = Facts.Sandbox.Create();
        var state = Path.Combine(box.Root, "state.txt");
        var temp = state + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var previous = box.File(box.Root, "state.txt.notes.tmp", "unrelated");
        File.WriteAllText(temp, "synthetic");
        if (!OperatingSystem.IsWindows()) File.SetLastWriteTimeUtc(temp, DateTime.UtcNow.AddDays(2));
        var report = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new StateStore(state)
        {
            Reports = new DiagnosticEvents(() => new DiagnosticLog(Folder, Build, _ => new Written(report)))
        };
        using (var held = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(store.Forget());
            Assert.True(File.Exists(temp));
            Assert.Contains("stage=Session", await report.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal("synthetic", File.ReadAllText(temp));
        File.SetLastWriteTimeUtc(temp, DateTime.UtcNow.AddDays(-1));
        Assert.True(store.Forget());
        Assert.False(File.Exists(temp));
        Assert.Equal("unrelated", File.ReadAllText(previous));
    }
}
