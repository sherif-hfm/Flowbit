namespace Flowbit.BrowserTests.Infrastructure;

/// <summary>
/// A Worker that an acceptance stack started beside its default Worker. Stopping it lets it shut down as the
/// operating system's stop does; killing it ends its process tree at once, as a crash would, so the work it held
/// is left for another Worker's lease recovery. The stack's teardown stops every handle still running.
/// </summary>
public sealed class OwnedWorker
{
    private readonly BrowserStackFixture owner;
    private readonly HostedProcess process;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool ended;

    internal OwnedWorker(BrowserStackFixture owner, string name, HostedProcess process)
    {
        this.owner = owner;
        this.process = process;
        Name = name;
    }

    /// <summary>The name its logs and the manifest use, such as <c>worker-3</c>.</summary>
    public string Name { get; }

    /// <summary>The loopback base address of its health and metrics endpoints.</summary>
    public string HealthAddress { get; internal set; } = string.Empty;

    public bool IsRunning => !Volatile.Read(ref ended) && !process.HasExited;

    /// <summary>Whether it ended through <see cref="KillAsync"/>.</summary>
    public bool WasKilled { get; private set; }

    /// <summary>The captured stdout and stderr lines, kept after it ends.</summary>
    public IReadOnlyList<string> OutputLines => process.OutputLines;

    /// <summary>Stops it as <see cref="HostedProcess.StopAsync"/> does. Stopping an ended Worker does nothing.</summary>
    public Task StopAsync() => EndAsync(kill: false);

    /// <summary>Ends its process tree at once on every operating system.</summary>
    public Task KillAsync() => EndAsync(kill: true);

    private async Task EndAsync(bool kill)
    {
        await gate.WaitAsync();
        try
        {
            if (ended)
            {
                return;
            }
            if (kill)
            {
                await process.KillAsync();
                WasKilled = true;
            }
            else
            {
                await process.StopAsync();
            }
            Volatile.Write(ref ended, true);
            await process.DisposeAsync();
        }
        finally
        {
            gate.Release();
        }
        await owner.OnAdditionalWorkerEndedAsync(this, kill);
    }
}
