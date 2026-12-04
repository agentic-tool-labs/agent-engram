using Engram.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Engram.Cli;

/// <summary>
/// Runs <see cref="StuckChildReaper"/> for the life of the server (eng-82).
/// </summary>
/// <remarks>
/// The only code in <c>serve</c> that looks at processes, and it may not launch one. A sweep that throws
/// costs that sweep: letting it out of <c>ExecuteAsync</c> would end the service for the life of the
/// server, the <see cref="WebhookService"/> lesson.
/// </remarks>
internal sealed class StuckChildReaperService(
    IChildProcessTable? table,
    IHostApplicationLifetime lifetime,
    ILogger<StuckChildReaperService> logger,
    TimeSpan? interval = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (table is null || !await ServerStarted.WaitAsync(lifetime, stoppingToken).ConfigureAwait(false))
        {
            return;
        }

        var every = interval ?? StuckChildReaper.SweepInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                StuckChildReaper.Sweep(table, message => logger.LogWarning("{Message}", message));
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                logger.LogWarning(failure, "Child process sweep failed; continuing.");
            }

            try
            {
                await Task.Delay(every, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
