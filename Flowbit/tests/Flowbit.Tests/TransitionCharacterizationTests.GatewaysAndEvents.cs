using System.Net;
using Xunit;

namespace Flowbit.Tests;

public sealed partial class TransitionCharacterizationTests
{
    private static readonly CharacterizationActor Anyone = new("char-user");

    // ---------------------------------------------------------------- gateways

    [Fact]
    public async Task Gateways_exclusive_priority_and_default()
    {
        await using var run = await StartAsync(30);
        var workflow = await run.ImportAsync("gateways/01-exclusive-priority-and-default.json");
        var operations = new CharacterizationActor("char-operations", "Operations");

        var urgent = await run.StartAsync(Anyone, workflow, new { urgent = true, amount = 20000 });
        var highValue = await run.StartAsync(Anyone, workflow, new { urgent = false, amount = 15000 });
        var standard = await run.StartAsync(Anyone, workflow, new { urgent = false, amount = 100 });
        await run.ActAsync(operations, workflow, urgent, "TASK_EXPEDITED_REVIEW", "FLOW_COMPLETE_EXPEDITED_REVIEW");
        await run.ActAsync(Manager, workflow, highValue, "TASK_MANAGER_APPROVAL", "FLOW_COMPLETE_MANAGER_APPROVAL");
        await run.ActAsync(operations, workflow, standard, "TASK_STANDARD_PROCESSING", "FLOW_COMPLETE_STANDARD_PROCESSING");

        await run.ExpectVisitAsync(urgent, workflow.Node("TASK_EXPEDITED_REVIEW"));
        await run.ExpectVisitAsync(highValue, workflow.Node("TASK_MANAGER_APPROVAL"));
        await run.ExpectVisitAsync(standard, workflow.Node("TASK_STANDARD_PROCESSING"));
        Assert.Equal(3, await run.CountAsync("SELECT 1 FROM flowbit.workflow_instances WHERE \"Status\" = 'completed'"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Gateways_parallel_fork_and_join()
    {
        await using var run = await StartAsync(31);
        var workflow = await run.ImportAsync("gateways/02-parallel-fork-and-join.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(new CharacterizationActor("char-legal", "Legal"), workflow, instanceId, "TASK_LEGAL_REVIEW", "FLOW_LEGAL_REVIEW_FINISHED");
        await run.ActAsync(Finance, workflow, instanceId, "TASK_FINANCE_REVIEW", "FLOW_FINANCE_REVIEW_FINISHED");
        await run.ActAsync(new CharacterizationActor("char-security", "Security"), workflow, instanceId, "TASK_SECURITY_REVIEW", "FLOW_SECURITY_REVIEW_FINISHED");
        await run.ActAsync(new CharacterizationActor("char-coordinator", "Coordinator"), workflow, instanceId, "TASK_CONSOLIDATE_REVIEWS", "FLOW_FINISH_REVIEW_PROCESS");

        await run.ExpectHistoryAsync(instanceId, "parallelFork");
        await run.ExpectHistoryAsync(instanceId, "parallelJoin");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Gateways_inclusive_split_and_merge()
    {
        await using var run = await StartAsync(32);
        var workflow = await run.ImportAsync("gateways/03-inclusive-conditional-split-and-merge.json");
        var risk = new CharacterizationActor("char-risk", "RiskManager");

        var both = await run.StartAsync(Anyone, workflow, new { needsLegal = true, needsSecurity = true });
        await run.ActAsync(new CharacterizationActor("char-legal", "Legal"), workflow, both, "TASK_LEGAL_ASSESSMENT", "FLOW_LEGAL_ASSESSMENT_COMPLETED");
        await run.ActAsync(new CharacterizationActor("char-security", "Security"), workflow, both, "TASK_SECURITY_ASSESSMENT", "FLOW_SECURITY_ASSESSMENT_COMPLETED");
        await run.ActAsync(risk, workflow, both, "TASK_RECORD_ASSESSMENT", "FLOW_FINISH_RISK_ASSESSMENT");
        var neither = await run.StartAsync(Anyone, workflow, new { needsLegal = false, needsSecurity = false });
        await run.ActAsync(new CharacterizationActor("char-operations", "Operations"), workflow, neither, "TASK_LIGHTWEIGHT_REVIEW", "FLOW_LIGHTWEIGHT_REVIEW_COMPLETED");
        await run.ActAsync(risk, workflow, neither, "TASK_RECORD_ASSESSMENT", "FLOW_FINISH_RISK_ASSESSMENT");

        await run.ExpectHistoryAsync(both, "inclusiveSplit");
        await run.ExpectHistoryAsync(both, "inclusiveMerge");
        await run.ExpectVisitAsync(neither, workflow.Node("TASK_LIGHTWEIGHT_REVIEW"));
        Assert.Equal(2, await run.CountAsync("SELECT 1 FROM flowbit.workflow_instances WHERE \"Status\" = 'completed'"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Gateways_complex_merge_with_cancelling_join()
    {
        await using var run = await StartAsync(33);
        var workflow = await run.ImportAsync("gateways/04-complex-two-of-three-merge.json");
        var reviewer = new CharacterizationActor("char-reviewer", "Reviewer");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(reviewer, workflow, instanceId, "TASK_REVIEWER_A", "FLOW_REVIEWER_A_COMPLETED");
        await run.ActAsync(reviewer, workflow, instanceId, "TASK_REVIEWER_B", "FLOW_REVIEWER_B_COMPLETED");
        await run.ActAsync(new CharacterizationActor("char-coordinator", "Coordinator"), workflow, instanceId,
            "TASK_FINALIZE_QUORUM_DECISION", "FLOW_FINALIZE_AND_TERMINATE");

        await run.ExpectHistoryAsync(instanceId, "complexActivation");
        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.user_tasks WHERE \"InstanceId\" = @id AND \"NodeId\" = @node AND \"Status\" = 'cancelled'",
            ("id", instanceId), ("node", workflow.Node("TASK_REVIEWER_C"))));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Gateways_complex_start_and_reset_cycle()
    {
        await using var run = await StartAsync(34);
        var workflow = await run.ImportAsync("gateways/05-complex-start-reset-cycle.json");
        var operator_ = new CharacterizationActor("char-operator", "Operator");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(operator_, workflow, instanceId, "TASK_START_PHASE_WORK", "FLOW_LOOP_TO_RESET_PHASE");
        await run.ActAsync(operator_, workflow, instanceId, "TASK_RESET_PHASE_WORK", "FLOW_FINISH_FROM_RESET_PHASE");

        await run.ExpectHistoryAsync(instanceId, "complexReset");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Gateways_scoped_interrupt()
    {
        await using var run = await StartAsync(35);
        var workflow = await run.ImportAsync("gateways/06-scoped-interrupt-parallel-branch.json");
        var supervisor = new CharacterizationActor("char-supervisor", "Supervisor");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(supervisor, workflow, instanceId, "TASK_RAISE_EMERGENCY", "FLOW_TRIGGER_SCOPED_INTERRUPT");
        await run.ActAsync(supervisor, workflow, instanceId, "TASK_EMERGENCY_RESPONSE", "FLOW_RESOLVE_EMERGENCY");

        await run.ExpectHistoryAsync(instanceId, "scopedInterrupt");
        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.user_tasks WHERE \"InstanceId\" = @id AND \"NodeId\" = @node AND \"Status\" = 'cancelled'",
            ("id", instanceId), ("node", workflow.Node("TASK_NORMAL_INVESTIGATION"))));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    // ---------------------------------------------------------------- events

    [Fact]
    public async Task Events_message_catch_with_delivery_receipt()
    {
        await using var run = await StartAsync(40);
        var workflow = await run.ImportAsync("messages/02-message-catch-delivery-idempotency.json");
        var purchasing = new CharacterizationActor("char-purchasing", "Purchasing");
        var headers = new Dictionary<string, string>
        {
            ["X-Client-Id"] = "example-message-client",
            ["X-Client-Secret"] = CharacterizationServices.MessageClientSecret,
            ["X-Purchase-Order"] = "PO-CHAR-1",
            ["X-Flowbit-Delivery-Key"] = "delivery-1"
        };
        var receipt = new { receipt = new { accepted = true, code = "RCPT-1", amount = 120.5, receivedAt = "2027-01-02T03:04:05Z", warnings = new[] { "late" } } };

        var instanceId = await run.StartAsync(purchasing, workflow, new { purchaseOrderId = "PO-CHAR-1" });
        await run.ActAsync(purchasing, workflow, instanceId, "TASK_SEND_PURCHASE_ORDER", "FLOW_ORDER_SENT");
        await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Post, $"/api/instances/{instanceId}/message", receipt, headers: headers);
        await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Post, $"/api/instances/{instanceId}/message", receipt,
            HttpStatusCode.Conflict, headers);
        await run.ActAsync(purchasing, workflow, instanceId, "TASK_VERIFY_PROVIDER_RECEIPT", "FLOW_CONFIRM_RECEIPT");

        await run.ExpectHistoryAsync(instanceId, "message");
        Assert.Equal(1, await run.CountAsync("SELECT 1 FROM flowbit.message_delivery_receipts"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_timer_catch()
    {
        await using var run = await StartAsync(41);
        var workflow = await run.ImportAsync("timers/02-intermediate-timer-delay.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.FireTimerAsync(instanceId, workflow.Node("TIMER_WAIT_THIRTY_SECONDS"));
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_ACKNOWLEDGE_TIMER_DELAY", "FLOW_FINISH_TIMER_DELAY");

        await run.ExpectHistoryAsync(instanceId, "timer");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_conditional_catch_atomic()
    {
        await using var run = await StartAsync(42);
        var workflow = await run.ImportAsync("basics/05-conditional-event.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(Anyone, instanceId, 2, 105, new { amount = 900 });
        await run.ActAsync(Anyone, instanceId, 3, 106);

        await run.ExpectHistoryAsync(instanceId, "conditionalTriggered");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_conditional_catch_durable()
    {
        await using var run = await StartAsync(43);
        var workflow = await run.ImportAsync("basics/06-conditional-event-durable-async.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(Anyone, instanceId, 2, 105, new { amount = 900 });
        await run.DrainAsync();
        await run.ActAsync(Anyone, instanceId, 3, 106);

        await run.ExpectHistoryAsync(instanceId, "conditionalLatched");
        await run.ExpectHistoryAsync(instanceId, "conditionalTriggered");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_interrupting_conditional_boundary()
    {
        await using var run = await StartAsync(44);
        var workflow = await run.ImportAsync("basics/08-interrupting-conditional-boundary.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await UpdateVariableAsync(run, instanceId, "riskScore", 90);
        await run.ActAsync(Anyone, instanceId, workflow.Node("TASK_ESCALATED_RISK_REVIEW"), 501);

        await run.ExpectVisitAsync(instanceId, workflow.Node("BOUNDARY_HIGH_RISK"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_non_interrupting_conditional_boundary()
    {
        await using var run = await StartAsync(45);
        var workflow = await run.ImportAsync("basics/09-recurring-non-interrupting-conditional-boundary.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await UpdateVariableAsync(run, instanceId, "alertRaised", true);
        await run.DrainAsync();
        await UpdateVariableAsync(run, instanceId, "alertRaised", false);
        await UpdateVariableAsync(run, instanceId, "alertRaised", true);
        await run.DrainAsync();
        await run.ActAsync(Anyone, instanceId, workflow.Node("TASK_MONITOR_CASE"), 201);

        Assert.Equal(2, await run.CountAsync(
            "SELECT 1 FROM flowbit.node_executions WHERE \"InstanceId\" = @id AND \"NodeId\" = @node",
            ("id", instanceId), ("node", workflow.Node("SCRIPT_RECORD_CONDITIONAL_ALERT"))));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_timer_boundaries_of_both_kinds()
    {
        await using var run = await StartAsync(46);
        var workflow = await run.ImportAsync("timers/05-user-task-reminder-and-deadline.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.FireTimerAsync(instanceId, workflow.Node("TIMER_REMINDER_EVERY_FIFTEEN_SECONDS"));
        await run.FireTimerAsync(instanceId, workflow.Node("TIMER_ONE_MINUTE_APPROVAL_DEADLINE"));
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_ESCALATED_APPROVAL", "FLOW_COMPLETE_ESCALATED_APPROVAL");

        await run.ExpectVisitAsync(instanceId, workflow.Node("SCRIPT_RECORD_REMINDER"));
        await run.ExpectVisitAsync(instanceId, workflow.Node("TIMER_ONE_MINUTE_APPROVAL_DEADLINE"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_signal_boundaries_of_both_kinds()
    {
        await using var run = await StartAsync(47);
        var workflow = await run.ImportAsync("signals/02-signal-boundaries-recall.json");

        var instanceId = await run.StartAsync(Anyone, workflow, new { orderNumber = "ORD-CHAR-1" });
        await run.ThrowSignalAsync(new { name = "warehouse.price-update", workflowKey = workflow.Key, businessKey = "ORD-CHAR-1", payload = new { unitPrice = 12.5 } });
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_UPDATE_INVOICE", "FLOW_INVOICE_UPDATED");
        await run.ThrowSignalAsync(new { name = "warehouse.product-recall", instanceId, payload = new { reason = "Contaminated" } });
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_STOP_SHIPMENT", "FLOW_STOPPED");

        await run.ExpectVisitAsync(instanceId, workflow.Node("SIGNAL_PRICE_UPDATE"));
        await run.ExpectVisitAsync(instanceId, workflow.Node("SIGNAL_PRODUCT_RECALL"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_link_throw_and_catch()
    {
        await using var run = await StartAsync(48);
        var workflow = await run.ImportAsync("basics/11-link-events.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_REVIEW", "FLOW_APPROVE");
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_FILE", "FLOW_FILED");

        await run.ExpectHistoryAsync(instanceId, "linkThrow");
        await run.ExpectHistoryAsync(instanceId, "linkCatch");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_signal_throw_event()
    {
        await using var run = await StartAsync(49);
        var workflow = await run.ImportAsync("signals/03-signal-throw-order-cancellation.json");

        var instanceId = await run.StartAsync(Anyone, workflow, new { orderNumber = "ORD-CHAR-1" });
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_REVIEW_ORDER", "FLOW_CANCEL_ORDER", new { cancelReason = "The customer withdrew" });
        await run.DrainAsync();
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_STOP_SHIPMENT", "FLOW_STOPPED");
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_CONFIRM_CANCELLATION", "FLOW_CONFIRMED");

        await run.ExpectHistoryAsync(instanceId, "signalThrown");
        await run.ExpectVisitAsync(instanceId, workflow.Node("SIGNAL_ORDER_CANCELLED"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Events_signal_end_event()
    {
        await using var run = await StartAsync(50);
        var orders = await run.ImportAsync("signals/02-signal-boundaries-recall.json");
        var decisions = await run.ImportAsync("signals/04-signal-end-recall-decision.json");

        var order = await run.StartAsync(Anyone, orders, new { orderNumber = "ORD-CHAR-2" });
        var decision = await run.StartAsync(Anyone, decisions, new { orderNumber = "ORD-CHAR-2" });
        await run.ActAsync(Anyone, decisions, decision, "TASK_DECIDE_RECALL", "FLOW_RECALL", new { recallReason = "Contaminated batch" });
        await run.DrainAsync();
        await run.ActAsync(Anyone, orders, order, "TASK_STOP_SHIPMENT", "FLOW_STOPPED");

        await run.ExpectHistoryAsync(decision, "signalThrown");
        await run.ExpectVisitAsync(order, orders.Node("SIGNAL_PRODUCT_RECALL"));
        await run.ExpectStatusAsync(decision, "completed");
        await run.ExpectStatusAsync(order, "completed");
        await run.VerifyAsync();
    }

    private static Task UpdateVariableAsync(CharacterizationRun run, long instanceId, string name, object value) =>
        run.SendAsync(CharacterizationActor.Admin, HttpMethod.Patch, $"/api/instances/{instanceId}/variables", new
        {
            variables = new[] { new { name, value } },
            reason = "characterization",
            idempotencyKey = (string?)null
        });
}
