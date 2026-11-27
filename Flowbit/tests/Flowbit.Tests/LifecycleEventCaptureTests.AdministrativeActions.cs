using System.Net;
using System.Text.Json;
using Flowbit.Infrastructure.Entities;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Models;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// INT-02 producer cases P10 to P18: an administrative action records the task events of the changes it
/// commits, through the same capture triggers as a person's action, and a refused, stale, skipped, failed,
/// cancelled, or repeated action records nothing.
/// </summary>
public sealed partial class LifecycleEventCaptureTests
{
    private const string Administrator = "capture-administrator";
    private const string AdministrativeReason = "Capture override reason 5d1e";

    /// <summary>P10.</summary>
    [Fact]
    public async Task ImmediateAdministrativeAction_RecordsTheSourceTaskCompletedThenTheContinuation()
    {
        var model = AdministrativeTaskModel();
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var started = await StartAsync(await CreateWorkflowAsync(model));
            var review = Assert.Single(await TasksAsync(started.Id));
            var result = await ExecuteAdministrativeActionAsync(
                started.Id, AdministrativeRequest(await SingleAdministrativePositionAsync(started.Id), 201));
            Assert.Equal("running", result.Instance.Status);

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal(
                [LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated,
                 LifecycleEventTypes.TaskCompleted, LifecycleEventTypes.TaskCreated],
                events.Select(item => item.Type));
            var followUp = (await TasksAsync(started.Id)).Single(task => task.NodeId == 3);
            Assert.Equal((review.Id, review.Id, followUp.Id), (events[1].SourceId, events[2].SourceId, events[3].SourceId));
            var completed = LifecycleEventBodies.Deserialize<LifecycleEventEnvelopeDto<TaskLifecycleEventDataDto>>(events[2].Body);
            Assert.Equal(("completed", "ADMIN_REVIEW"), (completed.Data.TaskStatus, completed.Data.NodeExternalId));
            await AssertProducerIdentitiesAsync(events, Administrator, AdministrativeReason);
        });
    }

    /// <summary>P11.</summary>
    [Fact]
    public async Task RefusedImmediateAdministrativeActions_RecordNothing()
    {
        var model = AdministrativeTaskModel();
        model.SequenceFlows.Single(flow => flow.Id == 201).Variables =
            [new VariableModel { Id = 21, Name = "amount", DataType = WorkflowVariableTypes.Number, Required = true }];
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var workflowId = await CreateWorkflowAsync(model);
            var started = await StartAsync(workflowId);
            var other = await StartAsync(workflowId);
            var request = AdministrativeRequest(await SingleAdministrativePositionAsync(started.Id), 201) with
            {
                Variables = new() { ["amount"] = JsonSerializer.SerializeToElement(12) }
            };
            var before = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal(4, before.Count);

            var refusals = new (string Name, long InstanceId, ExecuteInstanceAdministrativeActionRequest Request, string User, string Roles, HttpStatusCode Expected)[]
            {
                ("stale fence", started.Id, request with { ExpectedTokenActivationId = Guid.NewGuid() },
                    Administrator, "admin", HttpStatusCode.Conflict),
                ("position of another instance", other.Id, request, Administrator, "admin", HttpStatusCode.NotFound),
                ("invalid input", started.Id,
                    request with { Variables = new() { ["amount"] = JsonSerializer.SerializeToElement("twelve") } },
                    Administrator, "admin", HttpStatusCode.BadRequest),
                ("caller without the role", started.Id, request, "capture-worker", "Worker", HttpStatusCode.Forbidden)
            };
            foreach (var (name, instanceId, refused, user, roles, expected) in refusals)
            {
                using var response = await SendAsync(
                    HttpMethod.Post, AdministrativePath(instanceId), refused, user, roles, suppressAdmin: true);
                Assert.True(expected == response.StatusCode,
                    $"{name}: expected {(int)expected} but received {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal(before.Select(item => item.Id), events.Select(item => item.Id));
            Assert.All(await TasksAsync(started.Id), task => Assert.Equal(UserTaskStatuses.Active, task.Status));
            await AssertProducerIdentitiesAsync(events, Administrator, AdministrativeReason);
        });
    }

    /// <summary>P12.</summary>
    [Fact]
    public async Task ForceParentOnAParallelVote_CancelsEachUnfinishedChildOnceAndContinuesOnce()
    {
        var model = AdministrativeVoteModel(MultiInstanceModes.Parallel, MultiInstanceSources.Cardinality);
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var started = await StartAsync(await CreateWorkflowAsync(model));
            var children = await TasksAsync(started.Id);
            Assert.Equal(3, children.Count);
            var voted = children.Single(task => task.ItemIndex == 0);
            await TakeTaskFlowAsync(voted.Id, 201, "capture-voter", "Worker");
            var before = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);

            var position = await SingleAdministrativePositionAsync(started.Id);
            Assert.Equal((AdministrativeActionPositionKinds.MultiInstanceExecution, 2),
                (position.Position.PositionKind, position.Position.AffectedTaskCount));
            await ExecuteAdministrativeActionAsync(started.Id, AdministrativeRequest(position, 201) with
            {
                MultiInstanceMode = AdministrativeActionMultiInstanceModes.ForceParent
            });

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            var added = events.Skip(before.Count).ToArray();
            Assert.Equal(
                [LifecycleEventTypes.TaskCancelled, LifecycleEventTypes.TaskCancelled, LifecycleEventTypes.TaskCreated],
                added.Select(item => item.Type));
            Assert.Equal([LifecycleEventTypes.TaskCreated, LifecycleEventTypes.TaskCompleted], TaskEventTypes(events, voted.Id));
            Assert.All(children.Where(task => task.Id != voted.Id), task => Assert.Equal(
                [LifecycleEventTypes.TaskCreated, LifecycleEventTypes.TaskCancelled], TaskEventTypes(events, task.Id)));
            Assert.All(added.Take(2), item => Assert.Equal(
                (UserTaskStatuses.Cancelled, UserTaskStatuses.Active),
                (item.Data.GetProperty("taskStatus").GetString(), item.Data.GetProperty("previousTaskStatus").GetString())));
            var continuation = (await TasksAsync(started.Id)).Single(task => task.NodeId == 3);
            Assert.Equal(continuation.Id, added[2].SourceId);
            await AssertProducerIdentitiesAsync(events, Administrator, AdministrativeReason, "capture-voter");
        });
    }

    /// <summary>P13.</summary>
    [Fact]
    public async Task CompleteAllChildrenOnASequentialVote_AnnouncesEachPendingChildBeforeItsCompletion()
    {
        var model = AdministrativeVoteModel(MultiInstanceModes.Sequential, MultiInstanceSources.Cardinality);
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var started = await StartAsync(await CreateWorkflowAsync(model));
            var children = (await TasksAsync(started.Id)).OrderBy(task => task.ItemIndex).ToArray();
            Assert.Equal(
                [UserTaskStatuses.Active, UserTaskStatuses.Pending, UserTaskStatuses.Pending],
                children.Select(task => task.Status));
            var before = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated], before.Select(item => item.Type));

            var position = await SingleAdministrativePositionAsync(started.Id);
            Assert.Equal(3, position.Position.AffectedTaskCount);
            await ExecuteAdministrativeActionAsync(started.Id, AdministrativeRequest(position, 201) with
            {
                MultiInstanceMode = AdministrativeActionMultiInstanceModes.CompleteAllChildren
            });

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.TaskCreated, LifecycleEventTypes.TaskCompleted], TaskEventTypes(events, children[0].Id));
            Assert.All(children.Skip(1), task => Assert.Equal(
                [LifecycleEventTypes.TaskCreated, LifecycleEventTypes.TaskCompleted], TaskEventTypes(events, task.Id)));
            var added = events.Skip(before.Count).ToArray();
            Assert.Equal(6, added.Length);
            Assert.Equal(LifecycleEventTypes.TaskCreated, added[^1].Type);
            var continuation = (await TasksAsync(started.Id)).Single(task => task.NodeId == 3);
            Assert.Equal(continuation.Id, added[^1].SourceId);
            Assert.Single(events, item => item.Type == LifecycleEventTypes.TaskCreated && item.SourceId == continuation.Id);
            Assert.All(await TasksAsync(started.Id), task => Assert.Equal(
                task.NodeId == 3 ? UserTaskStatuses.Active : UserTaskStatuses.Completed, task.Status));
            await AssertProducerIdentitiesAsync(events, Administrator, AdministrativeReason);
        });
    }

    /// <summary>P14: assigned pending children (collection) are announced as cancelled; unassigned ones (cardinality) are not.</summary>
    [Theory]
    [InlineData(MultiInstanceSources.Collection)]
    [InlineData(MultiInstanceSources.Cardinality)]
    public async Task ForceParentOnASequentialVote_CancelsOnlyTheChildrenThatWereAnnounced(string source)
    {
        var model = AdministrativeVoteModel(MultiInstanceModes.Sequential, source);
        var assigned = source == MultiInstanceSources.Collection;
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var started = await StartAsync(await CreateWorkflowAsync(model));
            var children = (await TasksAsync(started.Id)).OrderBy(task => task.ItemIndex).ToArray();
            Assert.Equal(
                [UserTaskStatuses.Active, UserTaskStatuses.Pending, UserTaskStatuses.Pending],
                children.Select(task => task.Status));
            Assert.All(children, task => Assert.Equal(assigned, task.Assignee is not null));
            var before = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);

            var position = await SingleAdministrativePositionAsync(started.Id);
            await ExecuteAdministrativeActionAsync(started.Id, AdministrativeRequest(position, 201) with
            {
                MultiInstanceMode = AdministrativeActionMultiInstanceModes.ForceParent
            });

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            var added = events.Skip(before.Count).ToArray();
            var cancelled = added.Where(item => item.Type == LifecycleEventTypes.TaskCancelled)
                .Select(item => (item.SourceId, Previous: item.Data.GetProperty("previousTaskStatus").GetString()))
                .ToArray();
            if (assigned)
            {
                Assert.Equal(
                    [(children[0].Id, UserTaskStatuses.Active), (children[1].Id, UserTaskStatuses.Pending), (children[2].Id, UserTaskStatuses.Pending)],
                    cancelled.Select(item => (item.SourceId!.Value, item.Previous)).OrderBy(item => item.Item1));
                Assert.All(children.Skip(1), task => Assert.Equal(
                    [LifecycleEventTypes.TaskAssigned, LifecycleEventTypes.TaskCancelled], TaskEventTypes(events, task.Id)));
            }
            else
            {
                Assert.Equal([(children[0].Id, UserTaskStatuses.Active)], cancelled.Select(item => (item.SourceId!.Value, item.Previous)));
                Assert.All(children.Skip(1), task => Assert.Empty(TaskEventTypes(events, task.Id)));
            }
            Assert.Equal(LifecycleEventTypes.TaskCreated, added[^1].Type);
            Assert.Equal(cancelled.Length + 1, added.Length);
            Assert.All(await TasksAsync(started.Id), task => Assert.Equal(
                task.NodeId == 3 ? UserTaskStatuses.Active : UserTaskStatuses.Cancelled, task.Status));
            await AssertProducerIdentitiesAsync(events,
                Administrator, AdministrativeReason, "capture-alice", "capture-bob", "capture-carol");
        });
    }

    /// <summary>P15.</summary>
    [Fact]
    public async Task TimerBoundaryBatchOnANonInterruptingBoundary_CancelsTheHostThenCreatesTheContinuation()
    {
        var model = AdministrativeTimerModel();
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var workflowId = await CreateWorkflowAsync(model);
            var started = await StartAsync(workflowId);
            var host = Assert.Single(await TasksAsync(started.Id));
            var before = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);

            var candidate = Assert.Single(await AdministrativeCandidatesAsync(workflowId));
            var batch = await CreateAdministrativeBatchAsync(
                workflowId, AdministrativeActionKinds.TimerBoundary, 401, 6, [candidate]);
            batch = await PrepareAndConfirmAsync(batch, expectedEligible: 1);
            await ProcessAdministrativeJobAsync(batch.ExecutionJobId!.Value);
            Assert.Equal(AdministrativeActionBatchStatuses.Completed, (await GetAdministrativeBatchAsync(batch.Summary.Id)).Summary.Status);

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            var added = events.Skip(before.Count).ToArray();
            Assert.Equal([LifecycleEventTypes.TaskCancelled, LifecycleEventTypes.TaskCreated], added.Select(item => item.Type));
            Assert.Equal(host.Id, added[0].SourceId);
            Assert.Equal(UserTaskStatuses.Active, added[0].Data.GetProperty("previousTaskStatus").GetString());
            var escalation = (await TasksAsync(started.Id)).Single(task => task.NodeId == 7);
            Assert.Equal(escalation.Id, added[1].SourceId);
            await AssertProducerIdentitiesAsync(events, Administrator, AdministrativeReason);
        });
    }

    /// <summary>
    /// P16 and the repeated execution job of P17: of three positions, only the eligible one records events; the
    /// one that moved before execution is skipped and the one whose continuation fails rolls back. Running the
    /// execution job again records nothing.
    /// </summary>
    [Fact]
    public async Task BatchOfThree_RecordsEventsForTheEligibleItemOnly_AndARepeatedExecutionJobNothing()
    {
        var model = AdministrativeScriptModel();
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var workflowId = await CreateWorkflowAsync(model);
            var eligible = await StartWithContinuationFailureAsync(workflowId, false);
            var moved = await StartWithContinuationFailureAsync(workflowId, false);
            var failing = await StartWithContinuationFailureAsync(workflowId, true);
            var candidates = await AdministrativeCandidatesAsync(workflowId);
            Assert.Equal(3, candidates.Count);

            var batch = await CreateAdministrativeBatchAsync(
                workflowId, AdministrativeActionKinds.DirectFlow, 201, null, candidates);
            batch = await PrepareAndConfirmAsync(batch, expectedEligible: 3);
            var movedTask = Assert.Single(await TasksAsync(moved));
            await TakeTaskFlowAsync(movedTask.Id, 201, "capture-worker", "Worker");
            var beforeExecution = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);

            await ProcessAdministrativeJobAsync(batch.ExecutionJobId!.Value);
            var detail = await GetAdministrativeBatchAsync(batch.Summary.Id);
            Assert.Equal(AdministrativeActionBatchStatuses.CompletedWithIssues, detail.Summary.Status);
            var items = await AdministrativeBatchItemsAsync(batch.Summary.Id);
            Assert.Equal(
                [(eligible, "succeeded"), (moved, "skipped"), (failing, "failed")],
                items.Select(item => (item.InstanceId, item.Status)).OrderBy(item => item.InstanceId));

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            var added = events.Skip(beforeExecution.Count).ToArray();
            Assert.Equal([LifecycleEventTypes.TaskCompleted, LifecycleEventTypes.TaskCreated], added.Select(item => item.Type));
            Assert.All(added, item => Assert.Equal(eligible, item.InstanceId));
            Assert.Equal([UserTaskStatuses.Active], (await TasksAsync(failing)).Select(task => task.Status));

            // A second run of the finished execution job finds nothing to do and records nothing.
            await RequeueJobAsync(batch.ExecutionJobId!.Value);
            try
            {
                await ProcessAdministrativeJobAsync(batch.ExecutionJobId!.Value);
            }
            finally
            {
                // A requeued job is due first, so a failure here must not leave it for later classes to lease.
                await CancelQueuedJobAsync(batch.ExecutionJobId!.Value);
            }
            Assert.Equal(events.Select(item => item.Id),
                (await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision)).Select(item => item.Id));
            await AssertProducerIdentitiesAsync(events, Administrator, AdministrativeReason, "capture-worker");
        });
    }

    /// <summary>P17: preparing, confirming twice, cancelling, and running the cancelled batch's execution job record nothing.</summary>
    [Fact]
    public async Task BatchPreparationConfirmationCancellationAndItsExecutionJob_RecordNothing()
    {
        var model = AdministrativeTaskModel();
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var workflowId = await CreateWorkflowAsync(model);
            var first = await StartAsync(workflowId);
            var second = await StartAsync(workflowId);
            var candidates = await AdministrativeCandidatesAsync(workflowId);
            var before = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal(4, before.Count);
            async Task AssertNothingAddedAsync(string step) => Assert.True(
                before.Select(item => item.Id).SequenceEqual(
                    (await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision)).Select(item => item.Id)),
                $"{step} recorded an event.");

            var batch = await CreateAdministrativeBatchAsync(
                workflowId, AdministrativeActionKinds.DirectFlow, 201, null, candidates);
            await AssertNothingAddedAsync("Creating the batch");
            await ProcessAdministrativeJobAsync(batch.PreparationJobId!.Value);
            await AssertNothingAddedAsync("Preparing the batch");
            batch = await GetAdministrativeBatchAsync(batch.Summary.Id);
            var confirmation = new ConfirmAdministrativeActionBatchRequest(
                batch.Summary.EligibleItemCount, batch.Summary.TotalAffectedTaskCount, batch.Summary.UpdatedAt);
            var confirmed = await ConfirmAdministrativeBatchAsync(batch.Summary.Id, confirmation);
            var replayed = await ConfirmAdministrativeBatchAsync(batch.Summary.Id, confirmation);
            Assert.Equal(confirmed.ExecutionJobId, replayed.ExecutionJobId);
            await AssertNothingAddedAsync("Confirming the batch twice");

            using (var cancel = await SendAsync(HttpMethod.Post, $"/api/administrative-action-batches/{batch.Summary.Id}/cancel",
                       new CancelAdministrativeActionBatchRequest(AdministrativeReason), Administrator, "admin", suppressAdmin: true))
            {
                Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            }
            await ProcessAdministrativeJobAsync(confirmed.ExecutionJobId!.Value);
            await AssertNothingAddedAsync("Cancelling the batch and running its execution job");
            Assert.Equal(AdministrativeActionBatchStatuses.Cancelled, (await GetAdministrativeBatchAsync(batch.Summary.Id)).Summary.Status);
            foreach (var instance in new[] { first, second })
            {
                Assert.Equal([UserTaskStatuses.Active], (await TasksAsync(instance.Id)).Select(task => task.Status));
            }
        });
    }

    /// <summary>P18.</summary>
    [Fact]
    public async Task AdministrativeActionOnAnAsyncAfterTask_RecordsTheCompletionAtOnceAndTheContinuationWhenItsJobRuns()
    {
        var model = AdministrativeTaskModel();
        model.FlowNodes.Single(node => node.Id == 2).AsyncAfter = true;
        await WithCaptureAsync(model.Id, AllTypes, async revision =>
        {
            var started = await StartAsync(await CreateWorkflowAsync(model));
            var review = Assert.Single(await TasksAsync(started.Id));
            await ExecuteAdministrativeActionAsync(
                started.Id, AdministrativeRequest(await SingleAdministrativePositionAsync(started.Id), 201));
            var afterAction = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal(
                [LifecycleEventTypes.InstanceStarted, LifecycleEventTypes.TaskCreated, LifecycleEventTypes.TaskCompleted],
                afterAction.Select(item => item.Type));
            Assert.Equal(review.Id, afterAction[2].SourceId);

            long jobId;
            await using (var db = fixture.CreateDbContext())
            {
                var job = await db.WorkflowJobs.AsNoTracking().SingleAsync(item => item.InstanceId == started.Id);
                Assert.Equal((WorkflowJobKinds.AsyncAfter, WorkflowJobStatuses.Queued), (job.Kind, job.Status));
                jobId = job.Id;
            }
            await ProcessAdministrativeJobAsync(jobId);

            var events = await WebhookTestDatabase.ReadEventsAsync(fixture.DataSource, revision);
            Assert.Equal([LifecycleEventTypes.TaskCreated], events.Skip(afterAction.Count).Select(item => item.Type));
            var followUp = (await TasksAsync(started.Id)).Single(task => task.NodeId == 3);
            Assert.Equal(followUp.Id, events[^1].SourceId);
            Assert.Single(events, item => item.Type == LifecycleEventTypes.TaskCompleted);
            await AssertProducerIdentitiesAsync(events, Administrator, AdministrativeReason);
        });
    }

    // Administrative models

    /// <summary>Start #1, review #2 (ADMIN_REVIEW), follow-up #3 (ADMIN_FOLLOW_UP), and end #4, joined by 101, 201, 301.</summary>
    private static WorkflowModel AdministrativeTaskModel()
    {
        var suffix = Guid.NewGuid().ToString("N");
        return new WorkflowModel
        {
            Id = "webhook-admin-" + suffix,
            Name = "Webhook administrative action " + suffix,
            InitialEventId = 1,
            FlowNodes =
            [
                new FlowNodeModel { Id = 1, Name = "Start", Type = BpmnFlowNodeTypes.StartEvent },
                new FlowNodeModel { Id = 2, Name = "Review", ExternalId = "ADMIN_REVIEW", Type = BpmnFlowNodeTypes.UserTask, Roles = ["Worker"] },
                new FlowNodeModel { Id = 3, Name = "Follow up", ExternalId = "ADMIN_FOLLOW_UP", Type = BpmnFlowNodeTypes.UserTask, Roles = ["Worker"] },
                new FlowNodeModel { Id = 4, Name = "Done", Type = BpmnFlowNodeTypes.EndEvent }
            ],
            SequenceFlows =
            [
                new SequenceFlowModel { Id = 101, SourceRef = 1, TargetRef = 2 },
                new SequenceFlowModel { Id = 201, Name = "Approve", SourceRef = 2, TargetRef = 3, Roles = ["Worker"] },
                new SequenceFlowModel { Id = 301, Name = "Close", SourceRef = 3, TargetRef = 4, Roles = ["Worker"] }
            ]
        };
    }

    /// <summary>
    /// A vote of three on node 2 (ADMIN_VOTE) that decides only after all items, then follow-up #3. A collection
    /// source assigns capture-alice, capture-bob, and capture-carol.
    /// </summary>
    private static WorkflowModel AdministrativeVoteModel(string mode, string source)
    {
        var model = AdministrativeTaskModel();
        model.Variables =
        [
            new VariableModel
            {
                Id = 1,
                Name = "results",
                DataType = WorkflowVariableTypes.Json,
                DefaultValue = JsonSerializer.SerializeToElement(Array.Empty<object>())
            },
            new VariableModel
            {
                Id = 2,
                Name = "reviewers",
                DataType = WorkflowVariableTypes.String,
                IsArray = true,
                DefaultValue = JsonSerializer.SerializeToElement(new[] { "capture-alice", "capture-bob", "capture-carol" })
            }
        ];
        var vote = model.FlowNodes.Single(node => node.Id == 2);
        vote.Name = "Vote";
        vote.ExternalId = "ADMIN_VOTE";
        vote.MultiInstance = new MultiInstanceModel
        {
            Mode = mode,
            Source = source,
            CollectionVariable = source == MultiInstanceSources.Collection ? "reviewers" : null,
            CardinalityExpression = source == MultiInstanceSources.Cardinality ? "3" : null,
            CompletionEvaluation = MultiInstanceCompletionEvaluations.AfterAll,
            ResultVariable = "results"
        };
        var approve = model.SequenceFlows.Single(flow => flow.Id == 201);
        approve.CompletionCondition = "CountFlow(201) >= 3";
        approve.CompletionPriority = 1;
        model.SequenceFlows.Add(new SequenceFlowModel
        {
            Id = 202,
            Name = "No result",
            SourceRef = 2,
            TargetRef = 3,
            IsDefault = true,
            IsSelectable = false
        });
        return model;
    }

    /// <summary>
    /// Host #2 (ADMIN_HOST) with the non-interrupting timer boundary #6, whose flow 401 leads to escalation #7
    /// (ADMIN_ESCALATION).
    /// </summary>
    private static WorkflowModel AdministrativeTimerModel()
    {
        var suffix = Guid.NewGuid().ToString("N");
        return new WorkflowModel
        {
            Id = "webhook-admin-timer-" + suffix,
            Name = "Webhook administrative timer " + suffix,
            InitialEventId = 1,
            FlowNodes =
            [
                new FlowNodeModel { Id = 1, Name = "Start", Type = BpmnFlowNodeTypes.StartEvent },
                new FlowNodeModel { Id = 2, Name = "Wait for approval", ExternalId = "ADMIN_HOST", Type = BpmnFlowNodeTypes.UserTask, Roles = ["Worker"] },
                new FlowNodeModel { Id = 3, Name = "Approved", Type = BpmnFlowNodeTypes.EndEvent },
                new FlowNodeModel
                {
                    Id = 6,
                    Name = "Reminder",
                    Type = BpmnFlowNodeTypes.TimerBoundaryEvent,
                    AttachedToRef = 2,
                    CancelActivity = false,
                    Timer = new TimerDefinitionModel { TimeDuration = "P2D" }
                },
                new FlowNodeModel { Id = 7, Name = "Escalate", ExternalId = "ADMIN_ESCALATION", Type = BpmnFlowNodeTypes.UserTask, Roles = ["Worker"] },
                new FlowNodeModel { Id = 8, Name = "Escalated", Type = BpmnFlowNodeTypes.EndEvent }
            ],
            SequenceFlows =
            [
                new SequenceFlowModel { Id = 101, SourceRef = 1, TargetRef = 2 },
                new SequenceFlowModel { Id = 201, Name = "Approve", SourceRef = 2, TargetRef = 3, Roles = ["Worker"] },
                new SequenceFlowModel { Id = 401, Name = "Remind", SourceRef = 6, TargetRef = 7 },
                new SequenceFlowModel { Id = 701, Name = "Close", SourceRef = 7, TargetRef = 8, Roles = ["Worker"] }
            ]
        };
    }

    /// <summary>
    /// The task model with script #5 between review #2 and follow-up #3. The script fails when the start's
    /// failContinuation is true.
    /// </summary>
    private static WorkflowModel AdministrativeScriptModel()
    {
        var model = AdministrativeTaskModel();
        model.FlowNodes.Single(node => node.Id == 1).Variables =
        [
            new VariableModel
            {
                Id = 11,
                Name = "failContinuation",
                DataType = WorkflowVariableTypes.Boolean,
                Required = false,
                DefaultValue = JsonSerializer.SerializeToElement(false)
            }
        ];
        model.FlowNodes.Add(new FlowNodeModel
        {
            Id = 5,
            Name = "Check the continuation",
            Type = BpmnFlowNodeTypes.ScriptTask,
            ScriptFormat = ScriptFormats.JavaScript,
            Script = "if (execution.getVariable('failContinuation') === true) { throw new Error('capture continuation probe'); }"
        });
        model.SequenceFlows.Single(flow => flow.Id == 201).TargetRef = 5;
        model.SequenceFlows.Add(new SequenceFlowModel { Id = 501, SourceRef = 5, TargetRef = 3 });
        return model;
    }

    // Administrative requests

    private static string AdministrativePath(long instanceId) => $"/api/instances/{instanceId}/administrative-actions";

    private Task<HttpResponseMessage> SendAsAdministratorAsync(HttpMethod method, string path, object? body = null) =>
        SendAsync(method, path, body, Administrator, "admin", suppressAdmin: true);

    private async Task<long> StartWithContinuationFailureAsync(long workflowId, bool fail)
    {
        using var response = await SendAsync(
            HttpMethod.Post,
            "/api/instances?detail=full",
            new StartInstanceRequest(workflowId, null, null, new Dictionary<string, JsonElement>
            {
                ["failContinuation"] = JsonSerializer.SerializeToElement(fail)
            }),
            roles: "User");
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await ReadAsync<InstanceDetailDto>(response)).Id;
    }

    private async Task<InstanceAdministrativeActionPositionDto> SingleAdministrativePositionAsync(long instanceId)
    {
        using var response = await SendAsAdministratorAsync(HttpMethod.Get, AdministrativePath(instanceId) + "?page=1&pageSize=50");
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return Assert.Single((await ReadAsync<PagedResult<InstanceAdministrativeActionPositionDto>>(response)).Items);
    }

    private static ExecuteInstanceAdministrativeActionRequest AdministrativeRequest(
        InstanceAdministrativeActionPositionDto selected, int flowId) => new()
    {
        ExpectedWorkflowDefinitionId = selected.Position.WorkflowDefinitionId,
        SourceNodeId = selected.Position.NodeId,
        FlowId = flowId,
        PositionKind = selected.Position.PositionKind,
        PositionId = selected.Position.PositionId,
        ExpectedTokenId = selected.Position.TokenId,
        ExpectedTokenActivationId = selected.Position.TokenActivationId,
        ExpectedPositionUpdatedAt = selected.Position.PositionUpdatedAt,
        ExpectedAffectedTaskCount = selected.Position.AffectedTaskCount,
        Reason = AdministrativeReason
    };

    private async Task<AdministrativeActionResultDto> ExecuteAdministrativeActionAsync(
        long instanceId, ExecuteInstanceAdministrativeActionRequest request)
    {
        using var response = await SendAsAdministratorAsync(HttpMethod.Post, AdministrativePath(instanceId), request);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await ReadAsync<AdministrativeActionResultDto>(response);
    }

    private async Task<IReadOnlyList<AdministrativeActionCandidateDto>> AdministrativeCandidatesAsync(long workflowId)
    {
        using var response = await SendAsAdministratorAsync(
            HttpMethod.Post,
            "/api/administrative-actions/candidates/search",
            new AdministrativeActionCandidateSearchRequest
            {
                WorkflowDefinitionId = workflowId,
                SourceNodeId = 2,
                Page = 1,
                PageSize = 50
            });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadAsync<PagedResult<AdministrativeActionCandidateDto>>(response)).Items;
    }

    private async Task<AdministrativeActionBatchDetailDto> CreateAdministrativeBatchAsync(
        long workflowId,
        string actionKind,
        int flowId,
        int? boundaryNodeId,
        IEnumerable<AdministrativeActionCandidateDto> candidates)
    {
        using var response = await SendAsAdministratorAsync(
            HttpMethod.Post,
            "/api/administrative-action-batches",
            new CreateAdministrativeActionBatchRequest(
                workflowId,
                2,
                actionKind,
                flowId,
                boundaryNodeId,
                null,
                AdministrativeReason,
                null,
                new AdministrativeActionBatchSelectionDto(
                    AdministrativeActionBatchSelectionModes.Explicit,
                    [.. candidates.Select(candidate =>
                        new AdministrativeActionPositionReferenceDto(candidate.PositionKind, candidate.PositionId))],
                    null,
                    null),
                $"capture-batch-{Guid.NewGuid():N}"));
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return await ReadAsync<AdministrativeActionBatchDetailDto>(response);
    }

    private async Task<AdministrativeActionBatchDetailDto> PrepareAndConfirmAsync(
        AdministrativeActionBatchDetailDto batch, int expectedEligible)
    {
        await ProcessAdministrativeJobAsync(batch.PreparationJobId!.Value);
        batch = await GetAdministrativeBatchAsync(batch.Summary.Id);
        Assert.Equal((AdministrativeActionBatchStatuses.Ready, expectedEligible),
            (batch.Summary.Status, batch.Summary.EligibleItemCount));
        batch = await ConfirmAdministrativeBatchAsync(batch.Summary.Id, new ConfirmAdministrativeActionBatchRequest(
            batch.Summary.EligibleItemCount, batch.Summary.TotalAffectedTaskCount, batch.Summary.UpdatedAt));
        Assert.Equal(AdministrativeActionBatchStatuses.Queued, batch.Summary.Status);
        return batch;
    }

    private async Task<AdministrativeActionBatchDetailDto> ConfirmAdministrativeBatchAsync(
        long batchId, ConfirmAdministrativeActionBatchRequest request)
    {
        using var response = await SendAsAdministratorAsync(
            HttpMethod.Post, $"/api/administrative-action-batches/{batchId}/confirm", request);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await ReadAsync<AdministrativeActionBatchDetailDto>(response);
    }

    private async Task<AdministrativeActionBatchDetailDto> GetAdministrativeBatchAsync(long batchId)
    {
        using var response = await SendAsAdministratorAsync(HttpMethod.Get, $"/api/administrative-action-batches/{batchId}");
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await ReadAsync<AdministrativeActionBatchDetailDto>(response);
    }

    private async Task<IReadOnlyList<AdministrativeActionBatchItemDto>> AdministrativeBatchItemsAsync(long batchId)
    {
        using var response = await SendAsAdministratorAsync(
            HttpMethod.Get, $"/api/administrative-action-batches/{batchId}/items?page=1&pageSize=200");
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadAsync<PagedResult<AdministrativeActionBatchItemDto>>(response)).Items;
    }

    /// <summary>
    /// Runs one job in the test process, as the batch test classes' ProcessBatchJobAsync does: it is made due
    /// first, and leases are processed until it has left the queue. Another class's leftover job that is leased
    /// first is processed too, as the Worker would.
    /// </summary>
    private async Task ProcessAdministrativeJobAsync(long jobId)
    {
        for (var round = 0; round < 20; round++)
        {
            await using (var db = fixture.CreateDbContext())
            {
                // Due a minute ago, so the job is due even when the database clock runs behind this machine's.
                var open = await db.WorkflowJobs
                    .Where(job => job.Id == jobId
                        && (job.Status == WorkflowJobStatuses.Queued || job.Status == WorkflowJobStatuses.Retry))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(job => job.Priority, 1_000_000)
                        .SetProperty(job => job.DueAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
                if (open == 0)
                {
                    return;
                }
            }

            await using var scope = fixture.Factory.Services.CreateAsyncScope();
            var leases = await scope.ServiceProvider.GetRequiredService<IWorkflowJobRepository>().LeaseRunnableAsync(
                new WorkflowJobLeaseRequest($"capture-admin-{Guid.NewGuid():N}", 1, 1, 4, TimeSpan.FromMinutes(2)),
                CancellationToken.None);
            foreach (var lease in leases)
            {
                await scope.ServiceProvider.GetRequiredService<IWorkflowJobProcessor>()
                    .ProcessAsync(lease, CancellationToken.None);
            }
        }

        Assert.Fail($"Job #{jobId} did not finish.");
    }

    /// <summary>
    /// Returns a finished job to the queue, as a lost acknowledgement would let it run again. Its attempts are
    /// kept, so its next attempt has a number of its own, and it gets one more attempt as an incident retry does.
    /// </summary>
    private async Task RequeueJobAsync(long jobId)
    {
        var changed = await WebhookTestDatabase.CountEventsAsync(fixture.DataSource, """
            WITH requeued AS (
                UPDATE flowbit.workflow_jobs
                   SET "Status" = 'queued', "CompletedAt" = NULL, "UpdatedAt" = now(),
                       "MaxAttempts" = GREATEST("MaxAttempts", "AttemptCount" + 1)
                 WHERE "Id" = @id AND "Status" = 'completed'
                RETURNING 1)
            SELECT count(*) FROM requeued
            """, ("id", jobId));
        Assert.Equal(1, changed);
    }

    private Task CancelQueuedJobAsync(long jobId) => WebhookTestDatabase.ExecuteAsync(fixture.DataSource, """
        UPDATE flowbit.workflow_jobs
           SET "Status" = 'cancelled', "CompletedAt" = now(), "UpdatedAt" = now()
         WHERE "Id" = @id AND "Status" IN ('queued', 'retry')
        """, ("id", jobId));
}
