using System.Diagnostics;
using System.Globalization;

namespace Engram.Core;

/// <summary>A process listening on a TCP port, as the kernel reports it.</summary>
/// <param name="ParentPid">Null when the platform would not say.</param>
/// <param name="CommandLine">Null when the platform would not say.</param>
public sealed record PortHolder(int Pid, int? ParentPid, string? CommandLine);

/// <summary>Which process, if any, is listening on a port.</summary>
/// <remarks>
/// <para><b>Listener enumeration, never a connect probe.</b> The case this exists for is a child forked
/// by <c>engram serve</c> that stuck before <c>exec</c>: it kept the server's listening socket and never
/// answered on it, so a probe calls the port free while every <c>start</c> fails to bind (eng-82).</para>
///
/// <para><b>Called only from the short-lived CLI, never from <c>serve</c>.</b> The real implementation
/// forks <c>lsof</c> on macOS, and a fork inside the server is the failure being contained.</para>
/// </remarks>
public interface IPortInspector
{
    PortHolder? HolderOf(int port);
}

public sealed class PortInspector : IPortInspector
{
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(5);

    public PortHolder? HolderOf(int port)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return FromLsof(port);
            }

            if (OperatingSystem.IsLinux())
            {
                return FromProcFs(port);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or AggregateException)
        {
            return null;
        }

        return null;
    }

    private static PortHolder? FromLsof(int port)
    {
        var listing = RunTool(
            "lsof", "-nP", $"-iTCP:{port.ToString(CultureInfo.InvariantCulture)}", "-sTCP:LISTEN", "-Fpc");
        if (listing is null)
        {
            return null;
        }

        // -F output is one field per line, each led by its letter; 'p' starts a process set.
        int? pid = null;
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line[0] == 'p' && int.TryParse(line.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                pid = parsed;
                break;
            }
        }

        if (pid is not { } holder)
        {
            return null;
        }

        int? parentPid = null;
        string? commandLine = null;
        var ps = RunTool("ps", "-o", "ppid=", "-o", "command=", "-p", holder.ToString(CultureInfo.InvariantCulture));
        if (ps?.Trim() is { Length: > 0 } row)
        {
            var gap = row.IndexOf(' ', StringComparison.Ordinal);
            var head = gap < 0 ? row : row[..gap];
            if (int.TryParse(head, NumberStyles.None, CultureInfo.InvariantCulture, out var ppid))
            {
                parentPid = ppid;
            }

            commandLine = gap < 0 ? null : row[(gap + 1)..].Trim();
        }

        return new PortHolder(holder, parentPid, commandLine);
    }

    private static string? RunTool(string tool, params string[] arguments)
    {
        var info = new ProcessStartInfo(tool)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info);
        if (process is null)
        {
            return null;
        }

        // Both pipes drain while the bounded wait runs; a synchronous read first would block on a hung
        // tool before the timeout could ever apply.
        _ = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(ToolTimeout) || !stdout.Wait(ToolTimeout))
        {
            process.Kill(entireProcessTree: true);
            return null;
        }

        // lsof exits 1 when nothing matched, which is the ordinary "port is free" answer.
        return process.ExitCode == 0 ? stdout.Result : null;
    }

    private static PortHolder? FromProcFs(int port)
    {
        var inodes = new HashSet<string>(StringComparer.Ordinal);
        CollectListeningInodes("/proc/net/tcp", port, inodes);
        CollectListeningInodes("/proc/net/tcp6", port, inodes);
        if (inodes.Count == 0)
        {
            return null;
        }

        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            if (HoldsSocket(directory, inodes))
            {
                return new PortHolder(pid, ParentOf(directory), CommandLineOf(directory));
            }
        }

        return null;
    }

    private static void CollectListeningInodes(string table, int port, HashSet<string> inodes)
    {
        if (!File.Exists(table))
        {
            return;
        }

        const string Listen = "0A";
        foreach (var line in File.ReadLines(table).Skip(1))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 10 || fields[3] != Listen)
            {
                continue;
            }

            var local = fields[1];
            var colon = local.LastIndexOf(':');
            if (colon >= 0
                && int.TryParse(local.AsSpan(colon + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var localPort)
                && localPort == port)
            {
                inodes.Add(fields[9]);
            }
        }
    }

    private static bool HoldsSocket(string processDirectory, HashSet<string> inodes)
    {
        try
        {
            foreach (var descriptor in Directory.EnumerateFileSystemEntries(Path.Combine(processDirectory, "fd")))
            {
                var target = new FileInfo(descriptor).LinkTarget;
                if (target is not null
                    && target.StartsWith("socket:[", StringComparison.Ordinal)
                    && inodes.Contains(target[8..^1]))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another user's process, or one that exited while we looked.
        }

        return false;
    }

    private static int? ParentOf(string processDirectory)
    {
        try
        {
            var line = File.ReadAllText(Path.Combine(processDirectory, "stat"));
            var afterComm = line.LastIndexOf(')');
            var fields = line[(afterComm + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid)
                ? ppid
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? CommandLineOf(string processDirectory)
    {
        try
        {
            var raw = File.ReadAllText(Path.Combine(processDirectory, "cmdline"));
            var text = raw.Replace('\0', ' ').Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
