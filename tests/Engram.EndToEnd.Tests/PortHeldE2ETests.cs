using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Engram.EndToEnd.Tests;

/// <summary>
/// eng-82 against the published binary: a port held by something that never answers, and a serve
/// that cannot bind. Every port here is read back from a listener on port 0; nothing touches 7433.
/// </summary>
public partial class PortHeldE2ETests
{
    /// <summary>
    /// Invariant 15. Falsify by deleting the ServerStarted gate in any of the three services (its
    /// startup line then appears twice), or the wroteServerStart test in ServeCommand (a server-stop
    /// appears).
    /// </summary>
    [Fact]
    public async Task Serve_ThatCannotBind_DoesNoWork_AndLeavesTheLiveServersNotesAlone()
    {
        Assert.SkipUnless(EndToEndBinary.Path is not null, EndToEndBinary.SkipReason);

        using var home = new TestHome();
        EnableWebhook(home.Root);
        var port = FreeTcpPort.Next();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var first = StartServe(home.Root, port);
        try
        {
            Assert.True(await AnswersHealth(port, cancellationToken), "the first serve never answered");
            Assert.True(
                await Settles(() => File.Exists(Path.Combine(home.Root, "indexing.json")), cancellationToken),
                "the first serve never wrote its freshness note");

            var note = Path.Combine(home.Root, "indexing.json");
            var noteBefore = File.ReadAllText(note);
            var noteStamp = File.GetLastWriteTimeUtc(note);
            var embeddingNote = Path.Combine(home.Root, "embedding.json");
            var embeddingBefore = File.Exists(embeddingNote) ? File.ReadAllText(embeddingNote) : null;

            using var second = StartServe(home.Root, port);
            Assert.True(second.WaitForExit(30_000), "a serve that could not bind kept running");
            Assert.NotEqual(0, second.ExitCode);

            Assert.Equal(noteBefore, File.ReadAllText(note));
            Assert.Equal(noteStamp, File.GetLastWriteTimeUtc(note));
            Assert.Equal(embeddingBefore, File.Exists(embeddingNote) ? File.ReadAllText(embeddingNote) : null);

            var telemetry = File.ReadAllLines(Path.Combine(home.Root, "telemetry.jsonl"));
            Assert.Single(telemetry, line => line.Contains("\"kind\":\"server-start\"", StringComparison.Ordinal));
            Assert.DoesNotContain(telemetry, line => line.Contains("\"kind\":\"server-stop\"", StringComparison.Ordinal));

            var log = File.ReadAllText(Path.Combine(home.Root, "engram.log"));
            Assert.Equal(1, Count(log, "IndexFreshnessService: Background indexing is off"));
            Assert.Equal(1, Count(log, "EmbeddingBacklogService: Embeddings are off"));
            Assert.Equal(1, Count(log, "WebhookService: Webhook delivering"));
            Assert.DoesNotContain("Freshened", log, StringComparison.Ordinal);
            Assert.DoesNotContain("Embedded", log, StringComparison.Ordinal);
        }
        finally
        {
            Stop(first);
        }
    }

