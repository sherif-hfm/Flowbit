using Flowbit.Service.Abstractions;
using Flowbit.Shared.Dtos;

namespace Flowbit.Worker;

/// <summary>
/// Processes one bounded retention batch at a time. Scheduling, the replica
/// fence, and workflow-load checks live in PostgreSQL through the repository.
/// </summary>
public sealed class RetentionCleanupService(
    IServiceScopeFactory scopeFactory,
    WorkerOptions options,
    TimeProvider timeProvider,
    WorkerTelemetry telemetry,
    ILogger<RetentionCleanupService> logger,
    DatabaseSchemaGate? schemaGate = null) : BackgroundService
{
    /// <summary>
    /// After a batch the Worker waits at least this many times as long as the batch took, so
    /// retention uses at most a quarter of one database session and slows down when the database
    /// does, which covers API load that the busy check does not see.
    /// </summary>
    internal const int PauseFactor = 3;

    private readonly string workerId =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var initialized = false;
        var wasPaused = false;
        var executionOptions = new RetentionExecutionOptions
        {
            WorkerId = workerId,
            BatchSize = options.RetentionBatchSize,
            MaxRunnableJobs = options.RetentionMaxRunnableJobs,
            MaxQueueLagSeconds = options.RetentionMaxQueueLagSeconds
        };

        try
        {
            if (schemaGate is not null)
            {
                await schemaGate.WaitUntilReadyAsync(stoppingToken);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = TimeSpan.FromMilliseconds(options.RetentionIdleDelayMilliseconds);
                try
                {
                    // Each call gets fresh policy and run state; the retention
                    // repository uses its own small database connection pool.
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var repository = scope.ServiceProvider.GetRequiredService<IRetentionRepository>();
                    if (!initialized)
                    {
                        await repository.InitializeAsync(
                            options.CompletedJobRetentionDays,
                            options.ResolvedIncidentRetentionDays,
                            stoppingToken);
                        var status = await repository.GetAsync(stoppingToken);
                        if (RetentionCategories.KeepsAllHistoryForever(status.Policies))
                        {
                            logger.LogInformation(
                                "Workflow history is kept forever: no retention period is set for workflow events, "
                                + "variable history, node activity, administrative audits, or shared-variable history, "
                                + "so the database grows with every finished instance. Set a period on the Retention page.");
                        }
                        initialized = true;
                    }

                    var result = await repository.ProcessBatchAsync(executionOptions, stoppingToken);
                    telemetry.RecordRetention(result);
                    if (result.IsPaused != wasPaused)
                    {
                        logger.LogInformation(
                            "Retention cleanup {State}. {Message}",
                            result.IsPaused ? "paused" : "resumed",
                            result.Message);
                        wasPaused = result.IsPaused;
                    }
                    if (result.DeletedRows > 0)
                    {
                        logger.LogDebug("Retention cleanup deleted {Rows} rows in one batch.", result.DeletedRows);
                    }

                    if (result.HasActiveRun && !result.IsPaused)
                    {
                        delay = BatchPause(options.RetentionBatchDelayMilliseconds, result.WorkMilliseconds);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    telemetry.RecordRetentionFailure();
                    logger.LogWarning(exception, "Retention cleanup could not complete its batch; it will retry.");
                }

                await Task.Delay(delay, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown; unfinished database work remains resumable.
        }
    }

    /// <summary>The longer of the configured delay and <see cref="PauseFactor"/> times the batch's work.</summary>
    internal static TimeSpan BatchPause(int delayMilliseconds, long workMilliseconds) =>
        TimeSpan.FromMilliseconds(Math.Max(delayMilliseconds, Math.Min(PauseFactor * workMilliseconds, 300_000)));
}
