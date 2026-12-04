using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Engram.Core;

/// <summary>A child of this process as the kernel reports it.</summary>
/// <param name="ExecutablePath">Null when it could not be read; such a child is never touched.</param>
/// <param name="Age">How long ago the kernel started it; null when it could not be read.</param>
public sealed record ChildProcess(int Pid, int ParentPid, string? ExecutablePath, TimeSpan? Age);

/// <summary>This process's direct children, and the one signal the reaper may send them.</summary>
/// <remarks>
/// Behind an interface so the rule in <see cref="StuckChildReaper"/> is driven by a fake at tier 2.
/// Every implementation is read-only apart from <see cref="Kill"/>, and none may fork: it runs inside
/// <c>engram serve</c>, where a fork is the failure being contained.
/// </remarks>
public interface IChildProcessTable
{
    int SelfPid { get; }

    /// <summary>This process's own executable path, read the same way a child's is.</summary>
    string? SelfExecutablePath { get; }

    IReadOnlyList<ChildProcess> ListChildren();

    /// <summary>SIGKILL.</summary>
    void Kill(int pid);
}

/// <summary>
/// Kills children of <c>engram serve</c> that were forked and never reached <c>exec</c> (eng-82).
/// </summary>
/// <remarks>
/// <para>A child stuck between <c>fork</c> and <c>exec</c> keeps this process's executable path, its
/// command line and its listening socket. Measured in the incident: it outlived the server by days and
/// held the port, so every later start failed to bind while <c>status</c> said "not running". It also
/// blocks the parent: launching a process waits for the child to <c>exec</c>, and every other launch
/// in the process queues behind it. Measured with a <c>pthread_atfork</c> child handler that never
/// returns: the launch returned only once the child was killed, as a process with exit code 137, and
/// a second launch on another thread finished at the same instant.</para>
///
/// <para>The rule is narrow on purpose. Only a direct child; only one whose executable path equals
/// ours, since a child that has exec'd git or the sidecar has a different one; only one older than
/// <see cref="MinimumAge"/>, since every healthy fork is in that state for microseconds. Then
/// SIGKILL, never SIGTERM: a child stuck in the allocator's fork handler ignored SIGTERM.</para>
/// </remarks>
public static class StuckChildReaper
{
    public static readonly TimeSpan MinimumAge = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(5);

    /// <summary>One pass. Returns the children it killed.</summary>
    public static IReadOnlyList<ChildProcess> Sweep(IChildProcessTable table, Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(warn);

        var selfPath = table.SelfExecutablePath;
        if (string.IsNullOrEmpty(selfPath))
        {
            return [];
        }

        var killed = new List<ChildProcess>();
        foreach (var child in table.ListChildren())
        {
            if (child.ParentPid != table.SelfPid
                || !string.Equals(child.ExecutablePath, selfPath, StringComparison.Ordinal)
                || child.Age is not { } age
                || age <= MinimumAge)
            {
                continue;
            }

            table.Kill(child.Pid);
            killed.Add(child);
            warn(
                $"Killed child pid {child.Pid.ToString(CultureInfo.InvariantCulture)}, "
                + $"{age.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)} s old, "
                + "which was forked by this server and never reached exec.");
        }

        return killed;
    }

    /// <summary>The table for this platform, or null where there is nothing to reap (Windows has no fork).</summary>
    public static IChildProcessTable? ForCurrentPlatform()
    {
        if (OperatingSystem.IsMacOS())
        {
            return new MacChildProcessTable();
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxChildProcessTable();
        }

        return null;
    }
}

/// <summary>Whether a child's exit code means a signal ended it.</summary>
/// <remarks>
/// .NET reports a signalled child as 128 + the signal number, so a child killed before <c>exec</c>
/// reads 137. git's own fatal exit is 128 exactly, which is why the bound is strict.
/// </remarks>
internal static class ChildExit
{
    public static bool DiedBySignal(int exitCode) =>
        !OperatingSystem.IsWindows() && exitCode is > 128 and <= 128 + 64;
}

