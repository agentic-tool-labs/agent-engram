using Microsoft.Extensions.Hosting;

namespace Engram.Cli;

/// <summary>The gate every background service in <c>serve</c> waits on before doing anything.</summary>
/// <remarks>
/// Hosted services start before the server binds, so a <c>serve</c> that then fails to bind had already
/// loaded the embedding model, run an index (which forks git) and rewritten the live server's notes
/// (eng-82). <c>ApplicationStarted</c> fires only once the server is accepting requests; a process
/// whose bind fails never sees it, and its services return when shutdown cancels them.
/// </remarks>
internal static class ServerStarted
{
    /// <summary>True once the server is accepting requests; false if it stopped first.</summary>
    public static async Task<bool> WaitAsync(IHostApplicationLifetime lifetime, CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(lifetime);

        if (lifetime.ApplicationStarted.IsCancellationRequested)
        {
            return true;
        }

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult(true));
        using var onStopping = stoppingToken.Register(() => started.TrySetResult(false));
        return await started.Task.ConfigureAwait(false);
    }
}
