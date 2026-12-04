using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Engram.Core;

namespace Engram.Integration.Tests;

/// <summary>
/// Slice B of eng-82: <c>start</c>, <c>stop</c>, <c>status</c> and <c>doctor</c> name an unrecorded
/// process that holds the port and does not answer. Invariants 8 to 14 and 17, each named on its test.
/// No test here binds a fixed port: fakes stand in, or a listener on port 0 is read back.
/// </summary>
public class PortHeldTests
{
    private const string Version = "0.1.0";
    private const int Port = 51_234;

    private static readonly PortHolder Holder = new(4321, 1, "/opt/engram/engram serve --port 51234");

    private static readonly DateTimeOffset StartTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly ServerLifecycleTimeouts FastTimeouts = new(
        StartupTimeout: TimeSpan.FromSeconds(5),
        SingleHealthCheckTimeout: TimeSpan.FromMilliseconds(20),
        HealthCheckTimeout: TimeSpan.FromMilliseconds(20),
        TerminateTimeout: TimeSpan.FromMilliseconds(100),
        PollInterval: TimeSpan.FromMilliseconds(5));

    private static readonly HealthCheckOutcome Silent = new(HealthCheckStatus.NoResponse, null);

    private sealed record Rig(
        ServerLifecycle Lifecycle,
        FakeProcessInspector Processes,
        FakeServerHealthChecker Health,
        FakeServerLauncher Launcher,
        FakePortInspector Ports);

    private static Rig CreateRig()
    {
        var processes = new FakeProcessInspector();
        var health = new FakeServerHealthChecker();
        var launcher = new FakeServerLauncher();
        var ports = new FakePortInspector();
        return new Rig(new ServerLifecycle(processes, health, launcher, ports), processes, health, launcher, ports);
    }

    /// <summary>
    /// Invariant 8, the lifecycle half: a free port leaves today's answer alone. Falsify by making
    /// ServerLifecycle.SilentHolder return a holder when the inspector found none.
    /// </summary>
    [Fact]
    public void Status_NoRecord_FreePort_IsStillNotRunning()
    {
        using var sandbox = new SandboxHome();
        var rig = CreateRig();

        var status = rig.Lifecycle.Status(sandbox.Home, Version, FastTimeouts.HealthCheckTimeout, Port);

        Assert.Equal(ServerStatusKind.NotRunning, status.Kind);
        Assert.False(status.ServerIsAlive);
        Assert.Equal(1, rig.Ports.Calls);
    }