    /// <summary>
    /// Invariants 11 and 17 from the shipped binary: start names the holder, launches nothing, exits 1
    /// well inside the 10 s startup timeout; status says who holds the port; stop signals nothing.
    /// </summary>
    [Fact]
    public void StartStatusStop_AgainstASilentHolder_NameItAndTouchNothing()
    {
        Assert.SkipUnless(EndToEndBinary.Path is not null, EndToEndBinary.SkipReason);
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the port inspector answers nothing on Windows");

        using var home = new TestHome();
        using var listener = SilentListener(out var port);
        var environment = PortEnvironment(port);
        var holder = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

        var clock = Stopwatch.StartNew();
        var (startExit, _, startErr) = EngramProcess.RunWithStdinAndEnvironment(
            home.Root, null, environment, "start", "--port", port.ToString(CultureInfo.InvariantCulture));
        clock.Stop();

        Assert.Equal(1, startExit);
        Assert.Contains($"held by pid {holder}", startErr, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"start took {clock.Elapsed}");
        Assert.False(File.Exists(Path.Combine(home.Root, "engram.pid")), "start wrote a pid record");

        var (statusExit, statusOut, _) = EngramProcess.RunWithStdinAndEnvironment(home.Root, null, environment, "status");
        Assert.Equal(1, statusExit);
        Assert.Contains($"server: port {port} held by pid {holder}, not answering", statusOut, StringComparison.Ordinal);

        var (stopExit, stopOut, _) = EngramProcess.RunWithStdinAndEnvironment(home.Root, null, environment, "stop");
        Assert.Equal(1, stopExit);
        Assert.Contains($"held by pid {holder}", stopOut, StringComparison.Ordinal);

        var (restartExit, _, _) = EngramProcess.RunWithStdinAndEnvironment(
            home.Root, null, environment, "restart", "--port", port.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(1, restartExit);

        // Still here, and the listener this process holds was never signalled.
        Assert.True(listener.Server.IsBound);
    }

    /// <summary>
    /// Invariant 14 from the shipped binary: a held port counts as a live server, so a rebuild refuses.
    /// Falsify by removing PortHeld from StatusResult.ServerIsAlive.
    /// </summary>
    [Fact]
    public void EmbedRebuild_AgainstASilentHolder_Refuses()
    {
        Assert.SkipUnless(EndToEndBinary.Path is not null, EndToEndBinary.SkipReason);
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the port inspector answers nothing on Windows");

        using var home = new TestHome();
        ConfigureDeadProvider(home.Root);
        using var listener = SilentListener(out var port);

        var (exitCode, _, stderr) = EngramProcess.RunWithStdinAndEnvironment(
            home.Root, null, PortEnvironment(port), "embed", "--rebuild", "--apply");

        Assert.Equal(1, exitCode);
        Assert.Contains("server is running", stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// Invariant 16: with a held port doctor reports Broken, names the kill, and still moves no file
    /// in the home — the port inspection is a read. Falsify by having Diagnostics.CheckServer write
    /// anything into the home.
    /// </summary>
    [Fact]
    public void Doctor_WithAHeldPort_IsBroken_AndWritesNothingIntoTheHome()
    {
        Assert.SkipUnless(EndToEndBinary.Path is not null, EndToEndBinary.SkipReason);
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the port inspector answers nothing on Windows");

        using var home = new TestHome();
        using var listener = SilentListener(out var port);

        var before = Snapshot(home.Root);
        var (exitCode, stdout, _) = EngramProcess.RunWithStdinAndEnvironment(
            home.Root, null, PortEnvironment(port), "doctor", "--offline", "--no-repo");
        var after = Snapshot(home.Root);

        Assert.Equal(1, exitCode);
        Assert.Contains($"kill -9 {Environment.ProcessId}", stdout, StringComparison.Ordinal);
        Assert.Equal(before, after);
    }

    /// <summary>
    /// Invariant 17: no test binds a fixed port. Every TcpListener in the test tree is constructed on
    /// port 0, and no test hands 7433 to a binary. Falsify by changing any listener's port to 7433.
    /// </summary>
    [Fact]
    public void NoTest_BindsTheRealServersPort()
    {
        var root = RepoRoot();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (Match listener in ListenerConstruction().Matches(text))
            {
                Assert.True(
                    listener.Groups["port"].Value.Trim() == "0",
                    $"{Path.GetFileName(file)} constructs a listener on {listener.Groups["port"].Value}; bind port 0 and read it back");
            }

            Assert.False(
                RealPortArgument().IsMatch(text),
                $"{Path.GetFileName(file)} hands port 7433 to a process");
        }
    }

    [GeneratedRegex(@"new (?:System\.Net\.Sockets\.)?TcpListener\([^,()]+(?:\([^)]*\))?,\s*(?<port>[^)]+)\)")]
    private static partial Regex ListenerConstruction();

    [GeneratedRegex("""("--port",\s*"7433"|\["ENGRAM_PORT"\]\s*=\s*"7433")""")]
    private static partial Regex RealPortArgument();

    private static TcpListener SilentListener(out int port)
    {
        // Listens and never accepts: the kernel completes the handshake, nothing ever answers HTTP,
        // which is what the stuck fork child looked like from outside.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    private static Dictionary<string, string?> PortEnvironment(int port) =>
        new() { ["ENGRAM_PORT"] = port.ToString(CultureInfo.InvariantCulture) };

    private static Process StartServe(string home, int port)
    {
        var startInfo = new ProcessStartInfo(EndToEndBinary.Path!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("serve");
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        startInfo.Environment["ENGRAM_HOME"] = home;

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("failed to start serve");
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        return process;
    }

    private static void Stop(Process process)
    {
        if (process.HasExited)
        {
            return;
        }

        process.Kill(entireProcessTree: true);
        process.WaitForExit(10_000);
    }

    private static async Task<bool> AnswersHealth(int port, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            try
            {
                using var response = await client.GetAsync($"http://127.0.0.1:{port}/health", cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(50, cancellationToken);
        }

        return false;
    }

    private static async Task<bool> Settles(Func<bool> condition, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(50, cancellationToken);
        }

        return condition();
    }

    private static int Count(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>A subscriber nothing serves, so the webhook's startup line is the only trace it leaves.</summary>
    private static void EnableWebhook(string root)
    {
        var path = Path.Combine(root, "config.toml");
        var config = File.ReadAllText(path);
        const string Commented = "# url = \"http://127.0.0.1:8787/engram\"";
        Assert.Contains(Commented, config, StringComparison.Ordinal);
        File.WriteAllText(path, config.Replace(Commented, "url = \"http://127.0.0.1:1/engram\"", StringComparison.Ordinal));
    }

    /// <summary>A provider, so the rebuild reaches its server check; the endpoint is never dialled.</summary>
    private static void ConfigureDeadProvider(string root)
    {
        var path = Path.Combine(root, "config.toml");
        var config = File.ReadAllText(path);
        Assert.Contains("provider = \"none\"", config, StringComparison.Ordinal);
        File.WriteAllText(
            path,
            config.Replace(
                "provider = \"none\"",
                "provider = \"ollama\"\nendpoint = \"http://127.0.0.1:1\"\ndim = 8",
                StringComparison.Ordinal));
    }

    private static SortedDictionary<string, string> Snapshot(string root)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(path);
            files[Path.GetRelativePath(root, path)] = $"{info.Length}@{info.LastWriteTimeUtc:O}";
        }

        return files;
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
}
