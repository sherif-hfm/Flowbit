using System.Text.Json;
using Flowbit.Infrastructure.Data;
using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Abstractions;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Flowbit.Shared.Dtos;
using Flowbit.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Flowbit.Tests;

[Collection(PostgresApiCollection.Name)]
public sealed partial class RetentionRepositoryTests(PostgresApiFixture fixture)
{
    [Fact]
    public async Task OperationalDefaultsInitializeOnceAndCannotOverwriteSavedKeepForever()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        await using (var db = fixture.CreateDbContext())
            await db.RetentionPolicies.Where(p => p.Category == RetentionCategories.CompletedJobs
                || p.Category == RetentionCategories.ResolvedIncidents)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.IsInitialized, false));
        await scope.Repository.InitializeAsync(30, 90, default);
        var policies = (await scope.Repository.GetAsync(default)).Policies;
        Assert.Equal(30, policies.Single(p => p.Category == RetentionCategories.CompletedJobs).RetentionDays);
        Assert.Equal(90, policies.Single(p => p.Category == RetentionCategories.ResolvedIncidents).RetentionDays);
        var previous = policies.Single(p => p.Category == RetentionCategories.CompletedJobs);
        await scope.PolicyAsync(RetentionCategories.CompletedJobs, null);
        await scope.Repository.InitializeAsync(3, 9, default);
        Assert.Null((await scope.Repository.GetAsync(default)).Policies.Single(p => p.Category == RetentionCategories.CompletedJobs).RetentionDays);
        // Persisted policies no longer depend on legacy bootstrap inputs.
        await scope.Repository.InitializeAsync(-1, int.MaxValue, default);
        await Assert.ThrowsAsync<WorkflowConflictException>(() => scope.Repository.UpdatePolicyAsync(
            previous.Category, new(1, previous.Revision), "test", default));
        await Assert.ThrowsAsync<WorkflowDomainException>(() => scope.Repository.UpdatePolicyAsync(
            "unknown", new(1, 1), "test", default));
    }

    [Fact]
    public async Task HistoryClearsSettledCallSnapshotsAndKeepsTheRelationshipAndAnUndeliveredResult()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var old = scope.Now.AddDays(-60);
        var (definition, instances) = await scope.WorkflowAsync("completed", "completed", "running", "completed");
        var settledParent = instances[0];
        var settledChild = instances[1];
        var waitingParent = instances[2];
        var waitingChild = instances[3];
        long settledId, waitingId;
        await using (var db = fixture.CreateDbContext())
        {
            foreach (var childId in new[] { settledChild, waitingChild })
            {
                await db.WorkflowInstances.Where(instance => instance.Id == childId).ExecuteUpdateAsync(set => set
                    .SetProperty(instance => instance.CallRootInstanceId, (long?)(childId == settledChild ? settledParent : waitingParent))
                    .SetProperty(instance => instance.CallDepth, 1));
            }

            var tokens = new[] { settledParent, waitingParent }.Select(id => new ExecutionTokenEntity
            {
                InstanceId = id, NodeId = 2, NodeName = "Call", NodeType = BpmnFlowNodeTypes.CallActivity,
                Status = id == settledParent ? "completed" : "active"
            }).ToArray();
            db.ExecutionTokens.AddRange(tokens);
            await db.SaveChangesAsync();

            var snapshot = JsonDocument.Parse("""{ "values": { "amount": 5 } }""");
            CallActivityExecutionEntity Invocation(long parent, long child, long token, string state) => new()
            {
                ParentInstanceId = parent, ParentTokenId = token, ActivationId = Guid.NewGuid(), ParentNodeId = 2,
                RootInstanceId = parent, ChildDepth = 1, ParentDefinitionId = definition.Id,
                TargetWorkflowKey = scope.Prefix, ChildDefinitionId = definition.Id, ChildStartEventId = 1,
                ChildInstanceId = child, State = state, CapacityReserved = state == CallInvocationStates.Running,
                CreatedAt = old, AdmittedAt = old, StartedAt = old,
                SettledAt = state == CallInvocationStates.Running ? null : old,
                ContractJson = snapshot, InputValuesJson = snapshot
            };
            var settled = Invocation(settledParent, settledChild, tokens[0].Id, CallInvocationStates.Completed);
            var waiting = Invocation(waitingParent, waitingChild, tokens[1].Id, CallInvocationStates.Running);
            db.CallActivityExecutions.AddRange(settled, waiting);
            await db.SaveChangesAsync();
            settledId = settled.Id;
            waitingId = waiting.Id;
            db.CallActivityResults.AddRange(
                new CallActivityResultEntity { ChildInstanceId = settledChild, InvocationId = settledId,
                    Outcome = "completed", OutputValuesJson = snapshot, CapturedAt = old },
                new CallActivityResultEntity { ChildInstanceId = waitingChild, InvocationId = waitingId,
                    Outcome = "completed", OutputValuesJson = snapshot, CapturedAt = old });
            db.InstanceHistory.AddRange(instances.Select(id => new InstanceHistoryEntity
            {
                InstanceId = id, WorkflowDefinitionId = definition.Id, FromStepId = 1, ToStepId = 2, PerformedAt = old
            }));
            await db.SaveChangesAsync();
        }

        await scope.PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        await scope.RunAsync();

        await using (var db = fixture.CreateDbContext())
        {
            var settled = await db.CallActivityExecutions.AsNoTracking().SingleAsync(call => call.Id == settledId);
            Assert.NotNull(settled.SnapshotsPrunedAt);
            Assert.Null(settled.ContractJson);
            Assert.Null(settled.InputValuesJson);
            Assert.Equal(settledChild, settled.ChildInstanceId);
            Assert.Equal(CallInvocationStates.Completed, settled.State);
            var settledResult = await db.CallActivityResults.AsNoTracking().SingleAsync(result => result.InvocationId == settledId);
            Assert.Null(settledResult.OutputValuesJson);
            Assert.Equal("completed", settledResult.Outcome);

            // The waiting parent is not terminal, and its finished child's result still awaits delivery.
            var waiting = await db.CallActivityExecutions.AsNoTracking().SingleAsync(call => call.Id == waitingId);
            Assert.Null(waiting.SnapshotsPrunedAt);
            Assert.NotNull(waiting.ContractJson);
            Assert.NotNull(waiting.InputValuesJson);
            var waitingResult = await db.CallActivityResults.AsNoTracking().SingleAsync(result => result.InvocationId == waitingId);
            Assert.NotNull(waitingResult.OutputValuesJson);
        }
    }

    [Fact]
    public async Task HistoryClearsSettledAutomaticBodyPayloadsAndKeepsItemResults()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var old = scope.Now.AddDays(-60);
        var (definition, instances) = await scope.WorkflowAsync("completed", "running");
        long[] bodyIds = [], snapshotIds = [];
        try
        {
            await using (var db = fixture.CreateDbContext())
            {
                var tokens = instances.Select(id => new ExecutionTokenEntity
                {
                    InstanceId = id, NodeId = 2, NodeName = "Body", NodeType = BpmnFlowNodeTypes.ServiceTask,
                    Status = id == instances[0] ? "completed" : "active"
                }).ToArray();
                db.ExecutionTokens.AddRange(tokens);
                await db.SaveChangesAsync();
                MultiInstanceExecutionEntity Body(ExecutionTokenEntity token, bool settled) => new()
                {
                    InstanceId = token.InstanceId, TokenId = token.Id, NodeId = 2, WorkflowDefinitionId = definition.Id,
                    ActivationId = Guid.NewGuid(), ActivityKind = BpmnFlowNodeTypes.ServiceTask, ResultVariable = "results",
                    AggregateScope = "instance", AggregateValueVersion = 1, MaxInstances = 10, EffectiveConcurrency = 1,
                    TotalCount = 1, CompletedCount = settled ? 1 : 0, ResultBytes = 20,
                    Phase = settled ? "settled" : "running", Status = settled ? "completed" : "active",
                    CreatedAt = old, UpdatedAt = old, CompletedAt = settled ? old : null,
                    InputSnapshot = new WorkflowJobSnapshotEntity
                    {
                        Kind = "automaticMultiInstance", VariablesJson = JsonDocument.Parse("""{ "collection": ["private"] }"""),
                        InvocationJson = JsonDocument.Parse("""{ "User": "causal" }"""), EvaluationTime = old, SizeBytes = 60, CreatedAt = old
                    },
                    ActivityItems =
                    [
                        new()
                        {
                            InstanceId = token.InstanceId, ItemIndex = 0, Status = settled ? "completed" : "active",
                            Phase = settled ? "settled" : "publication", StartedAt = old, CompletedAt = settled ? old : null,
                            StagedInputJson = JsonDocument.Parse("""{ "staged": 1 }"""),
                            CandidateJson = JsonDocument.Parse("""{ "candidate": 1 }"""),
                            ResultJson = JsonDocument.Parse("""{ "answer": 42 }"""), CreatedAt = old, UpdatedAt = old
                        }
                    ]
                };
                var bodies = new[] { Body(tokens[0], settled: true), Body(tokens[1], settled: false) };
                db.MultiInstanceExecutions.AddRange(bodies);
                db.InstanceHistory.AddRange(instances.Select(id => new InstanceHistoryEntity
                {
                    InstanceId = id, WorkflowDefinitionId = definition.Id, FromStepId = 1, ToStepId = 2, PerformedAt = old
                }));
                await db.SaveChangesAsync();
                bodyIds = bodies.Select(body => body.Id).ToArray();
                snapshotIds = bodies.Select(body => body.InputSnapshotId!.Value).ToArray();
            }

            await scope.PolicyAsync(RetentionCategories.WorkflowHistory, 30);
            await scope.RunAsync();

            await using var verify = fixture.CreateDbContext();
            var settledSnapshot = await verify.WorkflowJobSnapshots.AsNoTracking().SingleAsync(row => row.Id == snapshotIds[0]);
            Assert.Equal("{}", settledSnapshot.VariablesJson.RootElement.GetRawText());
            Assert.Null(settledSnapshot.InvocationJson);
            Assert.Equal(2, settledSnapshot.SizeBytes);
            var settledItem = await verify.MultiInstanceActivityItems.AsNoTracking().SingleAsync(row => row.MultiInstanceExecutionId == bodyIds[0]);
            Assert.Null(settledItem.StagedInputJson);
            Assert.Null(settledItem.CandidateJson);
            Assert.Equal(42, settledItem.ResultJson!.RootElement.GetProperty("answer").GetInt32());

            // A running instance is never pruned, and its open body keeps everything.
            var openSnapshot = await verify.WorkflowJobSnapshots.AsNoTracking().SingleAsync(row => row.Id == snapshotIds[1]);
            Assert.Equal("private", openSnapshot.VariablesJson.RootElement.GetProperty("collection")[0].GetString());
            var openItem = await verify.MultiInstanceActivityItems.AsNoTracking().SingleAsync(row => row.MultiInstanceExecutionId == bodyIds[1]);
            Assert.NotNull(openItem.StagedInputJson);
            Assert.NotNull(openItem.CandidateJson);
        }
        finally
        {
            // The scope deletes its instances; bodies and their restricted snapshots go first.
            await using var cleanup = fixture.CreateDbContext();
            await cleanup.MultiInstanceExecutions.Where(row => bodyIds.Contains(row.Id)).ExecuteDeleteAsync();
            await cleanup.WorkflowJobSnapshots.Where(row => snapshotIds.Contains(row.Id)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task HistoryUsesFinishClockAndPreservesPermanentMessageReceiptsAndFlowSummaries()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var old = scope.Now.AddDays(-60);
        var (definition, instances) = await scope.WorkflowAsync("completed", "cancelled", "faulted", "running", "completed");
        long pinnedId;
        await using (var db = fixture.CreateDbContext())
        {
            var recent = await db.WorkflowInstances.FindAsync(instances[4]);
            recent!.FinishedAt = scope.Now.AddDays(-2);
            var histories = instances.Select(id => new InstanceHistoryEntity
            {
                InstanceId = id, WorkflowDefinitionId = definition.Id, FromStepId = 1, ToStepId = 2,
                PerformedAt = old
            }).ToArray();
            db.InstanceHistory.AddRange(histories);
            var pinned = new InstanceHistoryEntity { InstanceId = instances[0], WorkflowDefinitionId = definition.Id,
                FromStepId = 1, ToStepId = 2, PerformedAt = old };
            db.InstanceHistory.Add(pinned);
            db.SequenceFlowOccurrences.Add(new() { InstanceId = instances[0], WorkflowDefinitionId = definition.Id,
                SequenceFlowId = 1, SourceNodeId = 1, TargetNodeId = 2, Kind = "automatic", IsTraversal = true, OccurredAt = old });
            db.SequenceFlowSummaries.Add(new() { InstanceId = instances[0], SequenceFlowId = 1, TraversalCount = 9 });
            await db.SaveChangesAsync();
            pinnedId = pinned.Id;
            db.MessageDeliveryReceipts.Add(new() { InstanceId = instances[0], IdempotencyKey = "permanent",
                WaitHistoryId = pinned.Id, SourceNodeId = 2, CorrelationHeaderName = "Idempotency-Key" });
            await db.SaveChangesAsync();
        }
        await scope.PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        var preview = await scope.Repository.PreviewAsync(new(RetentionCategories.WorkflowHistory, 30), default);
        Assert.True(preview.Tables.Single(t => t.Table == "instance_history").ProtectedCount >= 1);
        await scope.RunAsync();
        await using var verify = fixture.CreateDbContext();
        Assert.Equal(new[] { pinnedId }, await verify.InstanceHistory.Where(h => h.InstanceId == instances[0]).Select(h => h.Id).ToArrayAsync());
        Assert.False(await verify.SequenceFlowOccurrences.AnyAsync(h => h.InstanceId == instances[0]));
        Assert.Equal(9, (await verify.SequenceFlowSummaries.SingleAsync(h => h.InstanceId == instances[0])).TraversalCount);
        Assert.Equal(1, await verify.MessageDeliveryReceipts.CountAsync(h => h.InstanceId == instances[0]));
        var owned = await verify.WorkflowInstances.Where(i => instances.Contains(i.Id)).OrderBy(i => i.Id).ToArrayAsync();
        Assert.All(owned.Take(3), item => { Assert.NotNull(item.HistoryPrunedAt); Assert.Equal(old, item.FinishedAt); });
        Assert.All(owned.Skip(3), item => Assert.Null(item.HistoryPrunedAt));
        Assert.All(owned, item => Assert.Null(item.NodeActivityPrunedAt));
        Assert.Equal(2, await verify.InstanceHistory.CountAsync(h => h.InstanceId == instances[3] || h.InstanceId == instances[4]));
    }

    [Fact]
    public async Task VariableAndNodePruningPreservesProjectionSourcesAndKeyedAuditReceipts()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var (definition, instances) = await scope.WorkflowAsync("completed");
        var instanceId = instances[0];
        long oldVisit, currentVisit, oldVariable, currentVariable, keyedAudit, oldAudit;
        await using (var db = fixture.CreateDbContext())
        {
            var token = new ExecutionTokenEntity { InstanceId = instanceId, NodeId = 1, NodeName = "task",
                NodeType = "task", Status = "completed" };
            db.ExecutionTokens.Add(token);
            await db.SaveChangesAsync();
            var visits = Enumerable.Range(0, 2).Select(_ => new NodeExecutionEntity
            {
                InstanceId = instanceId, WorkflowDefinitionId = definition.Id, ExecutionTokenId = token.Id,
                NodeId = 1, NodeName = "task", NodeType = "task", Status = "completed", CompletionReason = "normal",
                CreatedAt = scope.Now.AddDays(-61), StartedAt = scope.Now.AddDays(-61),
                UpdatedAt = scope.Now.AddDays(-60), CompletedAt = scope.Now.AddDays(-60)
            }).ToArray();
            var audits = new[] { new InstanceVariableUpdateAuditEntity(), new InstanceVariableUpdateAuditEntity { IdempotencyKey = "keep" } };
            foreach (var audit in audits) { audit.InstanceId = instanceId; audit.WorkflowDefinitionId = definition.Id;
                audit.PerformedBy = "test"; audit.PerformedAt = scope.Now.AddDays(-60); }
            db.NodeExecutions.AddRange(visits); db.InstanceVariableUpdates.AddRange(audits);
            await db.SaveChangesAsync();
            oldVisit = visits[0].Id; currentVisit = visits[1].Id; oldAudit = audits[0].Id; keyedAudit = audits[1].Id;
            var history = new[]
            {
                new InstanceVariableEntity { InstanceId = instanceId, NodeExecutionId = oldVisit,
                    InstanceVariableUpdateAuditId = oldAudit, VariableName = "value", ValueJson = JsonDocument.Parse("1") },
                new InstanceVariableEntity { InstanceId = instanceId, NodeExecutionId = currentVisit,
                    InstanceVariableUpdateAuditId = keyedAudit, VariableName = "value", ValueJson = JsonDocument.Parse("2") }
            };
            db.InstanceVariables.AddRange(history); await db.SaveChangesAsync();
            oldVariable = history[0].Id; currentVariable = history[1].Id;
            // A projection that no longer has history is still independently preserved.
            db.InstanceVariableCurrentValues.Add(new() { InstanceId = instanceId, VariableName = "legacy",
                SourceVariableId = long.MaxValue, ValueJson = JsonDocument.Parse("42"), SetAt = scope.Now });
            await db.SaveChangesAsync();
        }
        foreach (var category in new[] { RetentionCategories.VariableHistory, RetentionCategories.NodeActivity, RetentionCategories.AdministrativeAudits })
            await scope.PolicyAsync(category, 30);
        await scope.RunAsync();
        await using var verify = fixture.CreateDbContext();
        Assert.False(await verify.InstanceVariables.AnyAsync(v => v.Id == oldVariable));
        Assert.True(await verify.InstanceVariables.AnyAsync(v => v.Id == currentVariable));
        Assert.False(await verify.NodeExecutions.AnyAsync(v => v.Id == oldVisit));
        Assert.True(await verify.NodeExecutions.AnyAsync(v => v.Id == currentVisit));
        Assert.False(await verify.InstanceVariableUpdates.AnyAsync(v => v.Id == oldAudit));
        Assert.True(await verify.InstanceVariableUpdates.AnyAsync(v => v.Id == keyedAudit));
        Assert.Equal(2, await verify.InstanceVariableCurrentValues.CountAsync(v => v.InstanceId == instanceId));
        Assert.Equal("42", (await verify.InstanceVariableCurrentValues.SingleAsync(v => v.InstanceId == instanceId && v.VariableName == "legacy")).ValueJson.RootElement.GetRawText());
        var retainedInstance = await verify.WorkflowInstances.SingleAsync(row => row.Id == instanceId);
        Assert.Equal(scope.Now, retainedInstance.NodeActivityPrunedAt);
        Assert.Equal(scope.Now, retainedInstance.UpdatedAt);
    }

    [Fact]
    public async Task NodePruningMarksOnlyActualDeletionsAndKeepsFirstTimestampAcrossBatches()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var (definition, instances) = await scope.WorkflowAsync("completed", "completed", "running");
        var old = scope.Now.AddDays(-60);
        await using (var db = fixture.CreateDbContext())
        {
            foreach (var instanceId in instances)
            {
                var token = new ExecutionTokenEntity { InstanceId = instanceId, NodeId = 1, NodeName = "Visit", NodeType = "task", Status = "completed" };
                db.ExecutionTokens.Add(token);
                await db.SaveChangesAsync();
                var visits = Enumerable.Range(0, instanceId == instances[0] ? 2 : 1).Select(_ => new NodeExecutionEntity
                {
                    InstanceId = instanceId, WorkflowDefinitionId = definition.Id, ExecutionTokenId = token.Id,
                    NodeId = 1, NodeName = "Visit", NodeType = "task", Status = "completed", CompletionReason = "normal",
                    CreatedAt = old, StartedAt = old, UpdatedAt = old, CompletedAt = old
                }).ToArray();
                db.NodeExecutions.AddRange(visits);
                await db.SaveChangesAsync();
                if (instanceId == instances[1])
                {
                    token.CurrentNodeExecutionId = visits[0].Id;
                    await db.SaveChangesAsync();
                }
            }
        }
        await scope.PolicyAsync(RetentionCategories.NodeActivity, 30);
        // The first instance's two visits go in two batches an hour apart: the first deletion
        // time stays, and the instance's revision moves with each batch.
        await scope.Repository.RequestRunAsync("retention-test", default);
        var first = await scope.TickAsync(batchSize: 1);
        Assert.Equal(1, first.DeletedRows);
        scope.AdvanceTime(TimeSpan.FromHours(1));
        await scope.RunAsync(batchSize: 1);
        await using var verify = fixture.CreateDbContext();
        Assert.False(await verify.NodeExecutions.AnyAsync(row => row.InstanceId == instances[0]));
        Assert.Single(await verify.NodeExecutions.Where(row => row.InstanceId == instances[1]).ToArrayAsync());
        Assert.Single(await verify.NodeExecutions.Where(row => row.InstanceId == instances[2]).ToArrayAsync());
        var deleted = await verify.WorkflowInstances.SingleAsync(row => row.Id == instances[0]);
        Assert.Equal(scope.Now, deleted.NodeActivityPrunedAt);
        Assert.Equal(scope.Now, deleted.HistoryPrunedAt);
        Assert.Equal(scope.Now.AddHours(1), deleted.UpdatedAt);
        Assert.True(deleted.NodeActivityFromCreation);
        Assert.All(await verify.WorkflowInstances.Where(row => row.Id == instances[1] || row.Id == instances[2]).ToArrayAsync(), row =>
        {
            Assert.Null(row.NodeActivityPrunedAt);
            Assert.Null(row.HistoryPrunedAt);
            Assert.Equal(old, row.UpdatedAt);
        });
    }

    [Fact]
    public async Task SharedRevisionPruningPreservesCurrentValueMetadataAndReplayRevisions()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var (definition, instances) = await scope.WorkflowAsync("completed", "running");
        long sharedId;
        long[] revisions;
        await using (var db = fixture.CreateDbContext())
        {
            var variable = new SharedVariableEntity { Key = scope.Prefix, DataType = "string", Status = "active",
                CurrentRevision = 1, ValueRevision = 0, CreatedByKind = "user", CreatedById = "test",
                UpdatedByKind = "user", UpdatedById = "test" };
            db.SharedVariables.Add(variable); await db.SaveChangesAsync();
            sharedId = variable.Id; scope.SharedIds.Add(sharedId);
            // Unique global revision numbers, independent of whichever tests ran first.
            var first = 1_000_000_000L + sharedId * 100;
            var rows = Enumerable.Range(1, 7).Select(n => new SharedVariableRevisionEntity
            {
                SharedVariableId = sharedId, Revision = first + n, Operation = "set", HasValue = true,
                ValueChanged = true, ValueJson = JsonDocument.Parse("\"value\""), CallerKind = "user", CallerId = "test",
                Source = "test", CreatedAt = scope.Now.AddDays(-60),
                InstanceId = n == 1 ? instances[0] : n == 7 ? instances[1] : null,
                WorkflowDefinitionId = n is 1 or 7 ? definition.Id : null
            }).ToArray();
            db.SharedVariableRevisions.AddRange(rows); await db.SaveChangesAsync();
            revisions = rows.Select(r => r.Id).ToArray();
            variable.CurrentRevision = rows[5].Revision; variable.ValueRevision = rows[4].Revision;
            db.SharedVariableCurrentValues.Add(new() { SharedVariableId = sharedId,
                SourceRevisionId = rows[3].Id, Revision = rows[3].Revision, ValueJson = JsonDocument.Parse("\"value\"") });
            db.SharedVariableRequests.Add(new() { SharedVariableId = sharedId, CallerKind = "user", CallerId = "test",
                RequestId = scope.Prefix, Operation = "set", SharedKey = scope.Prefix,
                RequestHash = new byte[32], ResultRevision = rows[2].Revision });
            await db.SaveChangesAsync();
        }
        await scope.PolicyAsync(RetentionCategories.SharedVariableHistory, 30);
        await scope.RunAsync();
        await using var verify = fixture.CreateDbContext();
        Assert.Equal(revisions.Skip(2).Order(), await verify.SharedVariableRevisions.Where(r => r.SharedVariableId == sharedId).OrderBy(r => r.Id).Select(r => r.Id).ToArrayAsync());
        Assert.NotNull((await verify.SharedVariables.FindAsync(sharedId))!.HistoryPrunedAt);
        Assert.NotNull((await verify.WorkflowInstances.FindAsync(instances[0]))!.HistoryPrunedAt);
        Assert.Null((await verify.WorkflowInstances.FindAsync(instances[1]))!.HistoryPrunedAt);
        Assert.True(await verify.SharedVariableRequests.AnyAsync(r => r.SharedVariableId == sharedId));
    }

    [Fact]
    public async Task JobsKeepForeverAlsoProtectsOrphanSnapshotsAndEnabledCleanupReportsCascadedAttempts()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var (definition, _) = await scope.WorkflowAsync();
        long snapshotId, jobId;
        await using (var db = fixture.CreateDbContext())
        {
            var snapshot = new WorkflowJobSnapshotEntity { Kind = "rest", EvaluationTime = scope.Now,
                CreatedAt = scope.Now, SizeBytes = 2 };
            db.WorkflowJobSnapshots.Add(snapshot); await db.SaveChangesAsync(); snapshotId = snapshot.Id;
            scope.SnapshotIds.Add(snapshotId);
            var job = new WorkflowJobEntity { WorkflowDefinitionId = definition.Id, WorkflowKey = scope.Prefix,
                ActivationId = Guid.NewGuid(), NodeId = 1, NodeName = "task", NodeType = "serviceTask",
                Kind = "asyncBefore", QueueClass = "control", Phase = "before", Status = "completed",
                DueAt = scope.Now.AddDays(-60), CreatedAt = scope.Now.AddDays(-60), UpdatedAt = scope.Now.AddDays(-60),
                CompletedAt = scope.Now.AddDays(-60), MaxAttempts = 1, AttemptCount = 1,
                Attempts = [new() { AttemptNumber = 1, LeaseGeneration = 1, Status = "completed", WorkerId = "old",
                    StartedAt = scope.Now.AddDays(-60), FinishedAt = scope.Now.AddDays(-60) }] };
            db.WorkflowJobs.Add(job); await db.SaveChangesAsync(); jobId = job.Id;
        }
        await scope.RunAsync();
        await using (var db = fixture.CreateDbContext())
        { Assert.True(await db.WorkflowJobSnapshots.AnyAsync(s => s.Id == snapshotId)); Assert.True(await db.WorkflowJobs.AnyAsync(j => j.Id == jobId)); }
        await scope.PolicyAsync(RetentionCategories.CompletedJobs, 30);
        var preview = await scope.Repository.PreviewAsync(new(RetentionCategories.CompletedJobs, 30), default);
        Assert.True(preview.Tables.Single(t => t.Table == "workflow_job_attempts").EligibleCount >= 1);
        Assert.True(preview.Tables.Single(t => t.Table == "workflow_job_snapshots").EligibleCount >= 1);
        var ticks = await scope.RunAsync();
        Assert.Contains(ticks, t => t.DeletedByTable.GetValueOrDefault("workflow_jobs") >= 1
            && t.DeletedByTable.GetValueOrDefault("workflow_job_attempts") >= 1);
        await using var verify = fixture.CreateDbContext();
        Assert.False(await verify.WorkflowJobs.AnyAsync(j => j.Id == jobId));
        Assert.False(await verify.WorkflowJobAttempts.AnyAsync(j => j.JobId == jobId));
        Assert.False(await verify.WorkflowJobSnapshots.AnyAsync(s => s.Id == snapshotId));
    }

    [Fact]
    public async Task ProtectedRowsCannotStarveLaterHistoryAcrossTurns()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var (definition, instances) = await scope.WorkflowAsync("completed");
        long last;
        await using (var db = fixture.CreateDbContext())
        {
            var rows = Enumerable.Range(0, 24).Select(_ => new InstanceHistoryEntity { InstanceId = instances[0],
                WorkflowDefinitionId = definition.Id, FromStepId = 1, ToStepId = 2 }).ToArray();
            db.InstanceHistory.AddRange(rows); await db.SaveChangesAsync(); last = rows[^1].Id;
            db.MessageDeliveryReceipts.AddRange(rows.Take(23).Select(row => new MessageDeliveryReceiptEntity
            { InstanceId = instances[0], IdempotencyKey = row.Id.ToString(), WaitHistoryId = row.Id,
                CorrelationHeaderName = "Idempotency-Key" }));
            await db.SaveChangesAsync();
        }
        await scope.PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        await scope.RunAsync(batchSize: 1, maxCategoryBatches: 20);
        var first = await scope.Repository.GetAsync(default);
        Assert.Equal("budgetReached", first.LastRun!.Status);
        Assert.Equal("This category used its turn. The next run continues at once.",
            first.LastRun.Categories.Single(c => c.Category == RetentionCategories.WorkflowHistory).Message);
        // A run that ends at its turn makes the next one due at once.
        Assert.Equal(scope.Now, first.NextScheduledAt);
        // The position waits before the instance, with the row the turn reached.
        var position = (await scope.PositionsAsync())["instance_history"];
        Assert.Equal(instances[0], position.GetProperty("partialInstanceId").GetInt64());
        Assert.True(position.GetProperty("partialRowId").GetInt64() < last);
        await scope.RunAsync(batchSize: 1, maxCategoryBatches: 20);
        Assert.Equal("succeeded", (await scope.Repository.GetAsync(default)).LastRun!.Status);
        await using var verify = fixture.CreateDbContext();
        Assert.False(await verify.InstanceHistory.AnyAsync(h => h.Id == last));
        Assert.Equal(23, await verify.InstanceHistory.CountAsync(h => h.InstanceId == instances[0]));
        Assert.Equal(scope.Now.AddHours(1), (await scope.Repository.GetAsync(default)).NextScheduledAt);
    }

    /// <summary>
    /// Runs in a database of its own. Every later migration's Down refuses while rows of its
    /// feature exist (call activities, automatic multi-instance bodies, signals, cron timers),
    /// and the tests sharing the fixture's database leave such rows, so a downgrade there
    /// passed or failed with the order in which the classes happened to run.
    /// </summary>
    [Fact]
    public async Task MigrationDowngradeCannotRemovePermanentPruningMarkers()
    {
        var databaseName = "retention_downgrade_" + Guid.NewGuid().ToString("N");
        var admin = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "postgres" }.ConnectionString;
        await ExecuteAdminAsync(admin, $"CREATE DATABASE \"{databaseName}\"");
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = databaseName }.ConnectionString;
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
        dataSourceBuilder.EnableDynamicJson();
        await using var dataSource = dataSourceBuilder.Build();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(dataSource, FlowbitDatabase.ConfigureProvider)
                .Options;
            await using var db = new AppDbContext(options);
            await db.Database.MigrateAsync();
            var now = DateTimeOffset.UtcNow;
            var definition = new WorkflowDefinitionEntity
            {
                Name = "Pruned", WorkflowKey = "retention-downgrade", Version = 1, IsPublished = true,
                Definition = new WorkflowModel { Id = "retention-downgrade", Name = "Pruned" }
            };
            db.WorkflowDefinitions.Add(definition);
            await db.SaveChangesAsync();
            var instance = new WorkflowInstanceEntity
            {
                WorkflowDefinitionId = definition.Id, WorkflowKey = definition.WorkflowKey, Status = "completed",
                CreatedAt = now, UpdatedAt = now, FinishedAt = now, HistoryPrunedAt = now
            };
            db.WorkflowInstances.Add(instance);
            await db.SaveChangesAsync();

            var exception = await Assert.ThrowsAsync<PostgresException>(() => db.GetService<IMigrator>()
                .MigrateAsync("20260905143652_AddUserTaskRolePolicies"));
            Assert.Contains("Cannot downgrade retention", exception.MessageText);
            Assert.True(await db.RetentionCoordinators.AnyAsync());
            // Read only the marker: newer migrations' columns may already be gone.
            Assert.NotNull(await db.WorkflowInstances.Where(i => i.Id == instance.Id)
                .Select(i => i.HistoryPrunedAt).SingleAsync());
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecuteAdminAsync(admin, $"DROP DATABASE \"{databaseName}\" WITH (FORCE)");
        }
    }

    private static async Task ExecuteAdminAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task TablesTakeTurnsAndEachRunTakesItsOwnCutoff()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        var (definition, instances) = await scope.WorkflowAsync("completed", "completed");
        await using (var db = fixture.CreateDbContext())
        {
            var recent = await db.WorkflowInstances.FindAsync(instances[1]);
            recent!.FinishedAt = scope.Now.AddDays(-29);
            db.InstanceHistory.AddRange(Enumerable.Range(0, 23).Select(_ => new InstanceHistoryEntity
            { InstanceId = instances[0], WorkflowDefinitionId = definition.Id, FromStepId = 1, ToStepId = 2 }));
            db.InstanceHistory.AddRange(Enumerable.Range(0, 25).Select(_ => new InstanceHistoryEntity
            { InstanceId = instances[1], WorkflowDefinitionId = definition.Id, FromStepId = 1, ToStepId = 2 }));
            db.SequenceFlowOccurrences.Add(new() { InstanceId = instances[0], WorkflowDefinitionId = definition.Id,
                SequenceFlowId = 1, SourceNodeId = 1, TargetNodeId = 2, Kind = "automatic", IsTraversal = true });
            await db.SaveChangesAsync();
        }
        await scope.PolicyAsync(RetentionCategories.WorkflowHistory, 30);
        await scope.RunAsync(batchSize: 1, maxCategoryBatches: 4);
        var first = (await scope.Repository.GetAsync(default)).LastRun!;
        Assert.Equal("budgetReached", first.Status);
        var firstCutoff = first.Categories.Single(c => c.Category == RetentionCategories.WorkflowHistory).Cutoff;
        await using (var verify = fixture.CreateDbContext())
        {
            // Flow occurrences had their turn while history still had a backlog.
            Assert.False(await verify.SequenceFlowOccurrences.AnyAsync(h => h.InstanceId == instances[0]));
            Assert.InRange(await verify.InstanceHistory.CountAsync(h => h.InstanceId == instances[0]), 1, 22);
            Assert.Equal(25, await verify.InstanceHistory.CountAsync(h => h.InstanceId == instances[1]));
        }

        // The next run takes a fresh cutoff, so the instance that became old enough meanwhile goes too.
        scope.AdvanceTime(TimeSpan.FromDays(2));
        await scope.RunAsync(batchSize: 1);
        var continued = (await scope.Repository.GetAsync(default)).LastRun!;
        Assert.Equal("succeeded", continued.Status);
        Assert.Equal(firstCutoff!.Value.AddDays(2),
            continued.Categories.Single(c => c.Category == RetentionCategories.WorkflowHistory).Cutoff);
        await using var final = fixture.CreateDbContext();
        Assert.False(await final.InstanceHistory.AnyAsync(h => h.InstanceId == instances[0]));
        Assert.False(await final.InstanceHistory.AnyAsync(h => h.InstanceId == instances[1]));
        // Both tables' positions passed the newer instance, and no position lies after the cutoff.
        var processed = (await scope.Repository.GetAsync(default)).Policies
            .Single(p => p.Category == RetentionCategories.WorkflowHistory).ProcessedThrough;
        Assert.NotNull(processed);
        Assert.InRange(processed.Value, scope.Now.AddDays(-29), scope.Now.AddDays(-28));
    }

    [Fact]
    public async Task BudgetContinuationDoesNotChaseNewOrphanSnapshotsPastItsCapturedTableFrontier()
    {
        await using var scope = await Scope.CreateAsync(fixture);
        async Task<long[]> AddSnapshotsAsync(int count)
        {
            await using var db = fixture.CreateDbContext();
            var snapshots = Enumerable.Range(0, count).Select(_ => new WorkflowJobSnapshotEntity
            { Kind = "rest", EvaluationTime = scope.Now, CreatedAt = scope.Now, SizeBytes = 2 }).ToArray();
            db.WorkflowJobSnapshots.AddRange(snapshots);
            await db.SaveChangesAsync();
            var ids = snapshots.Select(s => s.Id).ToArray();
            scope.SnapshotIds.AddRange(ids);
            return ids;
        }

        var originalIds = await AddSnapshotsAsync(23);
        await scope.PolicyAsync(RetentionCategories.CompletedJobs, 30);
        await scope.RunAsync(batchSize: 1, maxCategoryBatches: 20);
        Assert.Equal("budgetReached", (await scope.Repository.GetAsync(default)).LastRun!.Status);
        var newlyCreatedIds = await AddSnapshotsAsync(25);
        await scope.RunAsync();
        Assert.Equal("succeeded", (await scope.Repository.GetAsync(default)).LastRun!.Status);
        await using (var verify = fixture.CreateDbContext())
        {
            Assert.False(await verify.WorkflowJobSnapshots.AnyAsync(s => originalIds.Contains(s.Id)));
            Assert.Equal(25, await verify.WorkflowJobSnapshots.CountAsync(s => newlyCreatedIds.Contains(s.Id)));
        }
        await scope.RunAsync();
        await using var final = fixture.CreateDbContext();
        Assert.False(await final.WorkflowJobSnapshots.AnyAsync(s => newlyCreatedIds.Contains(s.Id)));
    }

    private sealed class Scope(PostgresApiFixture fixture) : IAsyncDisposable
    {
        private readonly RetentionDataSource _source = new(fixture.ConnectionString);
        public string Prefix { get; } = $"retention-{Guid.NewGuid():N}";
        public DateTimeOffset Now { get; } = new(DateTimeOffset.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);
        public List<long> SharedIds { get; } = [];
        public List<long> SnapshotIds { get; } = [];
        public RetentionRepository Repository { get; private set; } = null!;
        private FixedTime _clock = null!;
        private string WorkerId { get; } = Guid.NewGuid().ToString();
        public static async Task<Scope> CreateAsync(PostgresApiFixture fixture)
        {
            var scope = new Scope(fixture);
            scope._clock = new FixedTime(scope.Now);
            scope.Repository = new(scope._source, scope._clock);
            await scope.ResetAsync(); return scope;
        }

        public void AdvanceTime(TimeSpan elapsed) => _clock.Advance(elapsed);

        /// <summary>The saved scan positions, by table; empty before the first scan.</summary>
        public async Task<Dictionary<string, JsonElement>> PositionsAsync()
        {
            await using var db = fixture.CreateDbContext();
            var json = await db.RetentionCoordinators.Select(row => row.ScanPositionsJson).SingleAsync();
            return json is null ? [] : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        }

        public async Task<long[]> QueuedAsync(string table)
        {
            await using var db = fixture.CreateDbContext();
            return await db.RetentionRevisits.Where(row => row.TableName == table)
                .OrderBy(row => row.InstanceId).Select(row => row.InstanceId).ToArrayAsync();
        }

        public async Task PolicyAsync(string category, int? days)
        {
            var policy = (await Repository.GetAsync(default)).Policies.Single(p => p.Category == category);
            await Repository.UpdatePolicyAsync(category, new(days, policy.Revision), "retention-test", default);
        }

        public async Task<List<RetentionTickResult>> RunAsync(int batchSize = 250, int? maxCategoryBatches = null)
        {
            await Repository.RequestRunAsync("retention-test", default);
            var ticks = new List<RetentionTickResult>();
            for (var index = 0; index < 300; index++)
            {
                var tick = await TickAsync(batchSize, maxCategoryBatches);
                ticks.Add(tick);
                if (!tick.HasActiveRun) return ticks;
            }
            throw new InvalidOperationException("Retention run did not finish within its bounded test budget.");
        }

        public Task<RetentionTickResult> TickAsync(int batchSize = 250, int? maxCategoryBatches = null) =>
            Repository.ProcessBatchAsync(new() { WorkerId = WorkerId, BatchSize = batchSize,
                MaxRunnableJobs = int.MaxValue, MaxQueueLagSeconds = int.MaxValue,
                MaxCategoryBatches = maxCategoryBatches }, default);

        public async Task<(WorkflowDefinitionEntity Definition, long[] Instances)> WorkflowAsync(params string[] statuses)
        {
            await using var db = fixture.CreateDbContext();
            var definition = new WorkflowDefinitionEntity { Name = Prefix, WorkflowKey = Prefix, Version = 1,
                Definition = new WorkflowModel { Id = Prefix, Name = Prefix }, IsPublished = true };
            db.WorkflowDefinitions.Add(definition); await db.SaveChangesAsync();
            var instances = statuses.Select(status => new WorkflowInstanceEntity { WorkflowDefinitionId = definition.Id,
                WorkflowKey = Prefix, Status = status, CreatedAt = Now.AddDays(-90), UpdatedAt = Now.AddDays(-60),
                FinishedAt = status == "running" ? null : Now.AddDays(-60) }).ToArray();
            db.WorkflowInstances.AddRange(instances); await db.SaveChangesAsync();
            return (definition, instances.Select(i => i.Id).ToArray());
        }

        private async Task ResetAsync()
        {
            await using var db = fixture.CreateDbContext();
            await db.RetentionPolicies.ExecuteUpdateAsync(set => set.SetProperty(p => p.RetentionDays, (int?)null)
                .SetProperty(p => p.IsInitialized, true).SetProperty(p => p.Revision, p => p.Revision + 1));
            await db.RetentionCoordinators.ExecuteUpdateAsync(set => set.SetProperty(p => p.CurrentRunJson, (string?)null)
                .SetProperty(p => p.LastRunJson, (string?)null).SetProperty(p => p.LeaseOwner, (string?)null)
                .SetProperty(p => p.LeaseExpiresAt, (DateTimeOffset?)null).SetProperty(p => p.NextScheduledAt, Now.AddDays(1))
                .SetProperty(p => p.ScanPositionsJson, (string?)null));
            await db.RetentionRevisits.ExecuteDeleteAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await ResetAsync();
            await using var db = fixture.CreateDbContext();
            await db.SharedVariableRequests.Where(x => SharedIds.Contains(x.SharedVariableId)).ExecuteDeleteAsync();
            await db.SharedVariableCurrentValues.Where(x => SharedIds.Contains(x.SharedVariableId)).ExecuteDeleteAsync();
            await db.SharedVariableRevisions.Where(x => SharedIds.Contains(x.SharedVariableId)).ExecuteDeleteAsync();
            await db.SharedVariables.Where(x => SharedIds.Contains(x.Id)).ExecuteDeleteAsync();
            var ids = await db.WorkflowInstances.Where(x => x.WorkflowKey == Prefix).Select(x => x.Id).ToArrayAsync();
            await db.CallActivityResults.Where(x => ids.Contains(x.ChildInstanceId)).ExecuteDeleteAsync();
            await db.CallActivityExecutions.Where(x => ids.Contains(x.ParentInstanceId)).ExecuteDeleteAsync();
            await db.WorkflowJobs.Where(x => x.WorkflowKey == Prefix).ExecuteDeleteAsync();
            await db.WorkflowJobSnapshots.Where(x => SnapshotIds.Contains(x.Id)).ExecuteDeleteAsync();
            await db.MessageDeliveryReceipts.Where(x => ids.Contains(x.InstanceId)).ExecuteDeleteAsync();
            await db.InstanceVariables.Where(x => ids.Contains(x.InstanceId)).ExecuteDeleteAsync();
            await db.ExecutionTokens.Where(x => ids.Contains(x.InstanceId))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.CurrentNodeExecutionId, (long?)null));
            await db.NodeExecutions.Where(x => ids.Contains(x.InstanceId)).ExecuteDeleteAsync();
            await db.WorkflowInstances.Where(x => x.WorkflowKey == Prefix).ExecuteDeleteAsync();
            await db.WorkflowDefinitions.Where(x => x.WorkflowKey == Prefix).ExecuteDeleteAsync();
            await _source.DisposeAsync();
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }
}