    /// <summary>
    /// Invariant 9: a record that matches and answers never consults the port. Falsify by asking
    /// SilentHolder at the top of ServerLifecycle.Status.
    /// </summary>
    [Fact]
    public void Status_RecordedAndAnswering_NeverAsksAboutThePort()
    {
        using var sandbox = new SandboxHome();
        PidFile.Write(sandbox.Home, new PidFileRecord(2, Port, Version, StartTime));
        var rig = CreateRig();
        rig.Ports.ThrowIfAsked = true;
        rig.Processes.SetAlive(2, new ProcessIdentity("/opt/engram/engram", StartTime, StartTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        rig.Health.Enqueue(new HealthCheckOutcome(
            HealthCheckStatus.Healthy, new HealthResponsePayload(2, Port, Version, StartTime)));

        var status = rig.Lifecycle.Status(sandbox.Home, Version, FastTimeouts.HealthCheckTimeout, Port);

        Assert.Equal(ServerStatusKind.Running, status.Kind);
        Assert.Equal(0, rig.Ports.Calls);
    }

    /// <summary>
    /// Invariants 10 and 14: a silent holder with no record is PortHeld, and alive. Falsify by
    /// removing PortHeld from StatusResult.ServerIsAlive (the alive half), or deleting the
    /// SilentHolder call in ServerLifecycle.Unrecorded (the kind half).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Status_SilentHolder_NoUsableRecord_IsPortHeld_AndAlive(bool staleRecord)
    {
        using var sandbox = new SandboxHome();
        if (staleRecord)
        {
            PidFile.Write(sandbox.Home, new PidFileRecord(77, Port, Version, StartTime));
        }

        var rig = CreateRig();
        rig.Ports.Holder = Holder;
        rig.Health.Default = Silent;

        var status = rig.Lifecycle.Status(sandbox.Home, Version, FastTimeouts.HealthCheckTimeout, Port);

        Assert.Equal(ServerStatusKind.PortHeld, status.Kind);
        Assert.Equal(Holder, status.Holder);
        Assert.True(status.ServerIsAlive);
        Assert.Empty(rig.Processes.TerminateCalls);
        Assert.Empty(rig.Processes.KillCalls);
    }

    /// <summary>
    /// Invariant 10, the nearest input that must not match: nothing listening, nothing answering.
    /// A connect-probe detector would call this held; enumeration does not.
    /// </summary>
    [Fact]
    public void Status_NoListener_IsNotPortHeld_EvenThoughNothingAnswers()
    {
        using var sandbox = new SandboxHome();
        var rig = CreateRig();
        rig.Health.Default = Silent;

        var status = rig.Lifecycle.Status(sandbox.Home, Version, FastTimeouts.HealthCheckTimeout, Port);

        Assert.Equal(ServerStatusKind.NotRunning, status.Kind);
    }

    /// <summary>
    /// Invariant 10 against the real inspector and health checker: a listener on port 0 that never
    /// answers HTTP is found by enumeration and named PortHeld, with this process as its holder.
    /// Falsify by making PortInspector.HolderOf return null.
    /// </summary>
    [Fact]
    public void Status_RealListenerThatNeverAnswers_IsPortHeld()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the port inspector answers nothing on Windows");
        using var sandbox = new SandboxHome();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var lifecycle = new ServerLifecycle(
            new ProcessInspector(), new HttpServerHealthChecker(), new FakeServerLauncher(), new PortInspector());

        var status = lifecycle.Status(sandbox.Home, Version, TimeSpan.FromMilliseconds(500), port);

        Assert.Equal(ServerStatusKind.PortHeld, status.Kind);
        Assert.Equal(Environment.ProcessId, status.Holder!.Pid);
    }

    /// <summary>
    /// Invariant 11: a held port launches nothing, writes no record, and returns at once. Falsify by
    /// deleting the SilentHolder check in ServerLifecycle.Start.
    /// </summary>
    [Fact]
    public void Start_PortHeld_LaunchesNothing_WritesNothing_AndReturnsAtOnce()
    {
        using var sandbox = new SandboxHome();
        var rig = CreateRig();
        rig.Ports.Holder = Holder;
        rig.Health.Default = Silent;

        var clock = Stopwatch.StartNew();
        var result = rig.Lifecycle.Start(sandbox.Home, "/opt/engram/engram", Version, Port, FastTimeouts);
        clock.Stop();

        Assert.Equal(StartOutcome.PortHeld, result.Outcome);
        Assert.Equal(0, rig.Launcher.LaunchCount);
        Assert.Null(PidFile.Read(sandbox.Home));
        Assert.Contains("pid 4321", result.Message, StringComparison.Ordinal);
        Assert.Contains("engram serve", result.Message, StringComparison.Ordinal);
        Assert.Empty(rig.Processes.TerminateCalls);
        Assert.Empty(rig.Processes.KillCalls);
        Assert.True(clock.Elapsed < FastTimeouts.StartupTimeout / 2, $"took {clock.Elapsed}");
    }

    /// <summary>
    /// Invariant 11, the record half: a held port leaves a record it cannot vouch for where it was
    /// only if Start would have left it anyway — a live, token-matched record is never deleted here.
    /// </summary>
    [Fact]
    public void Start_PortHeld_DeletesNoLiveRecord()
    {
        using var sandbox = new SandboxHome();
        var rig = CreateRig();
        rig.Ports.Holder = Holder;
        rig.Health.Default = Silent;

        // No record at all: the case the incident left behind.
        rig.Lifecycle.Start(sandbox.Home, "/opt/engram/engram", Version, Port, FastTimeouts);

        Assert.Null(PidFile.Read(sandbox.Home));
        Assert.Equal(0, rig.Launcher.LaunchCount);
    }

    /// <summary>
    /// Invariant 12: a holder that answers, but not as us, is still a stranger. Falsify by treating
    /// any non-Healthy outcome as silent in ServerLifecycle.SilentHolder.
    /// </summary>
    [Fact]
    public void Start_HolderAnsweringAsAStranger_IsStillPortHeldByStranger()
    {
        using var sandbox = new SandboxHome();
        var rig = CreateRig();
        rig.Ports.Holder = Holder;
        rig.Health.Default = new HealthCheckOutcome(HealthCheckStatus.Unrecognized, null);

        var result = rig.Lifecycle.Start(sandbox.Home, "/opt/engram/engram", Version, Port, FastTimeouts);

        Assert.Equal(StartOutcome.PortHeldByStranger, result.Outcome);
        Assert.Null(PidFile.Read(sandbox.Home));
    }

    /// <summary>
    /// Invariant 13: stop, and restart's stop-then-start, never signal an unrecorded holder. Falsify
    /// by adding processInspector.Kill(holder.Pid) to ServerLifecycle.NothingRecorded.
    /// </summary>
    [Fact]
    public void StopAndRestart_NeverSignalAnUnrecordedHolder()
    {
        using var sandbox = new SandboxHome();
        var rig = CreateRig();
        rig.Ports.Holder = Holder;
        rig.Health.Default = Silent;

        var stop = rig.Lifecycle.Stop(sandbox.Home, FastTimeouts, Port);
        var start = rig.Lifecycle.Start(sandbox.Home, "/opt/engram/engram", Version, Port, FastTimeouts);

        Assert.Equal(StopOutcome.PortHeld, stop.Outcome);
        Assert.Contains("pid 4321", stop.Message, StringComparison.Ordinal);
        Assert.Equal(StartOutcome.PortHeld, start.Outcome);
        Assert.Empty(rig.Processes.TerminateCalls);
        Assert.Empty(rig.Processes.KillCalls);
        Assert.Equal(0, rig.Launcher.LaunchCount);
    }

    /// <summary>Invariant 13, the nearest input that must not match: a free port stops nothing, as before.</summary>
    [Fact]
    public void Stop_NoRecord_FreePort_IsStillNothingRunning()
    {
        using var sandbox = new SandboxHome();
        var rig = CreateRig();

        var stop = rig.Lifecycle.Stop(sandbox.Home, FastTimeouts, Port);

        Assert.Equal(StopOutcome.NothingRunning, stop.Outcome);
    }

    /// <summary>
    /// Invariant 8, the doctor half: a free port is Off and does not fail doctor; a held one is
    /// Broken, names the pid, and says how to clear it. Falsify the Off half as in the lifecycle
    /// test; the Broken half by mapping PortHeld to Warn in Diagnostics.CheckServer.
    /// </summary>
    [Fact]
    public void Doctor_FreePortIsOff_HeldPortIsBrokenWithTheKill()
    {
        using var sandbox = new SandboxHome();

        var free = CreateRig();
        var off = ServerRow(sandbox, free.Lifecycle);
        Assert.Equal(DiagnosisState.Off, off.State);

        var held = CreateRig();
        held.Ports.Holder = Holder;
        held.Health.Default = Silent;
        var broken = ServerRow(sandbox, held.Lifecycle);

        Assert.Equal(DiagnosisState.Broken, broken.State);
        Assert.Contains("pid 4321", broken.Detail, StringComparison.Ordinal);
        Assert.Contains("kill -9 4321", broken.Fix, StringComparison.Ordinal);
        Assert.Empty(held.Processes.KillCalls);
    }

    private static Diagnosis ServerRow(SandboxHome sandbox, ServerLifecycle lifecycle) =>
        Diagnostics.Run(
            sandbox.Home,
            _ => null,
            sandbox.Home.Root,
            lifecycle,
            false,
            executablePath: "/nonexistent/engram",
            claudeSettingsPath: Path.Combine(sandbox.Home.Root, "claude-settings.json"))
            .Checks.Single(check => check.Name == "server");
}
