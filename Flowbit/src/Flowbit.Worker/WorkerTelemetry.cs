using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Models;
using Flowbit.Shared.Dtos;

namespace Flowbit.Worker;

public sealed class WorkerTelemetry : IDisposable
{
    public const string MeterName = "Flowbit.Worker";

    private readonly Meter _meter = new(MeterName);
    private readonly MeterListener _runtimeListener = new();
    private readonly Counter<long> _acquired;
    private readonly Counter<long> _emptyAcquisitions;
    private readonly Counter<long> _processed;
    private readonly Counter<long> _failed;
    private readonly Counter<long> _leaseLost;
    private readonly Counter<long> _retries;
    private readonly Counter<long> _finalizationRetries;
    private readonly Counter<long> _cleanupJobs;
    private readonly Counter<long> _cleanupAttempts;
    private readonly Counter<long> _cleanupSnapshots;
    private readonly Counter<long> _cleanupIncidents;
    private readonly Counter<long> _retentionRows;
    private readonly Counter<long> _retentionBatches;
    private readonly Counter<long> _retentionFailures;
    private readonly Counter<long> _retentionPausedTicks;
    private readonly Counter<long> _timerStarts;
    private readonly Histogram<double> _acquisitionLatency;
    private readonly Histogram<double> _processingDuration;
    private readonly Histogram<double> _queueLag;
    private readonly Histogram<double> _timerLateness;
    private int _active;
    private int _activeActivities;
    private int _activeSignalShares;
    private int _ready;
    private long _runnableDepth;
    private long _openIncidents;
    private double _oldestRunnableAgeMilliseconds;
    private long _acquiredTotal;
    private long _processedTotal;
    private long _failedTotal;
    private long _leaseLostTotal;
    private long _retriesTotal;
    private long _finalizationRetriesTotal;
    private long _cleanupJobsTotal;
    private long _cleanupAttemptsTotal;
    private long _cleanupSnapshotsTotal;
    private long _cleanupIncidentsTotal;
    private long _retentionRowsTotal;
    private long _retentionBatchesTotal;
    private long _retentionFailuresTotal;
    private long _retentionPausedTicksTotal;
    private int _retentionPaused;
    private long _timerStartsTotal;
    private long _acquisitionSamples;
    private long _acquisitionMicroseconds;
    private long _processingSamples;
    private long _processingMicroseconds;
    private long _queueLagSamples;
    private long _queueLagMicroseconds;
    private long _controlQueueLagSamples;
    private long _controlQueueLagMicroseconds;
    private long _activityQueueLagSamples;
    private long _activityQueueLagMicroseconds;
    private long _runnableControlDepth;
    private long _runnableActivityDepth;
    private long _emptyAcquisitionsTotal;
    private long _timerLatenessSamples;
    private long _timerLatenessMicroseconds;
    private long _runtimeRetriesTotal;
    private long _runtimeConflictsTotal;
    private long _runtimeIncidentsTotal;
    private long _runtimeAutomaticLoopLimitsTotal;
    private long _instanceLockWaitSamples;
    private long _instanceLockWaitMicroseconds;
    private readonly ConcurrentDictionary<(string Event, string FailureCode), long> _callEvents = new();
    private long _callFenceStopsTotal;
    private long _callStartQueueAgeSamples;
    private long _callStartQueueAgeMicroseconds;
    private long _callCancelAgeSamples;
    private long _callCancelAgeMicroseconds;
    private readonly ConcurrentDictionary<(string Status, string ResultCode), long> _signalDeliveries = new();
    private readonly ConcurrentDictionary<string, long> _signalThrowRefusals = new(StringComparer.Ordinal);
    private long _pendingSignalDeliveries;
    private double _oldestOpenSignalBroadcastAgeMilliseconds;

    public WorkerTelemetry()
    {
        _runtimeListener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name is "Flowbit.Runtime.Jobs" or "Flowbit.Runtime.CallActivities" or "Flowbit.Runtime.Signals")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _runtimeListener.SetMeasurementEventCallback<long>(OnRuntimeLongMeasurement);
        _runtimeListener.SetMeasurementEventCallback<double>(OnRuntimeDoubleMeasurement);
        _runtimeListener.Start();

