using System.Net;
using System.Runtime.CompilerServices;
using Xunit;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 5: what each transition writes, recorded at the build before the phase and compared after every
/// step. Each scenario drives a workflow of the example catalog, or a small definition of its own, through the
/// API and the Worker's job processing, checks that it reached the case it is named for, and then compares every
/// response and every row with its record under <c>Characterization/</c>. See <see cref="CharacterizationRun"/>.
/// The record is retired with the next intended change of what a transition writes: record again, and review the
/// diff as that change.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed partial class TransitionCharacterizationTests(PostgresApiFixture fixture)
{
    private static readonly CharacterizationActor Requester = new("char-requester", "Requester");
    private static readonly CharacterizationActor Manager = new("char-manager", "Manager");
    private static readonly CharacterizationActor Finance = new("char-finance", "Finance");
    private static readonly CharacterizationActor Lead = new("char-lead", "ProcurementLead");
    private static readonly CharacterizationActor Buyer = new("char-buyer", "Buyer");
    private static readonly CharacterizationActor DepartmentHead = new("char-head", "DepartmentHead");

    private Task<CharacterizationRun> StartAsync(int number, [CallerMemberName] string scenario = "", [CallerFilePath] string file = "") =>
        CharacterizationRun.StartAsync(
            fixture,
            scenario,
            number,
            Path.Combine(Path.GetDirectoryName(file)!, "Characterization"));

    // ---------------------------------------------------------------- the purchase-request showcase

    private static async Task<(CharacterizedWorkflow Workflow, long InstanceId)> StartPurchaseAsync(
        CharacterizationRun run, decimal amount)
    {
        var workflow = await run.ImportAsync("showcases/01-purchase-request-approval.json");
        var instanceId = await run.StartAsync(Requester, workflow, new
        {
            requestNumber = "PR-CHAR-1",
            title = "Characterization request",
            category = "software",
            amount,
            managerUser = Manager.Name
        });
        return (workflow, instanceId);
    }

    [Fact]
    public async Task Showcase_plain_path()
    {
        await using var run = await StartAsync(1);
        var (workflow, instanceId) = await StartPurchaseAsync(run, 1200);

        await run.ActAsync(Manager, workflow, instanceId, "TASK_MANAGER_REVIEW", "FLOW_MANAGER_APPROVE", new { managerComment = "Looks fine" });
        await run.ClaimAsync(Finance, workflow, instanceId, "TASK_CONFIRM_BUDGET");
        await run.ActAsync(Finance, workflow, instanceId, "TASK_CONFIRM_BUDGET", "FLOW_BUDGET_CONFIRMED", new { budgetCode = "IT-2026" });
        await run.AssignAsync(Lead, workflow, instanceId, "TASK_SELECT_SUPPLIER", Buyer.Name);
        await run.ActAsync(Buyer, workflow, instanceId, "TASK_SELECT_SUPPLIER", "FLOW_SUPPLIER_SELECTED", new { supplierName = "Contoso", quotedAmount = 1100 });
        await run.ActAsync(Buyer, workflow, instanceId, "TASK_PLACE_ORDER", "FLOW_ORDER_PLACED", new { purchaseOrderNumber = "PO-CHAR-1" });
        await run.DetailAsync(instanceId);

        await run.ExpectStatusAsync(instanceId, "completed");
        await run.ExpectVisitAsync(instanceId, workflow.Node("END_PURCHASE_ORDERED"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Showcase_board_vote_with_early_quorum()
    {
        await using var run = await StartAsync(2);
        var (workflow, instanceId) = await StartPurchaseAsync(run, 25000);

        await run.ActAsync(Manager, workflow, instanceId, "TASK_MANAGER_REVIEW", "FLOW_MANAGER_APPROVE", new { managerComment = "Board decides" });
        await run.ActAsync(new CharacterizationActor("char-board-a", "BoardMember"), workflow, instanceId,
            "TASK_BOARD_VOTE", "FLOW_BOARD_APPROVE", new { voteComment = "Approve" });
        await run.ActAsync(new CharacterizationActor("char-board-b", "BoardMember"), workflow, instanceId,
            "TASK_BOARD_VOTE", "FLOW_BOARD_APPROVE", new { voteComment = "Approve" });

        // Two approvals win before the third member votes, and the third item is cancelled.
        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.multi_instance_executions WHERE \"InstanceId\" = @id AND \"Status\" = 'completed' AND \"CompletionReason\" = 'condition'",
            ("id", instanceId)));
        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.user_tasks WHERE \"InstanceId\" = @id AND \"NodeId\" = @node AND \"Status\" = 'cancelled'",
            ("id", instanceId), ("node", workflow.Node("TASK_BOARD_VOTE"))));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Showcase_rejection()
    {
        await using var run = await StartAsync(3);
        var (workflow, instanceId) = await StartPurchaseAsync(run, 800);

        await run.ActAsync(Manager, workflow, instanceId, "TASK_MANAGER_REVIEW", "FLOW_MANAGER_REJECT", new { rejectionReason = "Not needed" });

        await run.ExpectStatusAsync(instanceId, "completed");
        await run.ExpectVisitAsync(instanceId, workflow.Node("END_REJECTED"));
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Showcase_review_deadline_timer_boundary_fires()
    {
        await using var run = await StartAsync(4);
        var (workflow, instanceId) = await StartPurchaseAsync(run, 900);

        await run.FireTimerAsync(instanceId, workflow.Node("BOUNDARY_REVIEW_OVERDUE"));
        await run.ClaimAsync(DepartmentHead, workflow, instanceId, "TASK_ESCALATED_REVIEW");
        await run.ActAsync(DepartmentHead, workflow, instanceId, "TASK_ESCALATED_REVIEW", "FLOW_ESCALATED_REJECT", new { rejectionReason = "The review came too late" });

        await run.ExpectVisitAsync(instanceId, workflow.Node("BOUNDARY_REVIEW_OVERDUE"));
        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.user_tasks WHERE \"InstanceId\" = @id AND \"NodeId\" = @node AND \"Status\" = 'cancelled'",
            ("id", instanceId), ("node", workflow.Node("TASK_MANAGER_REVIEW"))));
        await run.ExpectStatusAsync(instanceId, "completed");
        await run.VerifyAsync();
    }

    [Fact]
    public async Task Showcase_terminate_end_cancels_the_supplier_selection()
    {
        await using var run = await StartAsync(5);
        var (workflow, instanceId) = await StartPurchaseAsync(run, 700);

        await run.ActAsync(Manager, workflow, instanceId, "TASK_MANAGER_REVIEW", "FLOW_MANAGER_APPROVE", new { managerComment = "Fine" });
        await run.ClaimAsync(Finance, workflow, instanceId, "TASK_CONFIRM_BUDGET");
        await run.ActAsync(Finance, workflow, instanceId, "TASK_CONFIRM_BUDGET", "FLOW_NO_BUDGET", new { budgetNote = "The budget is spent" });

        await run.ExpectStatusAsync(instanceId, "completed");
        await run.ExpectVisitAsync(instanceId, workflow.Node("END_STOPPED_NO_BUDGET"), "terminateEnd");
        Assert.Equal(1, await run.CountAsync(
            "SELECT 1 FROM flowbit.user_tasks WHERE \"InstanceId\" = @id AND \"NodeId\" = @node AND \"Status\" = 'cancelled'",
            ("id", instanceId), ("node", workflow.Node("TASK_SELECT_SUPPLIER"))));
        await run.VerifyAsync();
    }
}
