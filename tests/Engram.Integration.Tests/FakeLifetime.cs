using Microsoft.Extensions.Hosting;

namespace Engram.Integration.Tests;

/// <summary>An application lifetime a test starts by hand, or that is born started.</summary>
internal sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
{
    private readonly CancellationTokenSource started = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationTokenSource stopped = new();

    public CancellationToken ApplicationStarted => started.Token;

    public CancellationToken ApplicationStopping => stopping.Token;

    public CancellationToken ApplicationStopped => stopped.Token;

    /// <summary>For services whose test is not about the gate: the server bound long ago.</summary>
    public static FakeLifetime AlreadyStarted()
    {
        var lifetime = new FakeLifetime();
        lifetime.MarkStarted();
        return lifetime;
    }

    public void MarkStarted() => started.Cancel();

    public void StopApplication() => stopping.Cancel();

    public void Dispose()
    {
        started.Dispose();
        stopping.Dispose();
        stopped.Dispose();
    }
}