        _acquired = _meter.CreateCounter<long>(
            "flowbit.worker.jobs.acquired",
            description: "Jobs leased by this worker replica.");
        _emptyAcquisitions = _meter.CreateCounter<long>(
            "flowbit.worker.acquisition.empty",
            description: "Lease rounds that leased no job.");
        _processed = _meter.CreateCounter<long>(
            "flowbit.worker.jobs.processed",
            description: "Leased jobs whose processor returned normally.");
        _failed = _meter.CreateCounter<long>(
            "flowbit.worker.jobs.failed",
            description: "Leased jobs whose processor escaped an exception.");
        _leaseLost = _meter.CreateCounter<long>(
            "flowbit.worker.leases.lost",
            description: "Fenced leases rejected by heartbeat.");
        _retries = _meter.CreateCounter<long>(
            "flowbit.worker.retries.scheduled",
            description: "Unhandled worker failures scheduled for retry.");
        _finalizationRetries = _meter.CreateCounter<long>(
            "flowbit.worker.finalization.retries",
            description: "Captured results whose finalization failed and was rescheduled without repeating the external call.");
        _cleanupJobs = _meter.CreateCounter<long>(
            "flowbit.worker.cleanup.jobs",
            description: "Terminal jobs removed by retention cleanup.");
        _cleanupAttempts = _meter.CreateCounter<long>(
            "flowbit.worker.cleanup.attempts",
            description: "Job attempts removed by retention cleanup.");
        _cleanupSnapshots = _meter.CreateCounter<long>(
            "flowbit.worker.cleanup.snapshots",
            description: "Immutable job snapshots removed by retention cleanup.");
        _cleanupIncidents = _meter.CreateCounter<long>(
            "flowbit.worker.cleanup.incidents",
            description: "Resolved incidents removed by retention cleanup.");
        _retentionRows = _meter.CreateCounter<long>(
            "flowbit.worker.retention.rows",
            description: "History and audit rows removed by bounded retention batches.");
        _retentionBatches = _meter.CreateCounter<long>(
            "flowbit.worker.retention.batches",
            description: "Retention batches that performed work.");
        _retentionFailures = _meter.CreateCounter<long>(
            "flowbit.worker.retention.failures",
            description: "Retention batch calls that failed and will be retried.");
        _retentionPausedTicks = _meter.CreateCounter<long>(
            "flowbit.worker.retention.paused_ticks",
            description: "Retention polls paused to protect workflow execution.");
        _timerStarts = _meter.CreateCounter<long>(
            "flowbit.worker.timer_start.subscriptions",
            description: "Timer-start subscriptions created or repaired.");
        _acquisitionLatency = _meter.CreateHistogram<double>(
            "flowbit.worker.acquisition.duration",
            "ms",
            "Job lease acquisition latency.");
        _processingDuration = _meter.CreateHistogram<double>(
            "flowbit.worker.processing.duration",
            "ms",
            "End-to-end processing duration for a leased job.");
        _queueLag = _meter.CreateHistogram<double>(
            "flowbit.worker.queue.lag",
            "ms",
            "Elapsed time from a job's due time until lease acquisition, tagged with the job's queue class.");
        _timerLateness = _meter.CreateHistogram<double>(
            "flowbit.worker.timer.lateness",
            "ms",
            "Elapsed time from a timer occurrence until lease acquisition.");
        _meter.CreateObservableGauge(
            "flowbit.worker.jobs.active",
            () => Volatile.Read(ref _active),
            description: "Jobs currently executing in this worker replica.");
        _meter.CreateObservableGauge(
            "flowbit.worker.jobs.activity.active",
            () => Volatile.Read(ref _activeActivities),
            description: "External activity jobs currently executing in this worker replica.");
        _meter.CreateObservableGauge(
            "flowbit.worker.jobs.signal_share.active",
            () => Volatile.Read(ref _activeSignalShares),
            description: "Share jobs of split signal broadcasts currently executing in this worker replica.");
        _meter.CreateObservableGauge(
            "flowbit.worker.ready",
            () => Volatile.Read(ref _ready),
            description: "One after this worker has successfully queried the durable queue.");
        _meter.CreateObservableGauge(
            "flowbit.worker.queue.runnable.depth",
            () => Interlocked.Read(ref _runnableDepth),
            description: "Current database-observed runnable job depth.");
        _meter.CreateObservableGauge(
            "flowbit.worker.queue.runnable.control.depth",
            () => Interlocked.Read(ref _runnableControlDepth),
            description: "Current database-observed runnable control job depth.");
        _meter.CreateObservableGauge(
            "flowbit.worker.queue.runnable.activity.depth",
            () => Interlocked.Read(ref _runnableActivityDepth),
            description: "Current database-observed runnable activity job depth, without the share jobs of split signal broadcasts.");
        _meter.CreateObservableGauge(
            "flowbit.worker.queue.oldest.age",
            () => Volatile.Read(ref _oldestRunnableAgeMilliseconds),
            "ms",
            "Current age of the oldest runnable job.");
        _meter.CreateObservableGauge(
            "flowbit.worker.incidents.open",
            () => Interlocked.Read(ref _openIncidents),
            description: "Current database-observed open incident count.");
        _meter.CreateObservableGauge(
            "flowbit.signals.deliveries.pending",
            () => Interlocked.Read(ref _pendingSignalDeliveries),
            description: "Signal deliveries waiting for a Worker.");
        _meter.CreateObservableGauge(
            "flowbit.signals.broadcasts.oldest_open.age",
            () => Volatile.Read(ref _oldestOpenSignalBroadcastAgeMilliseconds),
            "ms",
            "Age of the oldest signal broadcast that is still delivering.");
    }

    public void RecordAcquisition(
        IReadOnlyList<WorkflowJobLeaseRecord> leases,
        TimeSpan elapsed,
        DateTimeOffset now)
    {
        _acquisitionLatency.Record(elapsed.TotalMilliseconds);
        RecordSample(
            ref _acquisitionSamples,
            ref _acquisitionMicroseconds,
            elapsed.TotalMilliseconds);
        Volatile.Write(ref _ready, 1);
        if (leases.Count == 0)
        {
            _emptyAcquisitions.Add(1);
            Interlocked.Increment(ref _emptyAcquisitionsTotal);
            return;
        }

        _acquired.Add(leases.Count);
        Interlocked.Add(ref _acquiredTotal, leases.Count);
        foreach (var lease in leases)
        {
            // A share job of a split signal broadcast waits for a share slot on purpose
            // (EVENT-04G); its wait is not queue lag.
            if (SignalDeliveryShares.IsShareJob(lease.Job.Kind, lease.Job.Phase))
            {
                continue;
            }

            var queueLag = Math.Max(0, (now - lease.Job.DueAt).TotalMilliseconds);
            // The lag of each class tells which slot option a Worker is short of (PERF-01 phase 4).
            var isActivity = lease.Job.QueueClass == WorkflowJobClasses.Activity;
            _queueLag.Record(
                queueLag,
                new KeyValuePair<string, object?>(
                    "queue",
                    isActivity ? WorkflowJobClasses.Activity : WorkflowJobClasses.Control));
            RecordSample(ref _queueLagSamples, ref _queueLagMicroseconds, queueLag);
            if (isActivity)
            {
                RecordSample(ref _activityQueueLagSamples, ref _activityQueueLagMicroseconds, queueLag);
            }
            else
            {
                RecordSample(ref _controlQueueLagSamples, ref _controlQueueLagMicroseconds, queueLag);
            }
            if (lease.Job.ScheduledOccurrenceAt is DateTimeOffset occurrence)
            {
                var lateness = Math.Max(0, (now - occurrence).TotalMilliseconds);
                _timerLateness.Record(lateness);
                RecordSample(
                    ref _timerLatenessSamples,
                    ref _timerLatenessMicroseconds,
                    lateness);
            }
        }
    }

    public void JobStarted(bool activity, bool signalShare = false)
    {
        Interlocked.Increment(ref _active);
        if (activity)
        {
            Interlocked.Increment(ref _activeActivities);
        }
        if (signalShare)
        {
            Interlocked.Increment(ref _activeSignalShares);
        }
    }

    public void JobFinished(bool activity, bool succeeded, TimeSpan elapsed, bool signalShare = false)
    {
        Interlocked.Decrement(ref _active);
        if (activity)
        {
            Interlocked.Decrement(ref _activeActivities);
        }
        if (signalShare)
        {
            Interlocked.Decrement(ref _activeSignalShares);
        }
        _processingDuration.Record(elapsed.TotalMilliseconds);
        RecordSample(
            ref _processingSamples,
            ref _processingMicroseconds,
            elapsed.TotalMilliseconds);
        if (succeeded)
        {
            _processed.Add(1);
            Interlocked.Increment(ref _processedTotal);
        }
        else
        {
            _failed.Add(1);
            Interlocked.Increment(ref _failedTotal);
        }
    }

    public void RecordLeaseLost()
    {
        _leaseLost.Add(1);
        Interlocked.Increment(ref _leaseLostTotal);
    }

    public void RecordRetry()
    {
        _retries.Add(1);
        Interlocked.Increment(ref _retriesTotal);
    }

    public void RecordFinalizationRetry()
    {
        _finalizationRetries.Add(1);
        Interlocked.Increment(ref _finalizationRetriesTotal);
    }

    public void RecordCleanup(
        long jobs,
        long incidents,
        long attempts = 0,
        long snapshots = 0)
    {
        if (jobs > 0)
        {
            _cleanupJobs.Add(jobs);
            Interlocked.Add(ref _cleanupJobsTotal, jobs);
        }
        if (incidents > 0)
        {
            _cleanupIncidents.Add(incidents);
            Interlocked.Add(ref _cleanupIncidentsTotal, incidents);
        }
        if (attempts > 0)
        {
            _cleanupAttempts.Add(attempts);
            Interlocked.Add(ref _cleanupAttemptsTotal, attempts);
        }
        if (snapshots > 0)
        {
            _cleanupSnapshots.Add(snapshots);
            Interlocked.Add(ref _cleanupSnapshotsTotal, snapshots);
        }
    }

    public void RecordRetention(RetentionTickResult result)
    {
        Volatile.Write(ref _retentionPaused, result.IsPaused ? 1 : 0);
        if (result.DeletedRows > 0)
        {
            if (result.Category is { } category && RetentionCategories.All.Contains(category, StringComparer.Ordinal))
                _retentionRows.Add(result.DeletedRows, new KeyValuePair<string, object?>("category", category));
            else
                _retentionRows.Add(result.DeletedRows);
            Interlocked.Add(ref _retentionRowsTotal, result.DeletedRows);
        }
        RecordCleanup(
            result.DeletedByTable.GetValueOrDefault("workflow_jobs"),
            result.DeletedByTable.GetValueOrDefault("workflow_incidents"),
            result.DeletedByTable.GetValueOrDefault("workflow_job_attempts"),
            result.DeletedByTable.GetValueOrDefault("workflow_job_snapshots"));
        if (result.DidWork)
        {
            _retentionBatches.Add(1);
            Interlocked.Increment(ref _retentionBatchesTotal);
        }
        if (result.IsPaused)
        {
            _retentionPausedTicks.Add(1);
            Interlocked.Increment(ref _retentionPausedTicksTotal);
        }
    }

    public void RecordRetentionFailure()
    {
        _retentionFailures.Add(1);
        Interlocked.Increment(ref _retentionFailuresTotal);
    }

    public void RecordQueueSnapshot(WorkflowJobQueueStatisticsRecord statistics)
    {
        Interlocked.Exchange(ref _runnableDepth, statistics.RunnableDepth);
        Interlocked.Exchange(ref _runnableControlDepth, statistics.TimerControlRunnableCount);
        Interlocked.Exchange(
            ref _runnableActivityDepth,
            Math.Max(0, statistics.RunnableDepth - statistics.TimerControlRunnableCount));
        Interlocked.Exchange(ref _openIncidents, statistics.OpenIncidentCount);
        Volatile.Write(
            ref _oldestRunnableAgeMilliseconds,
            statistics.OldestRunnableDueAt is { } dueAt
                ? Math.Max(0, (statistics.ObservedAt - dueAt).TotalMilliseconds)
                : 0);
    }

    public void RecordSignalBacklog(SignalBacklogRecord backlog)
    {
        Interlocked.Exchange(ref _pendingSignalDeliveries, backlog.PendingDeliveries);
        Volatile.Write(
            ref _oldestOpenSignalBroadcastAgeMilliseconds,
            backlog.OldestOpenBroadcastAt is { } createdAt
                ? Math.Max(0, (backlog.ObservedAt - createdAt).TotalMilliseconds)
                : 0);
    }

    public void RecordTimerStart()
    {
        _timerStarts.Add(1);
        Interlocked.Increment(ref _timerStartsTotal);
    }

    public bool IsReady => Volatile.Read(ref _ready) == 1;

    /// <summary>Share jobs of split signal broadcasts running now, as the gauge reports them.</summary>
    public int ActiveSignalShares => Volatile.Read(ref _activeSignalShares);

    public string ExportPrometheus()
    {
        var output = new StringBuilder(2048);
        WriteGauge(output, "flowbit_worker_ready", Volatile.Read(ref _ready));
        WriteGauge(output, "flowbit_worker_jobs_active", Volatile.Read(ref _active));
        WriteGauge(
            output,
            "flowbit_worker_jobs_activity_active",
            Volatile.Read(ref _activeActivities));
        WriteGauge(
            output,
            "flowbit_worker_jobs_signal_share_active",
            Volatile.Read(ref _activeSignalShares));
        WriteGauge(
            output,
            "flowbit_worker_queue_runnable_depth",
            Interlocked.Read(ref _runnableDepth));
        WriteGauge(
            output,
            "flowbit_worker_queue_runnable_control_depth",
            Interlocked.Read(ref _runnableControlDepth));
        WriteGauge(
            output,
            "flowbit_worker_queue_runnable_activity_depth",
            Interlocked.Read(ref _runnableActivityDepth));
        WriteGauge(
            output,
            "flowbit_worker_queue_oldest_age_milliseconds",
            Volatile.Read(ref _oldestRunnableAgeMilliseconds));
        WriteGauge(
            output,
            "flowbit_worker_incidents_open",
            Interlocked.Read(ref _openIncidents));

        WriteCounter(output, "flowbit_worker_jobs_acquired_total", _acquiredTotal);
        WriteCounter(output, "flowbit_worker_acquisition_empty_total", _emptyAcquisitionsTotal);
        WriteCounter(output, "flowbit_worker_jobs_processed_total", _processedTotal);
        WriteCounter(output, "flowbit_worker_jobs_failed_total", _failedTotal);
        WriteCounter(output, "flowbit_worker_leases_lost_total", _leaseLostTotal);
        WriteCounter(output, "flowbit_worker_retries_scheduled_total", _retriesTotal);
        WriteCounter(
            output,
            "flowbit_worker_finalization_retries_total",
            _finalizationRetriesTotal);
        WriteCounter(output, "flowbit_worker_cleanup_jobs_total", _cleanupJobsTotal);
        WriteCounter(output, "flowbit_worker_cleanup_attempts_total", _cleanupAttemptsTotal);
        WriteCounter(output, "flowbit_worker_cleanup_snapshots_total", _cleanupSnapshotsTotal);
        WriteCounter(output, "flowbit_worker_cleanup_incidents_total", _cleanupIncidentsTotal);
        WriteCounter(output, "flowbit_worker_retention_rows_total", _retentionRowsTotal);
        WriteCounter(output, "flowbit_worker_retention_batches_total", _retentionBatchesTotal);
        WriteCounter(output, "flowbit_worker_retention_failures_total", _retentionFailuresTotal);
        WriteCounter(output, "flowbit_worker_retention_paused_ticks_total", _retentionPausedTicksTotal);
        WriteGauge(output, "flowbit_worker_retention_paused", Volatile.Read(ref _retentionPaused));
        WriteCounter(output, "flowbit_worker_timer_start_subscriptions_total", _timerStartsTotal);
        WriteCounter(output, "flowbit_jobs_retries_total", _runtimeRetriesTotal);
        WriteCounter(output, "flowbit_jobs_output_conflicts_total", _runtimeConflictsTotal);
        WriteCounter(output, "flowbit_jobs_incidents_opened_total", _runtimeIncidentsTotal);
        WriteCounter(
            output,
            "flowbit_jobs_automatic_loop_limit_total",
            _runtimeAutomaticLoopLimitsTotal);
        WriteCounter(output, "flowbit_call_fence_stops_total", _callFenceStopsTotal);
        WriteCallEvents(output);
        WriteGauge(
            output,
            "flowbit_signals_deliveries_pending",
            Interlocked.Read(ref _pendingSignalDeliveries));
        WriteGauge(
            output,
            "flowbit_signals_broadcasts_oldest_open_age_milliseconds",
            Volatile.Read(ref _oldestOpenSignalBroadcastAgeMilliseconds));
        WriteSignalDeliveries(output);

        WriteSummary(
            output,
            "flowbit_worker_acquisition_duration_seconds",
            _acquisitionSamples,
            _acquisitionMicroseconds);
        WriteSummary(
            output,
            "flowbit_worker_processing_duration_seconds",
            _processingSamples,
            _processingMicroseconds);
        WriteSummary(
            output,
            "flowbit_worker_queue_lag_seconds",
            _queueLagSamples,
            _queueLagMicroseconds);
        WriteSummary(
            output,
            "flowbit_worker_control_queue_lag_seconds",
            _controlQueueLagSamples,
            _controlQueueLagMicroseconds);
        WriteSummary(
            output,
            "flowbit_worker_activity_queue_lag_seconds",
            _activityQueueLagSamples,
            _activityQueueLagMicroseconds);
        WriteSummary(
            output,
            "flowbit_worker_timer_lateness_seconds",
            _timerLatenessSamples,
            _timerLatenessMicroseconds);
        WriteSummary(
            output,
            "flowbit_jobs_instance_lock_wait_seconds",
            _instanceLockWaitSamples,
            _instanceLockWaitMicroseconds);
        WriteSummary(
            output,
            "flowbit_call_start_queue_age_seconds",
            _callStartQueueAgeSamples,
            _callStartQueueAgeMicroseconds);
        WriteSummary(
            output,
            "flowbit_call_cancel_age_seconds",
            _callCancelAgeSamples,
            _callCancelAgeMicroseconds);
        return output.ToString();
    }

    private void OnRuntimeLongMeasurement(
        Instrument instrument,
        long measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        switch (instrument.Name)
        {
            case "flowbit.jobs.retries":
                Interlocked.Add(ref _runtimeRetriesTotal, measurement);
                break;
            case "flowbit.jobs.output_conflicts":
                Interlocked.Add(ref _runtimeConflictsTotal, measurement);
                break;
            case "flowbit.jobs.incidents.opened":
                Interlocked.Add(ref _runtimeIncidentsTotal, measurement);
                break;
            case "flowbit.jobs.automatic_loop_limit":
                Interlocked.Add(ref _runtimeAutomaticLoopLimitsTotal, measurement);
                break;
            case "flowbit.call.events":
                _callEvents.AddOrUpdate(
                    (ReadTag(tags, "event"), ReadTag(tags, "failure_code")),
                    measurement,
                    (_, total) => total + measurement);
                break;
            case "flowbit.call.fence_stops":
                Interlocked.Add(ref _callFenceStopsTotal, measurement);
                break;
            case "flowbit.signals.deliveries":
                _signalDeliveries.AddOrUpdate(
                    (ReadTag(tags, "status"), ReadTag(tags, "result_code")),
                    measurement,
                    (_, total) => total + measurement);
                break;
            case "flowbit.signals.throw_refusals":
                _signalThrowRefusals.AddOrUpdate(
                    ReadTag(tags, "cause"),
                    measurement,
                    (_, total) => total + measurement);
                break;
        }
    }

    private static string ReadTag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == name)
            {
                return tag.Value as string ?? "none";
            }
        }

        return "none";
    }

    private void OnRuntimeDoubleMeasurement(
        Instrument instrument,
        double measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        switch (instrument.Name)
        {
            case "flowbit.jobs.instance_lock.wait":
                RecordSample(
                    ref _instanceLockWaitSamples,
                    ref _instanceLockWaitMicroseconds,
                    measurement);
                break;
            case "flowbit.call.start_queue_age":
                RecordSample(
                    ref _callStartQueueAgeSamples,
                    ref _callStartQueueAgeMicroseconds,
                    measurement * 1000d);
                break;
            case "flowbit.call.cancel_age":
                RecordSample(
                    ref _callCancelAgeSamples,
                    ref _callCancelAgeMicroseconds,
                    measurement * 1000d);
                break;
        }
    }

    private static void RecordSample(
        ref long count,
        ref long microseconds,
        double milliseconds)
    {
        Interlocked.Increment(ref count);
        Interlocked.Add(
            ref microseconds,
            Math.Max(0, checked((long)Math.Round(milliseconds * 1000d))));
    }

    private static void WriteGauge(StringBuilder output, string name, long value)
    {
        output.Append("# TYPE ").Append(name).AppendLine(" gauge");
        output.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).AppendLine();
    }

    private static void WriteGauge(StringBuilder output, string name, double value)
    {
        output.Append("# TYPE ").Append(name).AppendLine(" gauge");
        output.Append(name).Append(' ').Append(value.ToString("R", CultureInfo.InvariantCulture)).AppendLine();
    }

    private static void WriteCounter(StringBuilder output, string name, long value)
    {
        output.Append("# TYPE ").Append(name).AppendLine(" counter");
        output.Append(name).Append(' ')
            .Append(Interlocked.Read(ref value).ToString(CultureInfo.InvariantCulture))
            .AppendLine();
    }

    // The labels are stable history notes and failure codes, never ids, names, or values.
    private void WriteSignalDeliveries(StringBuilder output)
    {
        output.AppendLine("# TYPE flowbit_signal_deliveries_total counter");
        foreach (var pair in _signalDeliveries
                     .OrderBy(pair => pair.Key.Status, StringComparer.Ordinal)
                     .ThenBy(pair => pair.Key.ResultCode, StringComparer.Ordinal))
        {
            output.Append("flowbit_signal_deliveries_total{status=\"").Append(pair.Key.Status)
                .Append("\",result_code=\"").Append(pair.Key.ResultCode).Append("\"} ")
                .Append(pair.Value.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
        }

        // A signal throw or end event refused in a Worker job or a delivery, by cause. A throw
        // refused in an API request is counted by the API process, which exports no metrics.
        output.AppendLine("# TYPE flowbit_signal_throw_refusals_total counter");
        foreach (var pair in _signalThrowRefusals.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            output.Append("flowbit_signal_throw_refusals_total{cause=\"").Append(pair.Key).Append("\"} ")
                .Append(pair.Value.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
        }
    }

    private void WriteCallEvents(StringBuilder output)
    {
        output.AppendLine("# TYPE flowbit_call_events_total counter");
        foreach (var pair in _callEvents
                     .OrderBy(pair => pair.Key.Event, StringComparer.Ordinal)
                     .ThenBy(pair => pair.Key.FailureCode, StringComparer.Ordinal))
        {
            output.Append("flowbit_call_events_total{event=\"").Append(pair.Key.Event)
                .Append("\",failure_code=\"").Append(pair.Key.FailureCode).Append("\"} ")
                .Append(pair.Value.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
        }
    }

    private static void WriteSummary(
        StringBuilder output,
        string name,
        long count,
        long microseconds)
    {
        output.Append("# TYPE ").Append(name).AppendLine(" summary");
        output.Append(name).Append("_count ")
            .Append(Interlocked.Read(ref count).ToString(CultureInfo.InvariantCulture))
            .AppendLine();
        output.Append(name).Append("_sum ")
            .Append((Interlocked.Read(ref microseconds) / 1_000_000d)
                .ToString("R", CultureInfo.InvariantCulture))
            .AppendLine();
    }

    public void Dispose()
    {
        _runtimeListener.Dispose();
        _meter.Dispose();
    }
}
