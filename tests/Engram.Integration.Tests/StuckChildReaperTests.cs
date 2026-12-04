using System.Diagnostics;
using Engram.Cli;
using Engram.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace Engram.Integration.Tests;

/// <summary>
/// Slice A of eng-82: the server kills children it forked that never reached exec, and nothing else.
/// Invariants 1 to 5 and 7 of the spec, each named on its test.
/// </summary>
public class StuckChildReaperTests
{
    private const int Self = 100;
    private const string OurPath = "/opt/engram/engram";

    private static readonly TimeSpan Old = TimeSpan.FromMinutes(5);

    /// <summary>Invariant 1. Falsify by deleting the ParentPid comparison in StuckChildReaper.Sweep.</summary>
    [Fact]
    public void OurPath_ButAnotherParent_IsLeftAlone()
    {
        var table = new FakeChildTable { Children = { new ChildProcess(200, ParentPid: 999, OurPath, Old) } };

        StuckChildReaper.Sweep(table, _ => { });

        Assert.Empty(table.Killed);
    }

    /// <summary>Invariant 2. Falsify by deleting the path comparison in StuckChildReaper.Sweep.</summary>
    [Theory]
    [InlineData("/usr/bin/git")]
    [InlineData("/opt/engram/engram-roslyn")]
    public void AChildThatExeced_SurvivesHoweverOld(string path)
    {
        var table = new FakeChildTable { Children = { new ChildProcess(201, Self, path, TimeSpan.FromDays(3)) } };

        StuckChildReaper.Sweep(table, _ => { });

        Assert.Empty(table.Killed);
    }

    /// <summary>
    /// Invariant 3, at and below the boundary. Falsify by changing <c>age &lt;= MinimumAge</c> to
    /// <c>age &lt; TimeSpan.Zero</c> in StuckChildReaper.Sweep.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(9_999)]
    [InlineData(10_000)]
    public void AYoungChild_Survives_SamePathOrNot(int ageMilliseconds)
    {
        var age = TimeSpan.FromMilliseconds(ageMilliseconds);
        var table = new FakeChildTable
        {
            Children =
            {
                new ChildProcess(202, Self, OurPath, age),
                new ChildProcess(203, Self, "/usr/bin/git", age),
            },
        };

        StuckChildReaper.Sweep(table, _ => { });

        Assert.Empty(table.Killed);
    }

    /// <summary>Invariant 4, the rule half: one sweep kills the stuck child and says so.</summary>
    [Fact]
    public void AStuckChild_IsKilledOnTheNextSweep_AndLogged()
    {
        var table = new FakeChildTable
        {
            Children =
            {
                new ChildProcess(204, Self, OurPath, TimeSpan.FromMilliseconds(10_001)),
                new ChildProcess(205, Self, "/usr/bin/git", Old),
            },
        };
        var warnings = new List<string>();

        StuckChildReaper.Sweep(table, warnings.Add);

        Assert.Equal([204], table.Killed);
        Assert.Contains(warnings, line => line.Contains("pid 204", StringComparison.Ordinal));
    }

    /// <summary>
    /// A child whose path or age could not be read is never touched: unknown is not "ours" and not "old".
    /// </summary>
    [Fact]
    public void AChildThatCannotBeRead_IsLeftAlone()
    {
        var table = new FakeChildTable
        {
            Children =
            {
                new ChildProcess(206, Self, ExecutablePath: null, Old),
                new ChildProcess(207, Self, OurPath, Age: null),
            },
        };

        StuckChildReaper.Sweep(table, _ => { });

        Assert.Empty(table.Killed);
    }

