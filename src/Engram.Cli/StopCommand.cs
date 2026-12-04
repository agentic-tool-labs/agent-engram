using Engram.Core;

namespace Engram.Cli;

internal static class StopCommand
{
    public static int Run(string? homePath, string[] rest, TextWriter stdout, TextWriter stderr)
    {
        if (rest.Length != 0)
        {
            CliApp.PrintUsage(stderr);
            return 1;
        }

        var home = EngramHome.ResolveFromProcess(homePath);
        var executablePath = ExecutablePath.Current;

        var lifecycle = new ServerLifecycle(
            new ProcessInspector(), new HttpServerHealthChecker(), new ProcessServerLauncher(), new PortInspector());
        var result = lifecycle.Stop(home, ServerLifecycleTimeouts.Default, ServerPort.Resolve(null));

        stdout.WriteLine(result.Message);
        return result.Outcome == StopOutcome.PortHeld ? 1 : 0;
    }
}
