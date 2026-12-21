extern alias FlowbitWorker;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using TimerStartReconciliationService = FlowbitWorker::Flowbit.Worker.TimerStartReconciliationService;
using WorkerOptions = FlowbitWorker::Flowbit.Worker.WorkerOptions;
using WorkerTelemetry = FlowbitWorker::Flowbit.Worker.WorkerTelemetry;

namespace Flowbit.Tests;

public sealed partial class TransitionCharacterizationTests
{
    // ---------------------------------------------------------------- starts

    [Fact]
    public async Task Start_by_request_with_business_key_and_idempotency_key()
    {
        await using var run = await StartAsync(10);
        var workflow = await run.ImportAsync("start-events/01-business-key-scopes-and-idempotency.json");
        var starter = new CharacterizationActor("char-starter", "ActiveCaseStarter");
        var worker = new CharacterizationActor("char-case-worker", "CaseWorker");
        var start = new { workflowId = workflow.Id, startEventId = workflow.Node("START_ACTIVE_BUSINESS_KEY"), variables = new { caseId = "ACTIVE-1", caseSummary = "First case" } };

        var instanceId = await run.StartAsync(starter, workflow, start.variables, "START_ACTIVE_BUSINESS_KEY",
            new Dictionary<string, string> { ["Idempotency-Key"] = "request-1" });
        await run.SendAsync(starter, HttpMethod.Post, "/api/instances", start, HttpStatusCode.Conflict,
            new Dictionary<string, string> { ["Idempotency-Key"] = "request-1" });
        await run.SendAsync(starter, HttpMethod.Post, "/api/instances", start, HttpStatusCode.Conflict,
            new Dictionary<string, string> { ["Idempotency-Key"] = "request-2" });
        await run.ActAsync(worker, workflow, instanceId, "TASK_HANDLE_SELECTED_CASE", "FLOW_COMPLETE_SELECTED_CASE");
        // The active scope released the business key when the first case completed.
        var second = await run.StartAsync(starter, workflow, start.variables, "START_ACTIVE_BUSINESS_KEY",
            new Dictionary<string, string> { ["Idempotency-Key"] = "request-3" });

        await run.ExpectStatusAsync(instanceId, "completed");
        await run.ExpectStatusAsync(second, "running");
        Assert.Equal(2, await run.CountAsync("SELECT 1 FROM flowbit.workflow_idempotency_claims"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Start_by_message_with_business_key_and_idempotency_key()
    {
        await using var run = await StartAsync(11);
        var workflow = await run.ImportAsync("messages/01-message-start-typed-mapping.json");
        var headers = new Dictionary<string, string>
        {
            ["X-Client-Id"] = "example-message-client",
            ["X-Client-Secret"] = CharacterizationServices.MessageClientSecret,
            ["X-Flowbit-Correlation"] = "orders:inbound",
            ["Idempotency-Key"] = "message-1"
        };
        var payload = new
        {
            order = new { id = "ORD-CHAR-1", total = 99.5, expedited = true, requestedDate = "2027-03-01", tags = new[] { "priority" } },
            customer = new { email = "buyer@characterization.test" },
            metadata = new { source = "characterization" }
        };

        var started = await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Post,
            $"/api/workflows/{workflow.Key}/message-start", payload, null, headers);
        await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Post,
            $"/api/workflows/{workflow.Key}/message-start", payload, HttpStatusCode.Conflict, headers);
        var instanceId = started!["instanceId"]!.GetValue<long>();
        await run.ActAsync(new CharacterizationActor("char-order-reviewer", "OrderReviewer"), workflow, instanceId,
            "TASK_REVIEW_IMPORTED_ORDER", "FLOW_ACCEPT_IMPORTED_ORDER", new { reviewNote = "Imported correctly" });

        await run.ExpectHistoryAsync(instanceId, "messageStart");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Start_by_signal()
    {
        await using var run = await StartAsync(12);
        var workflow = await run.ImportAsync("signals/05-signal-start-recall-notice.json");
        var payload = new { recallNumber = "RC-CHAR-1", product = new { name = "Kettle" }, reason = "Overheats" };

        await run.ThrowSignalAsync(new { name = "warehouse.recall-announced", workflowKey = workflow.Key, payload });
        var instanceId = await run.ScalarAsync<long>("SELECT \"Id\" FROM flowbit.workflow_instances");
        await run.ActAsync(new CharacterizationActor("char-notice-writer"), workflow, instanceId, "TASK_WRITE_NOTICE", "FLOW_SEND_NOTICE");
        // A second throw with the same recall number is skipped: the business key is used for good.
        await run.ThrowSignalAsync(new { name = "warehouse.recall-announced", workflowKey = workflow.Key, payload });

        await run.ExpectHistoryAsync(instanceId, "signalReceived");
        await run.ExpectStatusAsync(instanceId, "completed");
        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.signal_deliveries WHERE \"Status\" = 'skipped' AND \"ResultCode\" = 'business_key_conflict'"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Start_by_timer()
    {
        await using var run = await StartAsync(13);
        var workflow = await run.ImportAsync("timers/03-recurring-timer-start.json");

        await ReconcileTimerStartsAsync(run);
        await run.FireTimerStartAsync(workflow.Id);
        var instanceId = await run.ScalarAsync<long>("SELECT \"Id\" FROM flowbit.workflow_instances");
        await run.ActAsync(new CharacterizationActor("char-clerk"), workflow, instanceId,
            "TASK_ACKNOWLEDGE_RECURRING_RUN", "FLOW_ACKNOWLEDGE_RECURRING_RUN");

        await run.ExpectVisitAsync(instanceId, workflow.Node("START_RECURRING_TIMER_FIVE_RUNS"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    /// <summary>One pass of the Worker's timer-start reconciliation, against the scenario's host.</summary>
    private static async Task ReconcileTimerStartsAsync(CharacterizationRun run)
    {
        using var telemetry = new WorkerTelemetry();
        var service = new TimerStartReconciliationService(
            run.HostServices.GetRequiredService<IServiceScopeFactory>(),
            new WorkerOptions { TimerStartReconcileBatchSize = 100 },
            TimeProvider.System,
            telemetry,
            NullLogger<TimerStartReconciliationService>.Instance);
        var reconcile = typeof(TimerStartReconciliationService).GetMethod(
                "ReconcileAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ReconcileAsync was not found.");
        await Assert.IsAssignableFrom<Task>(reconcile.Invoke(service, [CancellationToken.None]));
    }

    // ---------------------------------------------------------------- user tasks

    [Fact]
    public async Task Tasks_claim_unclaim_and_claim_bypass()
    {
        await using var run = await StartAsync(20);
        var workflow = await run.ImportAsync("user-tasks/01-roles-claim-and-bypass.json");
        var requester = new CharacterizationActor("char-requester", "Requester");
        var reviewer = new CharacterizationActor("char-reviewer", "Reviewer");
        var supervisor = new CharacterizationActor("char-supervisor", "Supervisor");

        var claimed = await run.StartAsync(requester, workflow, new { requestReference = "REF-1" });
        await run.ClaimAsync(reviewer, workflow, claimed, "TASK_CLAIMED_REVIEW");
        await run.UnclaimAsync(reviewer, workflow, claimed, "TASK_CLAIMED_REVIEW");
        await run.ClaimAsync(reviewer, workflow, claimed, "TASK_CLAIMED_REVIEW");
        await run.ActAsync(reviewer, workflow, claimed, "TASK_CLAIMED_REVIEW", "FLOW_APPROVE_AFTER_CLAIM", new { reviewNote = "Reviewed" });
        var bypassed = await run.StartAsync(requester, workflow, new { requestReference = "REF-2" });
        await run.ActAsync(supervisor, workflow, bypassed, "TASK_CLAIMED_REVIEW", "FLOW_SUPERVISOR_BYPASS_CLAIM", new { escalationNote = "Escalate now" });

        await run.ExpectVisitAsync(claimed, workflow.Node("END_CLAIMED_REVIEW_APPROVED"));
        await run.ExpectVisitAsync(bypassed, workflow.Node("END_SUPERVISOR_ESCALATION"));
        Assert.Equal(3, await run.CountAsync("SELECT 1 FROM flowbit.instance_history WHERE \"Note\" = 'taskClaim'"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Tasks_assign_and_unassign()
    {
        await using var run = await StartAsync(21);
        var workflow = await run.ImportAsync("basics/03-user-task-assignment.json");
        var manager = new CharacterizationActor("char-assignment-manager", "Manager");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-starter"), workflow);
        await run.AssignAsync(manager, instanceId, 2, "char-worker-a");
        await run.UnassignAsync(manager, instanceId, 2);
        await run.AssignAsync(manager, instanceId, 2, "char-worker-b");
        await run.ActAsync(new CharacterizationActor("char-worker-b"), instanceId, 2, 102);

        await run.ExpectStatusAsync(instanceId, "completed");
        Assert.Equal(3, await run.CountAsync("SELECT 1 FROM flowbit.instance_history WHERE \"Note\" = 'taskAssignment'"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Tasks_claim_inheritance()
    {
        await using var run = await StartAsync(22);
        var workflow = await run.ImportAsync("user-tasks/02-claim-inheritance.json");
        var agent = new CharacterizationActor("char-agent-a", "CaseAgent");
        var specialist = new CharacterizationActor("char-specialist-b", "Specialist");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-coordinator", "Coordinator"), workflow);
        await run.ClaimAsync(agent, workflow, instanceId, "TASK_FRESH_AGENT_CLAIM");
        await run.ActAsync(agent, workflow, instanceId, "TASK_FRESH_AGENT_CLAIM", "FLOW_CONTINUE_AS_FIRST_AGENT");
        await run.ActAsync(agent, workflow, instanceId, "TASK_PREVIOUS_ACTOR_FOLLOW_UP", "FLOW_SEND_TO_SPECIALIST");
        await run.ClaimAsync(specialist, workflow, instanceId, "TASK_INDEPENDENT_SPECIALIST_CLAIM");
        await run.ActAsync(specialist, workflow, instanceId, "TASK_INDEPENDENT_SPECIALIST_CLAIM", "FLOW_RETURN_USING_SOURCE_CLAIM");
        await run.ActAsync(agent, workflow, instanceId, "TASK_CLAIM_FROM_ORIGINAL_AGENT", "FLOW_COMPLETE_CLAIM_CASE");

        await run.ExpectStatusAsync(instanceId, "completed");
        Assert.Equal(2, await run.CountAsync(
            "SELECT 1 FROM flowbit.instance_history WHERE \"Note\" = 'taskClaim' AND \"Payload\" ->> 'authority' = 'claimInheritance'"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Tasks_assignment_inheritance()
    {
        await using var run = await StartAsync(23);
        var workflow = await run.ImportAsync("user-tasks/04-required-assignment-and-distribution.json");
        var worker = new CharacterizationActor("char-worker", "Worker");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-requester", "Requester"), workflow, new { workReference = "WR-1" });
        await run.AssignAsync(new CharacterizationActor("char-assigner", "AssignmentManager"), workflow, instanceId,
            "TASK_EXTERNALLY_DISTRIBUTED_WORK", worker.Name);
        await run.ActAsync(worker, workflow, instanceId, "TASK_EXTERNALLY_DISTRIBUTED_WORK", "FLOW_CONTINUE_WITH_DISTRIBUTED_OWNER");
        await run.ActAsync(worker, workflow, instanceId, "TASK_ASSIGNMENT_FROM_PREVIOUS", "FLOW_SEND_FOR_MANAGER_CHECK");
        await run.ActAsync(new CharacterizationActor("char-operations", "OperationsManager"), workflow, instanceId,
            "TASK_INDEPENDENT_MANAGER_CHECK", "FLOW_RETURN_TO_ORIGINAL_OWNER");
        await run.ActAsync(worker, workflow, instanceId, "TASK_ASSIGNMENT_FROM_DISTRIBUTED_WORK", "FLOW_COMPLETE_DISTRIBUTED_WORK");

        await run.ExpectStatusAsync(instanceId, "completed");
        Assert.Equal(2, await run.CountAsync(
            "SELECT 1 FROM flowbit.instance_history WHERE \"Note\" = 'taskAssignment' AND \"Payload\" ->> 'authority' = 'assignmentInheritance'"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Tasks_inbox_visibility_condition()
    {
        await using var run = await StartAsync(24);
        var workflow = await run.ImportAsync("basics/04-inbox-task-condition.json");
        var actor = new CharacterizationActor("char-department-user");
        var matching = new Dictionary<string, string> { ["depId"] = "7" };
        var other = new Dictionary<string, string> { ["depId"] = "8" };

        var instanceId = await run.StartAsync(actor, workflow, new { depId = 7 });
        var visible = await run.SendAsync(actor, HttpMethod.Post, "/api/instances/inbox/search",
            new { instanceId, page = 1, pageSize = 50 }, claims: matching);
        var hidden = await run.SendAsync(actor, HttpMethod.Post, "/api/instances/inbox/search",
            new { instanceId, page = 1, pageSize = 50 }, claims: other);
        await run.ActAsync(actor, instanceId, 2, 102, expect: HttpStatusCode.NotFound, claims: other);
        await run.ActAsync(actor, instanceId, 2, 102, claims: matching);

        Assert.Single(visible!["items"]!.AsArray());
        Assert.Empty(hidden!["items"]!.AsArray());
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Tasks_action_refused_by_flow_condition()
    {
        await using var run = await StartAsync(25);
        var workflow = await run.ImportAsync("basics/01-lanes-external-ids-and-variable-scopes.json");
        var manager = new CharacterizationActor("char-finance-manager", "FinanceManager");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-requester", "Requester"), workflow,
            new { requestId = "REQ-1", amount = 9000 });
        await run.ActAsync(manager, workflow, instanceId, "TASK_REVIEW_STORED_REQUEST", "FLOW_APPROVE_ELIGIBLE_REQUEST",
            new { approvalNote = "Approve it" }, HttpStatusCode.BadRequest);
        await run.ActAsync(manager, workflow, instanceId, "TASK_REVIEW_STORED_REQUEST", "FLOW_ESCALATE_STORED_REQUEST",
            new { escalationReason = "Above the limit" });

        await run.ExpectVisitAsync(instanceId, workflow.Node("END_REQUEST_ESCALATED"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Tasks_delegated_action()
    {
        await using var run = await StartAsync(26);
        var workflow = await run.ImportAsync("user-tasks/01-roles-claim-and-bypass.json");
        var owner = new CharacterizationActor("char-owner", "Reviewer");
        var delegate_ = new CharacterizationActor("char-delegate", "Reviewer");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-requester", "Requester"), workflow, new { requestReference = "REF-1" });
        await run.ClaimAsync(owner, workflow, instanceId, "TASK_CLAIMED_REVIEW");
        await run.SendAsync(owner, HttpMethod.Post, "/api/user-delegations", new
        {
            @delegate = delegate_.Name,
            workflowKeys = new[] { workflow.Key },
            validFrom = DateTimeOffset.UtcNow.AddMinutes(-5),
            validUntil = DateTimeOffset.UtcNow.AddDays(1),
            reason = "Away"
        }, HttpStatusCode.Created);
        await run.ActAsync(delegate_, workflow, instanceId, "TASK_CLAIMED_REVIEW", "FLOW_APPROVE_AFTER_CLAIM", new { reviewNote = "Done for the owner" });

        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.instance_history WHERE \"PerformedBy\" = 'char-delegate' AND \"ActingFor\" = 'char-owner'"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }
}
