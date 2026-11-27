using System.Text.Json;
using Flowbit.Infrastructure.Entities;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// INT-02 producer cases P19 and P20: a signal start creates an instance and a signal delivery moves a token, so
/// both raise the ordinary instance and task events, captured by the same triggers as every other producer. A
/// start that is skipped or fails creates nothing and records nothing.
/// </summary>
public sealed partial class SignalBroadcastLifecycleEventTests
{
    private static readonly string[] InstanceAndTaskTypes =
    [
        LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.InstanceCompleted, LifecycleEventTypes.InstanceFaulted,
        LifecycleEventTypes.InstanceCancelled, LifecycleEventTypes.InstanceReactivated, LifecycleEventTypes.TaskCreated,
        LifecycleEventTypes.TaskAssigned, LifecycleEventTypes.TaskCompleted, LifecycleEventTypes.TaskCancelled
    ];

    /// <summary>P19.</summary>
    [Fact]
    public async Task SignalStarts_RecordTheStartedInstanceAndItsTask_AndASkippedOrFailedStartNothing()
    {
        var signal = UniqueSignal();
        var model = StartModel(signal);
        model.FlowNodes.Single(node => node.Id == 1).BusinessKey =
            new BusinessKeyModel { Variable = "recallNumber", Uniqueness = BusinessKeyUniqueness.All };
        await CreateAsync(model);
        await WebhookTestDatabase.WithCaptureAsync(fixture.DataSource, model.Id, InstanceAndTaskTypes, async revision =>
        {
            var started = await ThrowAsync(new ThrowSignalRequest(signal, model.Id, Payload: Recall("R-P19-0042")));
            await ProcessDeliveryJobsAsync(started.Id);
            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated], events.Select(item => item.Type));
            var instanceId = Assert.Single(events.Select(item => item.InstanceId).Distinct())!.Value;
            await using (var db = fixture.CreateDbContext())
            {
                var instance = await db.WorkflowInstances.AsNoTracking().SingleAsync(item => item.Id == instanceId);
                Assert.Equal((model.Id, "signal"), (instance.WorkflowKey, instance.StartedBy));
                var task = await db.UserTasks.AsNoTracking().SingleAsync(item => item.InstanceId == instanceId);
                Assert.Equal(task.Id, events[1].SourceId);
            }

            // The same business key is skipped, and a payload without the required mapping fails the start.
            var duplicate = await ThrowAsync(new ThrowSignalRequest(signal, model.Id, Payload: Recall("R-P19-0042")));
            await ProcessDeliveryJobsAsync(duplicate.Id);
            var failing = await ThrowAsync(new ThrowSignalRequest(signal, model.Id,
                Payload: JsonSerializer.SerializeToElement(new { other = "R-P19-0043" })));
            await ProcessDeliveryJobsAsync(failing.Id);
            Assert.Equal((1, 0), ((await BroadcastRowAsync(duplicate.Id)).SkippedCount, (await BroadcastRowAsync(duplicate.Id)).FailedCount));
            Assert.Equal((0, 1), ((await BroadcastRowAsync(failing.Id)).SkippedCount, (await BroadcastRowAsync(failing.Id)).FailedCount));

            Assert.Equal(events.Select(item => item.Id),
                (await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision)).Select(item => item.Id));
            await using (var db = fixture.CreateDbContext())
            {
                Assert.Equal(1, await db.WorkflowInstances.CountAsync(item => item.WorkflowKey == model.Id));
            }
            Assert.All(events, item => Assert.Empty(item.RecipientUserIds));
            await LifecycleEventIdentities.AssertAsync(fixture, events, "R-P19-0042", "R-P19-0043", signal);
        });
    }

    /// <summary>P20.</summary>
    [Fact]
    public async Task SignalDeliveries_RecordTheCatchesNextTask_AndAnInterruptedHostThenItsContinuation()
    {
        var signal = UniqueSignal();
        var catchModel = SignalRuntimeTests.CatchModel(signal);
        var boundaryModel = SignalRuntimeTests.BoundaryModel(signal, cancelActivity: true);
        var caught = await StartAsync(await CreateAsync(catchModel));
        var interrupted = await StartAsync(await CreateAsync(boundaryModel));
        await WebhookTestDatabase.WithCaptureAsync(fixture.DataSource, null, InstanceAndTaskTypes, async revision =>
        {
            var broadcast = await ThrowAsync(new ThrowSignalRequest(signal, AllWorkflows: true,
                Payload: JsonSerializer.SerializeToElement(new { version = 4, reason = "p20-recall-reason" })));
            Assert.Equal(2, broadcast.TotalDeliveryCount);
            await ProcessDeliveryJobsAsync(broadcast.Id);

            var events = (await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision))
                .Where(item => item.InstanceId == caught.Id || item.InstanceId == interrupted.Id)
                .ToArray();
            await using var db = fixture.CreateDbContext();
            var reviewTask = await db.UserTasks.AsNoTracking().SingleAsync(item => item.InstanceId == caught.Id);
            Assert.Equal(3, reviewTask.NodeId);
            Assert.Equal(
                [(LifecycleEventTypes.TaskCreated, reviewTask.Id)],
                events.Where(item => item.InstanceId == caught.Id).Select(item => (item.Type, item.SourceId!.Value)));

            var hostTasks = await db.UserTasks.AsNoTracking()
                .Where(item => item.InstanceId == interrupted.Id)
                .OrderBy(item => item.Id)
                .ToListAsync();
            var host = hostTasks.Single(item => item.NodeId == 2);
            var continuation = hostTasks.Single(item => item.NodeId == 5);
            Assert.Equal((UserTaskStatuses.Cancelled, UserTaskStatuses.Active), (host.Status, continuation.Status));
            var boundaryEvents = events.Where(item => item.InstanceId == interrupted.Id).ToArray();
            Assert.Equal(
                [(LifecycleEventTypes.TaskCancelled, host.Id), (LifecycleEventTypes.TaskCreated, continuation.Id)],
                boundaryEvents.Select(item => (item.Type, item.SourceId!.Value)));
            Assert.Equal("active", boundaryEvents[0].Data.GetProperty("previousTaskStatus").GetString());
            await LifecycleEventIdentities.AssertAsync(fixture, events, "p20-recall-reason", signal);
        });
    }

    private static JsonElement Recall(string recallNumber) =>
        JsonSerializer.SerializeToElement(new { recallNumber });
}