internal sealed partial class MacChildProcessTable : IChildProcessTable
{
    private const int PathMax = 4096;

    public int SelfPid { get; } = Environment.ProcessId;

    public string? SelfExecutablePath => PathOf(SelfPid);

    public IReadOnlyList<ChildProcess> ListChildren()
    {
        var buffer = new int[1024];
        var returned = proc_listchildpids(SelfPid, buffer, buffer.Length * sizeof(int));
        if (returned <= 0)
        {
            return [];
        }

        // Whether the return is a count or a byte length differs between libproc versions; zeros past
        // the real entries are filtered either way.
        var children = new List<ChildProcess>();
        foreach (var pid in buffer.AsSpan(0, Math.Min(returned, buffer.Length)))
        {
            if (pid > 0)
            {
                children.Add(new ChildProcess(pid, SelfPid, PathOf(pid), AgeOf(pid)));
            }
        }

        return children;
    }

    public void Kill(int pid) => PosixSignal.SendKill(pid);

    private static string? PathOf(int pid)
    {
        var buffer = new byte[PathMax];
        var length = proc_pidpath(pid, buffer, (uint)buffer.Length);
        return length <= 0 ? null : Encoding.UTF8.GetString(buffer, 0, length);
    }

    // The same start-time read ProcessStartToken uses on macOS. Age against the wall clock is the one
    // exception D42 does not otherwise allow: a forward clock step larger than the 10 s bound could age a
    // healthy fork past it, but a healthy fork is pre-exec for microseconds, so it is accepted here.
    private static TimeSpan? AgeOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return DateTime.Now - process.StartTime;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    [LibraryImport("libproc")]
    private static partial int proc_listchildpids(int ppid, [Out] int[] buffer, int bufferSize);

    [LibraryImport("libproc")]
    private static partial int proc_pidpath(int pid, [Out] byte[] buffer, uint bufferSize);
}

internal sealed partial class LinuxChildProcessTable : IChildProcessTable
{
    private const int ClockTicksName = 2; // _SC_CLK_TCK

    private static readonly Lazy<long> ClockTicks = new(() => sysconf(ClockTicksName));

    public int SelfPid { get; } = Environment.ProcessId;

    public string? SelfExecutablePath => PathOf("/proc/self");

    public IReadOnlyList<ChildProcess> ListChildren()
    {
        var uptime = Uptime();
        var children = new List<ChildProcess>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            string stat;
            try
            {
                stat = File.ReadAllText(Path.Combine(directory, "stat"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (ParentOf(stat) != SelfPid)
            {
                continue;
            }

            TimeSpan? age = null;
            if (uptime is { } up
                && ClockTicks.Value > 0
                && ulong.TryParse(ProcessStartToken.ParseStarttime(stat), CultureInfo.InvariantCulture, out var ticks))
            {
                // Both readings count from boot, so no wall clock is involved (D42).
                age = up - TimeSpan.FromSeconds((double)ticks / ClockTicks.Value);
            }

            children.Add(new ChildProcess(pid, SelfPid, PathOf(directory), age));
        }

        return children;
    }

    public void Kill(int pid) => PosixSignal.SendKill(pid);

    private static int? ParentOf(string stat)
    {
        var afterComm = stat.LastIndexOf(')');
        if (afterComm < 0)
        {
            return null;
        }

        var fields = stat[(afterComm + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid)
            ? ppid
            : null;
    }

    private static string? PathOf(string processDirectory)
    {
        try
        {
            return new FileInfo(Path.Combine(processDirectory, "exe")).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static TimeSpan? Uptime()
    {
        try
        {
            var first = File.ReadAllText("/proc/uptime").Split(' ')[0];
            return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(seconds)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [LibraryImport("libc")]
    private static partial long sysconf(int name);
}
