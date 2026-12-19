extern alias FlowbitWorker;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Models;
using Flowbit.Shared.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using DatabaseSchemaGate = FlowbitWorker::Flowbit.Worker.DatabaseSchemaGate;
using DatabaseSchemaStatus = FlowbitWorker::Flowbit.Worker.DatabaseSchemaStatus;
using JobDispatcher = FlowbitWorker::Flowbit.Worker.JobDispatcher;
using IJobWakeupSignal = FlowbitWorker::Flowbit.Worker.IJobWakeupSignal;
using WorkerOptions = FlowbitWorker::Flowbit.Worker.WorkerOptions;
using WorkerTelemetry = FlowbitWorker::Flowbit.Worker.WorkerTelemetry;

namespace Flowbit.Tests;

public sealed class WorkerDispatcherTests
{
    [Fact]
    public async Task RepeatsFairAcquisitionRoundsImmediatelyWhileSlotsRemain()
    {
        var leases = Enumerable.Range(1, 4).Select(id => NewLease(id)).ToArray();
        var repository = new DispatcherJobRepository(leases);
        var processor = new BlockingProcessor();
        await using var services = new ServiceCollection()
            .AddSingleton<IWorkflowJobRepository>(repository)
            .AddSingleton<IWorkflowJobProcessor>(processor)
            .BuildServiceProvider();
        using var telemetry = new WorkerTelemetry();
        using var dispatcher = new JobDispatcher(
            services.GetRequiredService<IServiceScopeFactory>(),
            new DelayWakeupSignal(),
            NewOptions(maxConcurrency: 4),
            TimeProvider.System,
            telemetry,
            NullLogger<JobDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await repository.FirstAcquisition.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var started = DateTimeOffset.UtcNow;
        await processor.FourthStarted.Task.WaitAsync(TimeSpan.FromMilliseconds(500));

        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromMilliseconds(500));
        Assert.Equal(4, processor.StartedCount);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CompletedJobRefillsItsSlotWithoutWaitingForThePoll()
    {
        var repository = new DispatcherJobRepository([NewLease(1), NewLease(2)]);
        var processor = new ImmediateProcessor();
        await using var services = NewServices(repository, processor);
        using var telemetry = new WorkerTelemetry();
        var options = NewOptions(maxConcurrency: 1);
        options.PollMilliseconds = 2000;
        using var dispatcher = NewDispatcher(
            services,
            new ChannelWakeupSignal(),
            options,
            telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await processor.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        var starts = processor.StartTimestamps;
        Assert.Equal(2, starts.Length);
        // Without a completion wake-up the second job waits for the 2-second
        // poll even though its slot was free after a few milliseconds.
        Assert.True(
            Stopwatch.GetElapsedTime(starts[0], starts[1]) < TimeSpan.FromMilliseconds(750),
            "The second job must start when the first frees its slot.");
    }

    [Fact]
    public async Task DispatcherWaitsForTheSchemaGateBeforeAcquiring()
    {
        var schemaReady = 0;
        using var gate = new DatabaseSchemaGate(
            _ => Task.FromResult(Volatile.Read(ref schemaReady) == 1
                ? new DatabaseSchemaStatus([], [])
                : new DatabaseSchemaStatus(["20990101000000_Pending"], [])),
            TimeProvider.System,
            NullLogger<DatabaseSchemaGate>.Instance,
            TimeSpan.FromMilliseconds(20));
        var repository = new DispatcherJobRepository([NewLease(1)]);
        var processor = new ImmediateProcessor();
        await using var services = NewServices(repository, processor);
        using var telemetry = new WorkerTelemetry();
        using var dispatcher = NewDispatcher(
            services,
            new DelayWakeupSignal(),
            NewOptions(maxConcurrency: 1),
            telemetry,
            gate);

        await gate.StartAsync(CancellationToken.None);
        await dispatcher.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Equal(0, repository.AcquisitionCount);

        Volatile.Write(ref schemaReady, 1);
        await repository.FirstAcquisition.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);
        await gate.StopAsync(CancellationToken.None);
        Assert.Single(processor.StartTimestamps);
    }

    [Fact]
    public async Task CancelsLocalInvocationOnShortFenceCheckCadence()
    {
        var repository = new DispatcherJobRepository([NewLease(1)])
        {
            LeaseAlive = false
        };
        var processor = new BlockingProcessor();
        await using var services = new ServiceCollection()
            .AddSingleton<IWorkflowJobRepository>(repository)
            .AddSingleton<IWorkflowJobProcessor>(processor)
            .BuildServiceProvider();
        using var telemetry = new WorkerTelemetry();
        using var dispatcher = new JobDispatcher(
            services.GetRequiredService<IServiceScopeFactory>(),
            new DelayWakeupSignal(),
            NewOptions(maxConcurrency: 1),
            TimeProvider.System,
            telemetry,
            NullLogger<JobDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await repository.FirstAcquisition.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var started = DateTimeOffset.UtcNow;
        await processor.Cancelled.Task.WaitAsync(TimeSpan.FromMilliseconds(750));

        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromMilliseconds(750));
        Assert.True(repository.LeaseCheckCount > 0);
        Assert.Equal(0, repository.HeartbeatCount);
        await dispatcher.StopAsync(CancellationToken.None);
        // A lost fence belongs to another replica and is never released.
        Assert.Empty(repository.ReleasedLeases);
    }

    [Fact]
    public async Task RetriesAHeartbeatThatBlocksPastTheCommandTimeout()
    {
        var repository = new DispatcherJobRepository([NewLease(1)])
        {
            BlockHeartbeats = true
        };
        var processor = new BlockingProcessor();
        await using var services = new ServiceCollection()
            .AddSingleton<IWorkflowJobRepository>(repository)
            .AddSingleton<IWorkflowJobProcessor>(processor)
            .BuildServiceProvider();
        using var telemetry = new WorkerTelemetry();
        var options = NewOptions(maxConcurrency: 1);
        options.HeartbeatSeconds = 1;
        using var dispatcher = new JobDispatcher(
            services.GetRequiredService<IServiceScopeFactory>(),
            new DelayWakeupSignal(),
            options,
            TimeProvider.System,
            telemetry,
            NullLogger<JobDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await repository.FirstAcquisition.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await repository.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await repository.SecondHeartbeat.Task.WaitAsync(TimeSpan.FromMilliseconds(750));

        Assert.True(repository.HeartbeatCount >= 2);
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task UnhandledResultReadyFailureRetriesFinalizationAfterADelay()
    {
        var repository = new DispatcherJobRepository(
            [NewLease(1, WorkflowJobStatuses.ResultReady)])
        {
            ReleaseResultReady = true
        };
        await using var services = NewServices(repository, new ThrowingProcessor());
        using var telemetry = new WorkerTelemetry();
        using var dispatcher = NewDispatcher(
            services,
            new DelayWakeupSignal(),
            NewOptions(maxConcurrency: 1),
            telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await repository.RecoveryRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        // The captured result keeps its lease for a database-timed delay
        // instead of being re-leased in a tight loop or re-invoked.
        var release = Assert.Single(repository.ResultReadyReleases);
        Assert.Equal(1, release.Fence.JobId);
        Assert.Equal(TimeSpan.FromSeconds(5), release.RetryAfter);
        Assert.Empty(repository.ScheduledRetries);
        Assert.Empty(repository.OpenedIncidents);
        Assert.Contains(
            "flowbit_worker_finalization_retries_total 1",
            telemetry.ExportPrometheus(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnhandledFailureSchedulesAJitteredRetryWhileAttemptsRemain()
    {
        var repository = new DispatcherJobRepository([NewLease(1)])
        {
            ScheduleRetryResult = true
        };
        await using var services = NewServices(repository, new ThrowingProcessor());
        using var telemetry = new WorkerTelemetry();
        using var dispatcher = NewDispatcher(
            services,
            new DelayWakeupSignal(),
            NewOptions(maxConcurrency: 1),
            telemetry);
        var before = DateTimeOffset.UtcNow;

        await dispatcher.StartAsync(CancellationToken.None);
        await repository.RecoveryRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        var retry = Assert.Single(repository.ScheduledRetries);
        Assert.Equal("unhandled_worker_failure", retry.Failure.FailureCode);
        Assert.Equal("Finalizer defect.", retry.Failure.FailureDescription);
        Assert.InRange(
            retry.DueAt,
            before + TimeSpan.FromMilliseconds(900),
            DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(1100));
        Assert.Single(repository.ResultReadyReleases);
        Assert.Empty(repository.OpenedIncidents);
        Assert.Contains(
            "flowbit_worker_retries_scheduled_total 1",
            telemetry.ExportPrometheus(),
            StringComparison.Ordinal);
    }

    // The limit lands inside a surrogate pair at one padding, and the database driver refuses
    // half a pair, so recording this failure would itself fail.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UnhandledFailureWithALongMessageIsCutBetweenCharacters(int padding)
    {
        var repository = new DispatcherJobRepository([NewLease(1)])
        {
            ScheduleRetryResult = true
        };
        var message = new string('x', padding) + string.Concat(Enumerable.Repeat("\U0001F600", 1200));
        await using var services = NewServices(repository, new ThrowingProcessor(message));
        using var telemetry = new WorkerTelemetry();
        using var dispatcher = NewDispatcher(
            services,
            new DelayWakeupSignal(),
            NewOptions(maxConcurrency: 1),
            telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await repository.RecoveryRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        var description = Assert.Single(repository.ScheduledRetries).Failure.FailureDescription!;
        new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(description);
        Assert.Equal(1000, description.EnumerateRunes().Count());
        Assert.EndsWith("\U0001F600", description);
    }

    [Fact]
    public async Task UnhandledFailureOnTheFinalAttemptOpensAnIncident()
    {
        var repository = new DispatcherJobRepository([NewLease(1, attemptNumber: 4)]);
        await using var services = NewServices(repository, new ThrowingProcessor());
        using var telemetry = new WorkerTelemetry();
        using var dispatcher = NewDispatcher(
            services,
            new DelayWakeupSignal(),
            NewOptions(maxConcurrency: 1),
            telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await repository.RecoveryRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        var incident = Assert.Single(repository.OpenedIncidents);
        Assert.Equal(1, incident.Fence.JobId);
        Assert.Equal("unhandled_worker_failure", incident.Type);
        Assert.Empty(repository.ScheduledRetries);
    }

    [Fact]
    public async Task ShutdownLetsARunningJobFinishWithinTheDrainWindow()
    {
        var repository = new DispatcherJobRepository([NewLease(1)]);
        var processor = new GatedProcessor();
        await using var services = NewServices(repository, processor);
        using var telemetry = new WorkerTelemetry();
        var options = NewOptions(maxConcurrency: 1);
        options.ShutdownDrainSeconds = 5;
        using var dispatcher = NewDispatcher(
            services,
            new DelayWakeupSignal(),
            options,
            telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await processor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = dispatcher.StopAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        // Stopping ends acquisition but neither cancels nor abandons the job.
        Assert.False(processor.Cancelled.Task.IsCompleted);
        Assert.False(stopping.IsCompleted);
        processor.Release.TrySetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(processor.Completed.Task.IsCompletedSuccessfully);
        Assert.False(processor.Cancelled.Task.IsCompleted);
        Assert.Empty(repository.ReleasedLeases);
        Assert.Contains(
            "flowbit_worker_jobs_processed_total 1",
            telemetry.ExportPrometheus(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShutdownCancelsJobsAfterTheDrainWindowAndReleasesTheirLeases()
    {
        var repository = new DispatcherJobRepository([NewLease(1)]);
        var processor = new BlockingProcessor();
        await using var services = NewServices(repository, processor);
        using var telemetry = new WorkerTelemetry();
        using var dispatcher = NewDispatcher(
            services,
            new DelayWakeupSignal(),
            NewOptions(maxConcurrency: 1),
            telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await processor.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopRequested = Stopwatch.GetTimestamp();
        await dispatcher.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(
            Stopwatch.GetElapsedTime(stopRequested) >= TimeSpan.FromMilliseconds(900),
            "Shutdown must wait for the drain window before cancelling.");
        Assert.True(processor.Cancelled.Task.IsCompletedSuccessfully);
        var released = Assert.Single(repository.ReleasedLeases);
        Assert.Equal(1, released.JobId);
        Assert.Equal(1, released.LeaseGeneration);
        Assert.Empty(repository.ScheduledRetries);
        Assert.Empty(repository.OpenedIncidents);
    }

    // EVENT-04G: the share slots of split signal broadcasts

    [Fact]
    public async Task EachLeaseRoundAllowsTheShareSlotsLeftAndTheGaugeCountsRunningShareJobs()
    {
        var repository = new DispatcherJobRepository([NewShareLease(1), NewShareLease(2), NewLease(3)]);
        var processor = new BlockingProcessor();
        await using var services = NewServices(repository, processor);
        using var telemetry = new WorkerTelemetry();
        var options = NewOptions(maxConcurrency: 8);
        options.ActivityConcurrency = 6;
        Assert.Null(options.SignalShareConcurrency);
        using var dispatcher = NewDispatcher(services, new DelayWakeupSignal(), options, telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => processor.StartedCount == 3);
        await WaitUntilAsync(() => repository.Requests.Count >= 4);

        // Two share slots by default: the rounds allowed 2, then 1, then none while the third job
        // ran, and still none once nothing more was leased.
        var requests = repository.Requests.ToArray();
        Assert.Equal([2, 1, 0, 0], requests.Take(4).Select(request => request.MaxSignalShareCount));
        Assert.Equal(2, telemetry.ActiveSignalShares);
        Assert.Contains("flowbit_worker_jobs_signal_share_active 2", telemetry.ExportPrometheus());

        await dispatcher.StopAsync(CancellationToken.None);
        await WaitUntilAsync(() => telemetry.ActiveSignalShares == 0);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task AWorkerWithoutShareSlotsLeasesNoneAndIsNotWokenByThem(int shareSlots, bool includeShares)
    {
        var repository = new DispatcherJobRepository([]);
        await using var services = NewServices(repository, new ImmediateProcessor());
        using var telemetry = new WorkerTelemetry();
        var options = NewOptions(maxConcurrency: 2);
        options.SignalShareConcurrency = shareSlots;
        using var dispatcher = NewDispatcher(services, new DelayWakeupSignal(), options, telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => !repository.WakeQueries.IsEmpty);
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.All(repository.WakeQueries, query => Assert.Equal(includeShares, query));
        Assert.All(repository.Requests, request => Assert.Equal(shareSlots, request.MaxSignalShareCount));
    }

    [Theory]
    [InlineData(32, 2)]
    [InlineData(6, 2)]
    [InlineData(4, 2)]
    [InlineData(3, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public void SignalShareConcurrency_DefaultsToTwoAtMostTwoFewerThanTheActivitySlotsAndNeverBelowOne(int activitySlots, int expected)
    {
        var options = new WorkerOptions { MaxConcurrency = 64, ActivityConcurrency = activitySlots };
        options.Validate();
        Assert.Equal(expected, options.EffectiveSignalShareConcurrency);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(7)]
    public void SignalShareConcurrency_OutsideZeroToTheActivitySlotsIsRefused(int value)
    {
        var options = new WorkerOptions { ActivityConcurrency = 6, SignalShareConcurrency = value };
        var refused = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("SignalShareConcurrency", refused.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void SignalShareConcurrency_FromZeroToTheActivitySlotsIsAccepted(int value)
    {
        var options = new WorkerOptions { ActivityConcurrency = 6, SignalShareConcurrency = value };
        options.Validate();
        Assert.Equal(value, options.EffectiveSignalShareConcurrency);
    }

    [Fact]
    public void QueueLag_LeavesOutALeasedShareJob()
    {
        using var telemetry = new WorkerTelemetry();
        var now = DateTimeOffset.UtcNow.AddSeconds(30);
        telemetry.RecordAcquisition([NewShareLease(1)], TimeSpan.FromMilliseconds(1), now);
        Assert.Contains("flowbit_worker_queue_lag_seconds_count 0", telemetry.ExportPrometheus());

        telemetry.RecordAcquisition([NewLease(2)], TimeSpan.FromMilliseconds(1), now);
        Assert.Contains("flowbit_worker_queue_lag_seconds_count 1", telemetry.ExportPrometheus());
    }

    // PERF-01 phase 4: the activity jobs a Worker guarantees

    [Fact]
    public async Task EachLeaseRoundAsksForTheGuaranteedActivityJobsThatAreMissing()
    {
        var repository = new DispatcherJobRepository([NewLease(1), NewLease(2), NewControlLease(3)]);
        var processor = new BlockingProcessor();
        await using var services = NewServices(repository, processor);
        using var telemetry = new WorkerTelemetry();
        var options = NewOptions(maxConcurrency: 8);
        options.ActivityConcurrency = 6;
        Assert.Null(options.GuaranteedActivityConcurrency);
        using var dispatcher = NewDispatcher(services, new DelayWakeupSignal(), options, telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => processor.StartedCount == 3);
        await WaitUntilAsync(() => repository.Requests.Count >= 4);

        // Three of six activity slots by default: the rounds asked for 3, then 2 and 1 as activity
        // jobs started. A control job changes nothing, so the fourth round still asks for 1.
        Assert.Equal([3, 2, 1, 1], repository.Requests.Take(4).Select(request => request.ActivityFirstCount));
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(0, 6, 0, 0)]
    [InlineData(6, 6, 6, 5)]
    [InlineData(2, 1, 1, 0)]
    public async Task TheGuaranteedActivityJobsAskedForNeverPassTheOptionOrTheFreeActivitySlots(
        int guaranteed,
        int activitySlots,
        int first,
        int afterOneActivityJob)
    {
        var repository = new DispatcherJobRepository([NewLease(1)]);
        var processor = new BlockingProcessor();
        await using var services = NewServices(repository, processor);
        using var telemetry = new WorkerTelemetry();
        var options = NewOptions(maxConcurrency: 8);
        options.ActivityConcurrency = activitySlots;
        options.GuaranteedActivityConcurrency = Math.Min(guaranteed, activitySlots);
        using var dispatcher = NewDispatcher(services, new DelayWakeupSignal(), options, telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => repository.Requests.Count >= 2);
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.Equal([first, afterOneActivityJob], repository.Requests.Take(2).Select(request => request.ActivityFirstCount));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, false)]
    public async Task AnActivityJobStartsBesideABacklogOfControlJobsOnlyWithAGuaranteedShare(int? guaranteed, bool starts)
    {
        // A queue with more due control jobs than the Worker has slots and one due activity job. Like
        // the repository, it gives control jobs every slot unless the round asks for activity jobs first.
        var nextControl = 100;
        var activityLeft = 1;
        var repository = new DispatcherJobRepository([])
        {
            LeaseRound = request =>
            {
                var leases = new List<WorkflowJobLeaseRecord>();
                if (request.ActivityFirstCount > 0 && Interlocked.Exchange(ref activityLeft, 0) == 1)
                {
                    leases.Add(NewLease(1));
                }

                while (leases.Count < request.MaxCount)
                {
                    leases.Add(NewControlLease(Interlocked.Increment(ref nextControl)));
                }

                return leases;
            }
        };
        var processor = new RecordingBlockingProcessor();
        await using var services = NewServices(repository, processor);
        using var telemetry = new WorkerTelemetry();
        var options = NewOptions(maxConcurrency: 4);
        options.GuaranteedActivityConcurrency = guaranteed;
        using var dispatcher = NewDispatcher(services, new DelayWakeupSignal(), options, telemetry);

        await dispatcher.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => processor.Started.Count == 4);
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.Equal(starts, processor.Started.Contains(1));
        Assert.Equal(starts ? 3 : 4, processor.Started.Count(id => id > 100));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(6, 3)]
    [InlineData(8, 4)]
    public void GuaranteedActivityConcurrency_DefaultsToHalfOfTheActivitySlotsRoundedUp(int activitySlots, int expected)
    {
        var options = new WorkerOptions { MaxConcurrency = 64, ActivityConcurrency = activitySlots };
        options.Validate();
        Assert.Equal(expected, options.EffectiveGuaranteedActivityConcurrency);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(7)]
    public void GuaranteedActivityConcurrency_OutsideZeroToTheActivitySlotsIsRefused(int value)
    {
        var options = new WorkerOptions { ActivityConcurrency = 6, GuaranteedActivityConcurrency = value };
        var refused = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("GuaranteedActivityConcurrency", refused.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void GuaranteedActivityConcurrency_FromZeroToTheActivitySlotsIsAccepted(int value)
    {
        var options = new WorkerOptions { ActivityConcurrency = 6, GuaranteedActivityConcurrency = value };
        options.Validate();
        Assert.Equal(value, options.EffectiveGuaranteedActivityConcurrency);
    }

    [Fact]
    public void QueueLag_IsReportedForEachQueueClassAndAnEmptyRoundIsCounted()
    {
        using var telemetry = new WorkerTelemetry();
        var now = DateTimeOffset.UtcNow.AddSeconds(30);
        telemetry.RecordAcquisition([NewLease(1), NewLease(2), NewControlLease(3), NewShareLease(4)], TimeSpan.FromMilliseconds(1), now);
        telemetry.RecordAcquisition([], TimeSpan.FromMilliseconds(1), now);
        telemetry.RecordAcquisition([], TimeSpan.FromMilliseconds(1), now);

        var metrics = telemetry.ExportPrometheus();
        // A share job waits for a share slot on purpose, so it is in no lag series.
        Assert.Contains("flowbit_worker_queue_lag_seconds_count 3", metrics);
        Assert.Contains("flowbit_worker_activity_queue_lag_seconds_count 2", metrics);
        Assert.Contains("flowbit_worker_control_queue_lag_seconds_count 1", metrics);
        Assert.Contains("flowbit_worker_acquisition_empty_total 2", metrics);
        Assert.Contains("flowbit_worker_acquisition_duration_seconds_count 3", metrics);
    }

    [Fact]
    public void QueueDepth_IsReportedForEachQueueClass()
    {
        using var telemetry = new WorkerTelemetry();
        telemetry.RecordQueueSnapshot(new WorkflowJobQueueStatisticsRecord(7, null, 2, 0, 0, DateTimeOffset.UtcNow));

        var metrics = telemetry.ExportPrometheus();
        Assert.Contains("flowbit_worker_queue_runnable_depth 7", metrics);
        Assert.Contains("flowbit_worker_queue_runnable_control_depth 2", metrics);
        Assert.Contains("flowbit_worker_queue_runnable_activity_depth 5", metrics);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The condition did not become true within five seconds.");
            }
            await Task.Delay(20);
        }
    }

    private static WorkerOptions NewOptions(int maxConcurrency) => new()
    {
        MaxConcurrency = maxConcurrency,
        ActivityConcurrency = maxConcurrency,
        BatchSize = maxConcurrency,
        MaxPerInstance = maxConcurrency,
        LeaseSeconds = 15,
        HeartbeatSeconds = 5,
        LeaseCheckMilliseconds = 100,
        HeartbeatCommandTimeoutMilliseconds = 100,
        PollMilliseconds = 1000,
        IdleBackoffMilliseconds = 5000,
        ShutdownDrainSeconds = 1
    };

    private static ServiceProvider NewServices(
        DispatcherJobRepository repository,
        IWorkflowJobProcessor processor) =>
        new ServiceCollection()
            .AddSingleton<IWorkflowJobRepository>(repository)
            .AddSingleton(processor)
            .BuildServiceProvider();

    private static JobDispatcher NewDispatcher(
        ServiceProvider services,
        IJobWakeupSignal wakeupSignal,
        WorkerOptions options,
        WorkerTelemetry telemetry,
        DatabaseSchemaGate? schemaGate = null) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            wakeupSignal,
            options,
            TimeProvider.System,
            telemetry,
            NullLogger<JobDispatcher>.Instance,
            schemaGate);

    /// <summary>A leased share job of a split signal broadcast (EVENT-04G).</summary>
    private static WorkflowJobLeaseRecord NewShareLease(int id) =>
        NewLease(id, kind: WorkflowJobKinds.SignalBroadcastDeliver, phase: SignalDeliveryShares.SharePhase);

    private static WorkflowJobLeaseRecord NewLease(
        int id,
        string status = WorkflowJobStatuses.Running,
        int attemptNumber = 1,
        string kind = WorkflowJobKinds.AsyncBefore,
        string phase = "before")
    {
        var now = DateTimeOffset.UtcNow;
        var token = Guid.NewGuid();
        return new WorkflowJobLeaseRecord(
            new WorkflowJobRecord(
                id,
                1,
                1,
                "dispatcher-test",
                id,
                null,
                null,
                null,
                Guid.NewGuid(),
                id,
                $"job-{id}",
                "serviceTask",
                kind,
                WorkflowJobClasses.Activity,
                phase,
                status,
                0,
                attemptNumber,
                4,
                WorkflowJobFailureHandling.BoundaryFirst,
                [TimeSpan.FromSeconds(1)],
                now,
                null,
                null,
                null,
                "dispatcher-worker",
                token,
                1,
                now.AddSeconds(15),
                now,
                null,
                null,
                null,
                null,
                null,
                null,
                now,
                now,
                now,
                null),
            token,
            1,
            attemptNumber);
    }

    /// <summary>A leased control job, such as a timer firing.</summary>
    private static WorkflowJobLeaseRecord NewControlLease(int id)
    {
        var lease = NewLease(id, kind: WorkflowJobKinds.Timer, phase: WorkflowJobKinds.Timer);
        return lease with { Job = lease.Job with { QueueClass = WorkflowJobClasses.Control } };
    }

    /// <summary>Holds every job it starts until it is cancelled, and records which jobs started.</summary>
    private sealed class RecordingBlockingProcessor : IWorkflowJobProcessor
    {
        public ConcurrentQueue<long> Started { get; } = new();

        public async Task ProcessAsync(
            WorkflowJobLeaseRecord lease,
            CancellationToken cancellationToken)
        {
            Started.Enqueue(lease.Job.Id);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class BlockingProcessor : IWorkflowJobProcessor
    {
        private int _startedCount;

        public int StartedCount => Volatile.Read(ref _startedCount);
        public TaskCompletionSource FirstStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FourthStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ProcessAsync(
            WorkflowJobLeaseRecord lease,
            CancellationToken cancellationToken)
        {
            var started = Interlocked.Increment(ref _startedCount);
            if (started == 1)
            {
                FirstStarted.TrySetResult();
            }
            if (started == 4)
            {
                FourthStarted.TrySetResult();
            }
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class ImmediateProcessor : IWorkflowJobProcessor
    {
        private readonly ConcurrentQueue<long> _startTimestamps = new();

        public long[] StartTimestamps => _startTimestamps.ToArray();
        public TaskCompletionSource SecondStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ProcessAsync(
            WorkflowJobLeaseRecord lease,
            CancellationToken cancellationToken)
        {
            _startTimestamps.Enqueue(Stopwatch.GetTimestamp());
            if (_startTimestamps.Count == 2)
            {
                SecondStarted.TrySetResult();
            }
            return Task.CompletedTask;
        }
    }

    private sealed class GatedProcessor : IWorkflowJobProcessor
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ProcessAsync(
            WorkflowJobLeaseRecord lease,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
            Completed.TrySetResult();
        }
    }

    private sealed class ThrowingProcessor(string message = "Finalizer defect.") : IWorkflowJobProcessor
    {
        public Task ProcessAsync(
            WorkflowJobLeaseRecord lease,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException(message);
    }

    private sealed class DelayWakeupSignal : IJobWakeupSignal
    {
        public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            await Task.Delay(timeout, cancellationToken);
        }

        public void Signal()
        {
        }
    }

    private sealed class ChannelWakeupSignal : IJobWakeupSignal
    {
        private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite
            });

        public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                _ = await _signals.Reader.ReadAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Polling timeout.
            }
        }

        public void Signal() => _signals.Writer.TryWrite(true);
    }

    private sealed class DispatcherJobRepository(
        IEnumerable<WorkflowJobLeaseRecord> leases) : IWorkflowJobRepository
    {
        private readonly ConcurrentQueue<WorkflowJobLeaseRecord> _leases = new(leases);
        private int _acquisitionCount;
        private int _leaseCheckCount;
        private int _heartbeatCount;

        public bool LeaseAlive { get; init; } = true;
        public bool BlockHeartbeats { get; init; }
        public bool ReleaseResultReady { get; init; }
        public bool ScheduleRetryResult { get; init; }
        public int AcquisitionCount => Volatile.Read(ref _acquisitionCount);
        public int LeaseCheckCount => Volatile.Read(ref _leaseCheckCount);
        public int HeartbeatCount => Volatile.Read(ref _heartbeatCount);
        public ConcurrentQueue<WorkflowJobFence> ReleasedLeases { get; } = new();
        public ConcurrentQueue<(WorkflowJobFence Fence, TimeSpan RetryAfter)> ResultReadyReleases { get; } = new();
        public ConcurrentQueue<(WorkflowJobFence Fence, DateTimeOffset DueAt, WorkflowJobResultRecord Failure)> ScheduledRetries { get; } = new();
        public ConcurrentQueue<(WorkflowJobFence Fence, string Type)> OpenedIncidents { get; } = new();
        public TaskCompletionSource FirstAcquisition { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstHeartbeat { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondHeartbeat { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RecoveryRecorded { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<WorkflowJobLeaseRequest> Requests { get; } = new();
        public ConcurrentQueue<bool> WakeQueries { get; } = new();

        /// <summary>Answers a round from the request, in place of one queued lease for each round.</summary>
        public Func<WorkflowJobLeaseRequest, IReadOnlyList<WorkflowJobLeaseRecord>>? LeaseRound { get; init; }

        public Task<IReadOnlyList<WorkflowJobLeaseRecord>> LeaseRunnableAsync(
            WorkflowJobLeaseRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            var count = Interlocked.Increment(ref _acquisitionCount);
            if (count == 1)
            {
                FirstAcquisition.TrySetResult();
            }
            IReadOnlyList<WorkflowJobLeaseRecord> result = LeaseRound is not null
                ? LeaseRound(request)
                : _leases.TryDequeue(out var lease) ? [lease] : [];
            return Task.FromResult(result);
        }

        public async Task<bool> HeartbeatAsync(
            WorkflowJobFence fence,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _heartbeatCount);
            if (count == 1)
            {
                FirstHeartbeat.TrySetResult();
            }
            if (count == 2)
            {
                SecondHeartbeat.TrySetResult();
            }
            if (BlockHeartbeats)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return LeaseAlive;
        }

        public Task<bool> IsLeaseAliveAsync(
            WorkflowJobFence fence,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _leaseCheckCount);
            return Task.FromResult(LeaseAlive);
        }

        public Task<DateTimeOffset?> GetNextWakeAtAsync(CancellationToken cancellationToken) =>
            Task.FromResult<DateTimeOffset?>(null);

        public Task<DateTimeOffset?> GetNextWakeAtAsync(bool includeSignalShares, CancellationToken cancellationToken)
        {
            WakeQueries.Enqueue(includeSignalShares);
            return Task.FromResult<DateTimeOffset?>(null);
        }

        public Task<bool> ReleaseResultReadyLeaseAsync(
            WorkflowJobFence fence,
            TimeSpan retryAfter,
            CancellationToken cancellationToken)
        {
            ResultReadyReleases.Enqueue((fence, retryAfter));
            if (ReleaseResultReady)
            {
                RecoveryRecorded.TrySetResult();
            }
            return Task.FromResult(ReleaseResultReady);
        }

        public Task<bool> ReleaseLeaseAsync(
            WorkflowJobFence fence,
            CancellationToken cancellationToken)
        {
            ReleasedLeases.Enqueue(fence);
            return Task.FromResult(true);
        }

        public Task<bool> ScheduleRetryAsync(
            WorkflowJobFence fence,
            DateTimeOffset dueAt,
            WorkflowJobResultRecord failure,
            CancellationToken cancellationToken)
        {
            ScheduledRetries.Enqueue((fence, dueAt, failure));
            if (ScheduleRetryResult)
            {
                RecoveryRecorded.TrySetResult();
            }
            return Task.FromResult(ScheduleRetryResult);
        }

        public Task<WorkflowIncidentRecord?> OpenIncidentAsync(
            WorkflowJobFence fence,
            string type,
            string summary,
            string? details,
            CancellationToken cancellationToken)
        {
            OpenedIncidents.Enqueue((fence, type));
            RecoveryRecorded.TrySetResult();
            return Task.FromResult<WorkflowIncidentRecord?>(null);
        }

        public Task<WorkflowJobRecord> EnqueueAsync(WorkflowJobCreateRecord create, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowJobRecord> EnqueueIncidentAsync(WorkflowJobCreateRecord create, string type, string summary, string? details, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowJobRecord?> GetAsync(long jobId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowJobRecord?> GetForUpdateAsync(long jobId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkflowJobRecord>> ListOpenByInstanceAsync(long instanceId, bool forUpdate, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkflowIncidentRecord>> ListOpenIncidentsByInstanceAsync(long instanceId, bool forUpdate, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowJobSnapshotRecord?> SaveStageAsync(WorkflowJobFence fence, WorkflowJobStageRecord stage, int maxSnapshotBytes, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowJobSnapshotRecord?> GetSnapshotAsync(long snapshotId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> SaveResultReadyAsync(WorkflowJobFence fence, WorkflowJobResultRecord result, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> CompleteAsync(WorkflowJobFence fence, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CancelByInstanceAsync(long instanceId, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CancelByTokenIdsAsync(long instanceId, IReadOnlyCollection<long> tokenIds, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CancelByTimerSubscriptionIdsAsync(IReadOnlyCollection<long> timerSubscriptionIds, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CancelOtherJobsByTokenIdsAsync(long instanceId, IReadOnlyCollection<long> tokenIds, long? exceptJobId, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CancelCallMessageIncidentAsync(long invocationId, string kind, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CancelTimerJobsByTokenIdsAsync(long instanceId, IReadOnlyCollection<long> tokenIds, long? exceptJobId, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<long> CountOpenByInstanceAsync(long instanceId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowJobQueueStatisticsRecord> GetQueueStatisticsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<long, WorkflowInstanceJobSummaryRecord>> GetInstanceJobSummariesAsync(IReadOnlyCollection<long> instanceIds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PagedResult<WorkflowJobRecord>> SearchJobsAsync(WorkflowJobQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PagedResult<WorkflowJobAttemptRecord>> ListAttemptsAsync(long jobId, string? cursor, int pageSize, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PagedResult<WorkflowIncidentRecord>> SearchIncidentsAsync(WorkflowIncidentQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowIncidentRecord?> GetIncidentAsync(long incidentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowJobRecord?> RetryIncidentAsync(long incidentId, string resolvedBy, DateTimeOffset dueAt, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkflowJobCleanupResult> CleanupAsync(DateTimeOffset completedJobsBefore, DateTimeOffset resolvedIncidentsBefore, int batchSize, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
