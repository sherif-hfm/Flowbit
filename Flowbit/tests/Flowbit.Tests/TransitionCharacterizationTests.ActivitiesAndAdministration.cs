using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Flowbit.Tests;

public sealed partial class TransitionCharacterizationTests
{
    private static readonly CharacterizationActor ExampleRequester = new("char-example-requester", "ExampleRequester");
    private static readonly CharacterizationActor ExampleReviewer = new("char-example-reviewer", "ExampleReviewer");
    private static readonly CharacterizationActor ExampleOperator = new("char-example-operator", "ExampleOperator");

    // ---------------------------------------------------------------- scripts and service tasks

    [Fact]
    public async Task Activities_ncalc_script_inline()
    {
        await using var run = await StartAsync(60);
        var workflow = await run.ImportAsync("scripts/01-ncalc-helper-functions.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(ExampleReviewer, workflow, instanceId, "TASK_INSPECT_NCALC_RESULTS", "FLOW_REVIEW_TO_END");

        await run.ExpectHistoryAsync(instanceId, "script");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_javascript_script_inline()
    {
        await using var run = await StartAsync(61);
        var workflow = await run.ImportAsync("scripts/02-javascript-execution-api.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(ExampleReviewer, workflow, instanceId, "TASK_INSPECT_JAVASCRIPT_VALUES", "FLOW_JAVASCRIPT_REVIEW_TO_END");

        await run.ExpectHistoryAsync(instanceId, "script");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_script_failing_into_an_error_boundary()
    {
        await using var run = await StartAsync(62);
        var workflow = await run.ImportAsync("scripts/04-javascript-error-boundary.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.ActAsync(ExampleOperator, workflow, instanceId, "TASK_INSPECT_SCRIPT_ERROR", "FLOW_OPERATOR_TO_HANDLED_END");

        await run.ExpectHistoryAsync(instanceId, "error");
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_script_failing_without_a_boundary()
    {
        await using var run = await StartAsync(63);
        // The JavaScript error-boundary example without its boundary and the boundary's path.
        var workflow = await run.ImportAsync("scripts/04-javascript-error-boundary.json", definition =>
        {
            Remove(definition["flowNodes"]!.AsArray(), node => node["id"]!.GetValue<int>() is 4 or 5 or 6);
            Remove(definition["sequenceFlows"]!.AsArray(), flow => flow["id"]!.GetValue<int>() is 401 or 501);
        });

        await run.SendAsync(Anyone, HttpMethod.Post, "/api/instances", new { workflowId = workflow.Id },
            HttpStatusCode.BadRequest);

        // The start rolled back whole: no instance, no row of one.
        Assert.Equal(0, await run.CountAsync("SELECT 1 FROM flowbit.workflow_instances"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_rest_call_inline()
    {
        await using var run = await StartAsync(64);
        var workflow = await run.ImportAsync("service-tasks/01-rest-templating-and-typed-output.json");

        var instanceId = await run.StartAsync(ExampleRequester, workflow, new { requestId = "REQ-1", customerId = "CUST-1" });
        await run.ActAsync(ExampleReviewer, workflow, instanceId, "TASK_INSPECT_SERVICE_OUTPUTS", "FLOW_OUTPUT_REVIEW_TO_END");

        await run.ExpectHistoryAsync(instanceId, "service");
        Assert.Equal(1, run.Services.Calls("/orders/CUST-1"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_rest_call_inline_failing_into_an_error_boundary_and_an_error_end()
    {
        await using var run = await StartAsync(65);
        var workflow = await run.ImportAsync("service-tasks/02-rest-error-boundary-and-error-end.json");

        var retried = await run.StartAsync(ExampleRequester, workflow, new { requestId = "REQ-1", resourceId = "RES-1" });
        run.Services.Overrides["/failures/RES-1"] = (200, "{}");
        await run.ActAsync(ExampleOperator, workflow, retried, "TASK_REST_FAILURE_DECISION", "FLOW_OPERATOR_RETRY_REST",
            new { retryReason = "The service is back" });
        var faulted = await run.StartAsync(ExampleRequester, workflow, new { requestId = "REQ-2", resourceId = "RES-2" });
        await run.ActAsync(ExampleOperator, workflow, faulted, "TASK_REST_FAILURE_DECISION", "FLOW_OPERATOR_TO_ERROR_END",
            new { faultNote = "Gave up" });

        await run.ExpectVisitAsync(retried, workflow.Node("END_UNEXPECTED_REST_SUCCESS"));
        await run.ExpectStatusAsync(retried, "completed");
        await run.ExpectStatusAsync(faulted, "faulted");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_script_as_a_job()
    {
        await using var run = await StartAsync(66);
        var workflow = await run.ImportAsync("durable-jobs/01-async-before-after.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.DrainAsync();
        await run.ActAsync(Anyone, workflow, instanceId, "TASK_INSPECT_ASYNC_RESULT", "FLOW_FINISH_ASYNC_EXAMPLE");

        Assert.Equal(2, await run.CountAsync(
            "SELECT 1 FROM flowbit.workflow_jobs WHERE \"Kind\" IN ('asyncBefore', 'asyncAfter') AND \"Status\" = 'completed'"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_rest_call_as_a_job_with_a_retry()
    {
        await using var run = await StartAsync(67);
        var workflow = await run.ImportAsync("durable-jobs/02-retries-and-incident-recovery.json");
        // A job's REST call runs between its stage and its finalization: while the job waits for the answer, no
        // session of the database is in a transaction or runs a statement, so the call holds no lock.
        var busyDuringCalls = new List<int>();
        run.Services.DuringCall = async () => busyDuringCalls.Add(await run.ScalarAsync<int>(
            """
            SELECT count(*)::int FROM pg_stat_activity
            WHERE datname = current_database() AND pid <> pg_backend_pid() AND state <> 'idle'
            """));

        var instanceId = await run.StartAsync(ExampleRequester, workflow, new { scenario = "fail-once" });
        await run.DrainAsync();
        await run.ActAsync(ExampleOperator, workflow, instanceId, "USER_TASK_3", "FLOW_301");

        Assert.Equal([0, 0], busyDuringCalls);
        Assert.Equal(2, run.Services.Calls("/retry"));
        Assert.Equal(2, await run.CountAsync("SELECT 1 FROM flowbit.workflow_job_attempts"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_scripts_as_jobs_failing_into_error_boundaries()
    {
        await using var run = await StartAsync(68);
        var workflow = await run.ImportAsync("durable-jobs/03-error-boundary-precedence.json");

        var instanceId = await run.StartAsync(ExampleRequester, workflow);
        await run.DrainAsync();
        await run.ActAsync(ExampleOperator, workflow, instanceId, "USER_TASK_6", "FLOW_601");

        await run.ExpectVisitAsync(instanceId, workflow.Node("ERROR_BOUNDARY_EVENT_3"));
        await run.ExpectVisitAsync(instanceId, workflow.Node("ERROR_BOUNDARY_EVENT_5"));
        Assert.Equal(0, await run.CountAsync("SELECT 1 FROM flowbit.workflow_incidents"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_rest_calls_as_jobs_routed_by_status_and_failing_without_a_match()
    {
        await using var run = await StartAsync(69);
        var workflow = await run.ImportAsync("durable-jobs/04-rest-status-routing-and-retries.json");

        var duplicate = await run.StartAsync(ExampleRequester, workflow, new { scenario = "409" });
        await run.DrainAsync();
        var unmatched = await run.StartAsync(ExampleRequester, workflow, new { scenario = "503" });
        await run.DrainAsync();

        await run.ExpectVisitAsync(duplicate, workflow.Node("END_RESERVATION_EXISTED"));
        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.workflow_incidents WHERE \"InstanceId\" = @id AND \"Status\" = 'open'", ("id", unmatched)));
        Assert.Equal(3, run.Services.Calls("/stock/503"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_rest_call_inline_failing_without_a_boundary()
    {
        await using var run = await StartAsync(74);
        // The REST error-boundary example without its boundary and the boundary's path.
        var workflow = await run.ImportAsync("service-tasks/02-rest-error-boundary-and-error-end.json", definition =>
        {
            Remove(definition["flowNodes"]!.AsArray(), node => node["id"]!.GetValue<int>() is 3 or 4 or 5);
            Remove(definition["sequenceFlows"]!.AsArray(), flow => flow["id"]!.GetValue<int>() is 301 or 401 or 402);
        });

        await run.SendAsync(ExampleRequester, HttpMethod.Post, "/api/instances",
            new { workflowId = workflow.Id, variables = new { requestId = "REQ-1", resourceId = "RES-1" } },
            HttpStatusCode.BadRequest);

        Assert.Equal(1, run.Services.Calls("/failures/RES-1"));
        Assert.Equal(0, await run.CountAsync("SELECT 1 FROM flowbit.workflow_instances"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_script_as_a_job_failing_without_a_boundary()
    {
        await using var run = await StartAsync(75);
        // The error-boundary precedence example without its boundaries: the first script fails on every attempt.
        var workflow = await run.ImportAsync("durable-jobs/03-error-boundary-precedence.json", definition =>
        {
            Remove(definition["flowNodes"]!.AsArray(), node => node["id"]!.GetValue<int>() is 3 or 4 or 5 or 6 or 7);
            Remove(definition["sequenceFlows"]!.AsArray(), flow => flow["id"]!.GetValue<int>() is 301 or 401 or 501 or 601);
        });

        var instanceId = await run.StartAsync(ExampleRequester, workflow);
        await run.DrainAsync();

        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.workflow_incidents WHERE \"InstanceId\" = @id AND \"Status\" = 'open'", ("id", instanceId)));
        await run.ExpectStatusAsync(instanceId, "running");
        await run.VerifyAsync();
    }

    // ---------------------------------------------------------------- call activities and multi-instance work

    [Fact]
    public async Task Activities_call_activity_completes()
    {
        await using var run = await StartAsync(70);
        var child = await run.ImportAsync("call-activities/01-manager-approval-child.json");
        var parent = await run.ImportAsync("call-activities/02-purchase-request-call.json");

        var parentId = await run.StartAsync(Anyone, parent, new { requestedAmount = 500, requestId = "REQ-1" });
        await run.DrainAsync();
        var childId = await ChildAsync(run, parentId);
        await run.ActAsync(Manager, child, childId, "TASK_REVIEW_REQUEST", "FLOW_APPROVE");
        await run.DrainAsync();
        await run.ActAsync(new CharacterizationActor("char-purchasing", "Purchasing"), parent, parentId, "TASK_PLACE_ORDER", "FLOW_ORDER_PLACED");

        await run.ExpectStatusAsync(childId, "completed");
        await run.ExpectStatusAsync(parentId, "completed");
        Assert.Equal(1, await run.CountAsync("SELECT 1 FROM flowbit.call_activity_executions WHERE \"State\" = 'completed'"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_call_activity_fails()
    {
        await using var run = await StartAsync(71);
        var child = await run.ImportAsync("call-activities/01-manager-approval-child.json");
        var parent = await run.ImportAsync("call-activities/03-purchase-request-call-failure.json");

        var parentId = await run.StartAsync(Anyone, parent, new { requestedAmount = 500, requestId = "REQ-1" });
        await run.DrainAsync();
        var childId = await ChildAsync(run, parentId);
        await run.ActAsync(Manager, child, childId, "TASK_REVIEW_REQUEST", "FLOW_REJECT");
        await run.DrainAsync();
        await run.ActAsync(new CharacterizationActor("char-purchasing", "Purchasing"), parent, parentId, "TASK_REVIEW_FAILED_APPROVAL", "FLOW_CLOSE");

        await run.ExpectStatusAsync(childId, "faulted");
        await run.ExpectVisitAsync(parentId, parent.Node("BOUNDARY_APPROVAL_FAILED"));
        await run.ExpectStatusAsync(parentId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_multi_instance_user_task()
    {
        await using var run = await StartAsync(72);
        var workflow = await run.ImportAsync("multi-instance/01-parallel-collection-assignees.json");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-coordinator", "ReviewCoordinator"), workflow);
        foreach (var reviewer in new[] { "alice", "bob", "carol" })
        {
            var taskId = await run.ScalarAsync<long>(
                "SELECT \"Id\" FROM flowbit.user_tasks WHERE \"InstanceId\" = @id AND \"Assignee\" = @assignee AND \"Status\" = 'active'",
                ("id", instanceId), ("assignee", reviewer));
            await run.SendAsync(new CharacterizationActor(reviewer, "Reviewer"), HttpMethod.Post,
                $"/api/user-tasks/{taskId}/flows/{workflow.Flow("FLOW_COMPLETE_PARALLEL_REVIEW")}",
                new { variables = new { reviewComment = $"Reviewed by {reviewer}" } });
        }

        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.multi_instance_executions WHERE \"Status\" = 'completed' AND \"CompletedCount\" = 3"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Activities_automatic_multi_instance_body()
    {
        await using var run = await StartAsync(73);
        var workflow = await run.ImportAsync("multi-instance/10-ncalc-script-per-item.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        await run.DrainAsync();

        Assert.Equal(3, await run.CountAsync(
            "SELECT 1 FROM flowbit.multi_instance_activity_items WHERE \"Status\" = 'completed'"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    private static Task<long> ChildAsync(CharacterizationRun run, long parentId) =>
        run.ScalarAsync<long>(
            "SELECT \"Id\" FROM flowbit.workflow_instances WHERE \"CallRootInstanceId\" = @parent ORDER BY \"Id\" LIMIT 1",
            ("parent", parentId));

    private static void Remove(JsonArray array, Func<JsonNode, bool> predicate)
    {
        foreach (var item in array.Where(item => predicate(item!)).ToList())
        {
            array.Remove(item);
        }
    }

    // ---------------------------------------------------------------- administration

    [Fact]
    public async Task Administration_cancel()
    {
        await using var run = await StartAsync(80);
        var (_, instanceId) = await StartPurchaseAsync(run, 1500);

        await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Post, $"/api/instances/{instanceId}/cancel");

        await run.ExpectStatusAsync(instanceId, "cancelled");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Administration_terminal_reactivation()
    {
        await using var run = await StartAsync(81);
        var workflow = await run.ImportAsync("user-tasks/01-roles-claim-and-bypass.json");
        var reviewer = new CharacterizationActor("char-reviewer", "Reviewer");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-requester", "Requester"), workflow, new { requestReference = "REF-1" });
        await run.ClaimAsync(reviewer, workflow, instanceId, "TASK_CLAIMED_REVIEW");
        await run.ActAsync(reviewer, workflow, instanceId, "TASK_CLAIMED_REVIEW", "FLOW_APPROVE_AFTER_CLAIM", new { reviewNote = "Reviewed" });
        await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Get, $"/api/instances/{instanceId}/reactivation");
        await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Post, $"/api/instances/{instanceId}/reactivation", new
        {
            targetNodeId = workflow.Node("TASK_CLAIMED_REVIEW"),
            expectedWorkflowId = workflow.Id,
            expectedUpdatedAt = await InstanceUpdatedAtAsync(run, instanceId),
            reason = "Review again"
        });
        await run.ActAsync(new CharacterizationActor("char-supervisor", "Supervisor"), workflow, instanceId,
            "TASK_CLAIMED_REVIEW", "FLOW_SUPERVISOR_BYPASS_CLAIM", new { escalationNote = "Escalated after reactivation" });

        await run.ExpectHistoryAsync(instanceId, "instanceReactivated");
        await run.ExpectVisitAsync(instanceId, workflow.Node("END_SUPERVISOR_ESCALATION"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Administration_version_change()
    {
        await using var run = await StartAsync(82);
        var first = await run.ImportAsync("user-tasks/01-roles-claim-and-bypass.json");
        var reviewer = new CharacterizationActor("char-reviewer", "Reviewer");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-requester", "Requester"), first, new { requestReference = "REF-1" });
        var second = await run.NewVersionAsync(first, definition =>
            definition["flowNodes"]!.AsArray().Single(node => node!["externalId"]?.GetValue<string>() == "END_CLAIMED_REVIEW_APPROVED")!
                ["name"] = "Approved in version 2");
        await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Post, $"/api/instances/{instanceId}/version-change", new
        {
            targetWorkflowId = second.Id,
            expectedSourceWorkflowId = first.Id,
            expectedUpdatedAt = await InstanceUpdatedAtAsync(run, instanceId),
            reason = "Move to version 2"
        });
        await run.ClaimAsync(reviewer, second, instanceId, "TASK_CLAIMED_REVIEW");
        await run.ActAsync(reviewer, second, instanceId, "TASK_CLAIMED_REVIEW", "FLOW_APPROVE_AFTER_CLAIM", new { reviewNote = "Reviewed" });

        Assert.Equal(1, await run.CountAsync("SELECT 1 FROM flowbit.workflow_instance_version_changes"));
        Assert.Equal(second.Id, await run.ScalarAsync<long>(
            "SELECT \"WorkflowDefinitionId\" FROM flowbit.workflow_instances WHERE \"Id\" = @id", ("id", instanceId)));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Administration_administrative_action()
    {
        await using var run = await StartAsync(83);
        var workflow = await run.ImportAsync("basics/10-admin-action.json");

        var instanceId = await run.StartAsync(Anyone, workflow);
        var positions = await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Get, $"/api/instances/{instanceId}/administrative-actions");
        var position = positions!["items"]!.AsArray().Single()!["position"]!;
        await run.SendAsync(CharacterizationActor.Admin, HttpMethod.Post, $"/api/instances/{instanceId}/administrative-actions", new
        {
            expectedWorkflowDefinitionId = workflow.Id,
            sourceNodeId = position["nodeId"]!.GetValue<int>(),
            positionKind = position["positionKind"]!.GetValue<string>(),
            positionId = position["positionId"]!.GetValue<long>(),
            flowId = 106,
            expectedTokenId = position["tokenId"]!.GetValue<long>(),
            expectedTokenActivationId = position["tokenActivationId"]!.GetValue<string>(),
            expectedPositionUpdatedAt = position["positionUpdatedAt"]!.GetValue<string>(),
            expectedAffectedTaskCount = position["affectedTaskCount"]!.GetValue<int>(),
            reason = "Close it administratively"
        });

        Assert.Equal(1, await run.CountAsync("SELECT 1 FROM flowbit.administrative_action_batches WHERE \"Status\" = 'completed'"));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Administration_variable_update()
    {
        await using var run = await StartAsync(84);
        var workflow = await run.ImportAsync("basics/01-lanes-external-ids-and-variable-scopes.json");

        var instanceId = await run.StartAsync(new CharacterizationActor("char-requester", "Requester"), workflow, new { requestId = "REQ-1" });
        await UpdateVariableAsync(run, instanceId, "statusLabel", "reviewed");

        Assert.Equal(1, await run.CountAsync("SELECT 1 FROM flowbit.instance_variable_updates"));
        await run.VerifyAsync();
    }

    private static Task<DateTimeOffset> InstanceUpdatedAtAsync(CharacterizationRun run, long instanceId) =>
        run.ScalarAsync<DateTimeOffset>("SELECT \"UpdatedAt\" FROM flowbit.workflow_instances WHERE \"Id\" = @id", ("id", instanceId));
}