    /// <summary>
    /// Invariant 4, the signal half, against the real table and a real child: SIGKILL, never SIGTERM.
    /// The child ignores TERM, as the stuck fork child did. Falsify by making the platform table's
    /// Kill send PosixSignal.SendTerminate.
    /// </summary>
    [Fact]
    public void TheRealTable_KillsWithSigkill_AChildThatIgnoresSigterm()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "no fork on Windows");
        var table = StuckChildReaper.ForCurrentPlatform()!;

        // A shell that ignores TERM and blocks in a builtin, so it forks nothing that could outlive it.
        using var child = Process.Start(
            new ProcessStartInfo("/bin/sh", ["-c", "trap '' TERM; read line"]) { RedirectStandardInput = true })!;
        try
        {
            var listed = WaitForChild(table, child.Id);
            Assert.Equal(Environment.ProcessId, listed.ParentPid);
            Assert.NotEqual(table.SelfExecutablePath, listed.ExecutablePath);
            Assert.NotNull(listed.Age);

            table.Kill(child.Id);

            Assert.True(child.WaitForExit(5_000), "the child outlived the reaper's signal");
            Assert.Equal(128 + 9, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                child.WaitForExit();
            }
        }
    }

    /// <summary>
    /// Invariant 5: a failing listing kills nothing and ends nothing; the next sweep still runs.
    /// Falsify by deleting the catch around the sweep in StuckChildReaperService.ExecuteAsync.
    /// </summary>
    [Fact]
    public async Task AFailingSweep_DoesNotEndTheService()
    {
        var table = new FakeChildTable
        {
            FailuresBeforeListing = 2,
            Children = { new ChildProcess(208, Self, OurPath, Old) },
        };
        using var lifetime = FakeLifetime.AlreadyStarted();
        using var service = new StuckChildReaperService(
            table, lifetime, NullLogger<StuckChildReaperService>.Instance, TimeSpan.FromMilliseconds(10));

        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var deadline = Stopwatch.StartNew();
            while (table.Killed.Count == 0 && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }

            // The fake keeps listing a child after it is killed, so a later sweep may kill it again.
            Assert.NotEmpty(table.Killed);
            Assert.All(table.Killed, pid => Assert.Equal(208, pid));
            Assert.True(table.ListCalls > 2);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Slice C for the reaper: a serve that never bound sweeps nothing. Falsify by deleting the
    /// ServerStarted gate in StuckChildReaperService.ExecuteAsync.
    /// </summary>
    [Fact]
    public async Task BeforeTheServerStarted_TheReaperSweepsNothing()
    {
        var table = new FakeChildTable { Children = { new ChildProcess(209, Self, OurPath, Old) } };
        using var lifetime = new FakeLifetime();
        using var service = new StuckChildReaperService(
            table, lifetime, NullLogger<StuckChildReaperService>.Instance, TimeSpan.FromMilliseconds(10));

        await service.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, table.ListCalls);
        Assert.Empty(table.Killed);
    }

    /// <summary>
    /// Invariant 7: nothing reachable from the reaper may launch a process. Falsify by adding
    /// <c>Process.Start("ps")</c> anywhere in either file.
    /// </summary>
    [Fact]
    public void TheReaper_NeverLaunchesAProcess()
    {
        var root = RepoRoot();
        string[] files =
        [
            Path.Combine(root, "src", "Engram.Core", "StuckChildReaper.cs"),
            Path.Combine(root, "src", "Engram.Cli", "StuckChildReaperService.cs"),
            Path.Combine(root, "src", "Engram.Cli", "ServerStarted.cs"),
        ];
        string[] forbidden = ["Process.Start(", "ProcessStartInfo", "lsof", "pgrep", "\"ps\"", "UseShellExecute"];

        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var word in forbidden)
            {
                Assert.False(
                    text.Contains(word, StringComparison.Ordinal),
                    $"{Path.GetFileName(file)} mentions {word}; the reaper runs in serve and may not fork");
            }
        }
    }

    /// <summary>
    /// Slice A for the sidecar: one a signal ended is a failed analysis, never an empty one. Falsify
    /// by deleting the DiedBySignal check in RoslynSidecar.Analyze.
    /// </summary>
    [Fact]
    public void AKilledSidecar_IsAFailedAnalysis()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "no signals on Windows");
        using var sandbox = new SandboxHome();
        var sidecar = SignalDyingExecutable.Create(sandbox.Home.Root, "engram-roslyn");

        var result = RoslynSidecar.Analyze(sidecar, [("a.cs", "class A {}")], TimeSpan.FromSeconds(10));

        Assert.Null(result);
    }

    /// <summary>
    /// Slice A for git: a listing a signal ended is partial, never an empty complete one. Falsify by
    /// deleting the DiedBySignal throw in GitFileLister.List.
    /// </summary>
    [Fact]
    public void AKilledGit_IsAPartialScan()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "no signals on Windows");
        using var sandbox = new SandboxHome();
        var repo = Path.Combine(sandbox.Home.Root, "repo");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "a.cs"), "class A {}\n");
        var git = SignalDyingExecutable.Create(sandbox.Home.Root, "git");

        var scan = RepoScanner.Scan(repo, IndexingSettings.Default, new GitFileLister(git));

        Assert.Equal(ScanStop.ListingFailed, scan.Stop);
        Assert.True(scan.Truncated);
        Assert.Empty(scan.Files);
    }

    /// <summary>
    /// The nearest input that must not match: git exiting 128 on its own (not a checkout) is not a
    /// signal, and still falls back to the walk.
    /// </summary>
    [Fact]
    public void GitsOwnFatalExit_IsNotASignal()
    {
        Assert.False(ChildExit.DiedBySignal(128));
        Assert.False(ChildExit.DiedBySignal(1));
        Assert.True(ChildExit.DiedBySignal(137));
    }

    private static ChildProcess WaitForChild(IChildProcessTable table, int pid)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (table.ListChildren().FirstOrDefault(child => child.Pid == pid) is { } found)
            {
                return found;
            }

            Thread.Sleep(20);
        }

        throw new InvalidOperationException($"pid {pid} never appeared among this process's children");
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Engram.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not locate Engram.sln.");
    }

    private sealed class FakeChildTable : IChildProcessTable
    {
        public List<ChildProcess> Children { get; } = [];

        public List<int> Killed { get; } = [];

        public int FailuresBeforeListing { get; set; }

        public int ListCalls { get; private set; }

        public int SelfPid => Self;

        public string? SelfExecutablePath => OurPath;

        public IReadOnlyList<ChildProcess> ListChildren()
        {
            ListCalls++;
            if (FailuresBeforeListing-- > 0)
            {
                throw new IOException("listing failed");
            }

            return Children;
        }

        public void Kill(int pid) => Killed.Add(pid);
    }
}
