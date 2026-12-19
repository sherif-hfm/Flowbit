using Flowbit.Infrastructure.Entities;
using Flowbit.Infrastructure.Repositories;
using Flowbit.Service.Models;
using Flowbit.Service.Services;
using Xunit;
using static Flowbit.Tests.LeaseRoundTestData;

namespace Flowbit.Tests;

/// <summary>
/// PERF-01 phase 4: a lease round takes the activity jobs a Worker guarantees before any control
/// job, then control jobs, then activity jobs for the slots that are left. It holds no slot empty,
/// and the fairness key, <c>MaxPerInstance</c>, and the share allowance of EVENT-04G still hold.
/// </summary>
[Collection(PostgresApiCollection.Name)]
public sealed class LeaseRoundGuaranteedShareTests(PostgresApiFixture fixture)
{
    [Fact]
    public async Task WithABacklogOfBothClassesARoundTakesTheGuaranteedActivityJobsFirst()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_share");
        var (definition, instances) = await AddInstancesAsync(database, "backlog", 80);
        // Forty instances with a due control job and forty others with a due activity job. The
        // control jobs came due first.
        await AddJobsAsync(database, instances.Select((instance, index) => index < 40
            ? NewJob(definition, instance, WorkflowJobClasses.Control, dueDaysAgo: 9, dueOffsetSeconds: index)
            : NewJob(definition, instance, WorkflowJobClasses.Activity, dueDaysAgo: 2, dueOffsetSeconds: index)));

        // Three activity jobs first, then control jobs for the other five slots.
        var leased = await LeaseAsync(database, Request(8, 6, activityFirstCount: 3));
        string[] activityThenControl =
            [.. Enumerable.Repeat(WorkflowJobClasses.Activity, 3), .. Enumerable.Repeat(WorkflowJobClasses.Control, 5)];
        Assert.Equal(activityThenControl, leased.Select(job => job.QueueClass));
        // Each class in its own queue order.
        Assert.Equal(leased.Take(3).OrderBy(job => job.DueAt).Select(job => job.Id), leased.Take(3).Select(job => job.Id));
        Assert.Equal(leased.Skip(3).OrderBy(job => job.DueAt).Select(job => job.Id), leased.Skip(3).Select(job => job.Id));
        await CompleteAsync(database, [.. leased.Select(job => job.Id)]);

        // Without a guaranteed share control jobs take every slot, as before.
        leased = await LeaseAsync(database, Request(8, 6));
        Assert.All(leased, job => Assert.Equal(WorkflowJobClasses.Control, job.QueueClass));
        Assert.Equal(8, leased.Length);
        await CompleteAsync(database, [.. leased.Select(job => job.Id)]);

        // The share never passes the activity slots that are free.
        leased = await LeaseAsync(database, Request(8, 2, activityFirstCount: 5));
        Assert.Equal(2, leased.Count(job => job.QueueClass == WorkflowJobClasses.Activity));
        Assert.Equal(6, leased.Count(job => job.QueueClass == WorkflowJobClasses.Control));
        Assert.Equal(WorkflowJobClasses.Activity, leased[0].QueueClass);
        Assert.Equal(WorkflowJobClasses.Activity, leased[1].QueueClass);
    }

    [Fact]
    public async Task TheShareHoldsNoSlotEmpty()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_share");
        var (definition, instances) = await AddInstancesAsync(database, "one-class", 30);
        await AddJobsAsync(database, instances.Take(15)
            .Select(instance => NewJob(definition, instance, WorkflowJobClasses.Control, dueDaysAgo: 3)));

        // No activity job is due: control jobs take every free slot.
        var leased = await LeaseAsync(database, Request(8, 6, activityFirstCount: 3));
        Assert.Equal(8, leased.Length);
        Assert.All(leased, job => Assert.Equal(WorkflowJobClasses.Control, job.QueueClass));
        await CompleteAsync(database, [.. leased.Select(job => job.Id)]);
        leased = await LeaseAsync(database, Request(8, 6, activityFirstCount: 3));
        Assert.Equal(7, leased.Length);
        await CompleteAsync(database, [.. leased.Select(job => job.Id)]);

        // No control job is due: activity jobs fill the activity slots, not only the guaranteed ones.
        await AddJobsAsync(database, instances.Skip(15)
            .Select(instance => NewJob(definition, instance, WorkflowJobClasses.Activity, dueDaysAgo: 3)));
        leased = await LeaseAsync(database, Request(8, 6, activityFirstCount: 3));
        Assert.Equal(6, leased.Length);
        Assert.All(leased, job => Assert.Equal(WorkflowJobClasses.Activity, job.QueueClass));

        // Fewer activity jobs due than guaranteed: the round takes them and nothing else is due.
        await CompleteAsync(database, [.. leased.Select(job => job.Id)]);
        leased = await LeaseAsync(database, Request(8, 6, activityFirstCount: 6));
        Assert.Equal(6, leased.Length);
        await CompleteAsync(database, [.. leased.Select(job => job.Id)]);
        leased = await LeaseAsync(database, Request(8, 6, activityFirstCount: 6));
        Assert.Equal(3, leased.Length);
    }

    [Fact]
    public async Task TheShareKeepsTheFairnessKeyThePerInstanceCapAndRecoveryFirst()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_share");
        var (definition, instances) = await AddInstancesAsync(database, "rules", 5);
        // Instance 0 has a due control job and a due activity job: one key.
        var control = NewJob(definition, instances[0], WorkflowJobClasses.Control, dueDaysAgo: 9);
        var activity = NewJob(definition, instances[0], WorkflowJobClasses.Activity, dueDaysAgo: 2);
        // Instance 1 runs two activity jobs with a live lease and has the activity job that is due longest.
        var capped = NewJob(definition, instances[1], WorkflowJobClasses.Activity, dueDaysAgo: 20);
        var running = Enumerable.Range(0, 2)
            .Select(_ => Running(NewJob(definition, instances[1], WorkflowJobClasses.Activity, 3), expiresInDays: 1))
            .ToArray();
        // Instance 2 has an expired activity lease, and instance 3 a queued activity job that came due earlier.
        var expired = Running(NewJob(definition, instances[2], WorkflowJobClasses.Activity, 1), expiresInDays: -1);
        var queued = NewJob(definition, instances[3], WorkflowJobClasses.Activity, dueDaysAgo: 8);
        await AddJobsAsync(database, [control, activity, capped, .. running, expired, queued]);

        // One activity job first: the recovered lease, before any queued activity job.
        var leased = await LeaseAsync(database, Request(1, 1, maxPerInstance: 2, activityFirstCount: 1));
        Assert.Equal(expired.Id, Assert.Single(leased).Id);

        // Two more first: the queued jobs in due order, without the capped instance's job. Instance 0
        // gives its activity job, so its control job waits for the next round.
        leased = await LeaseAsync(database, Request(8, 6, maxPerInstance: 2, activityFirstCount: 2));
        Assert.Equal(new[] { queued.Id, activity.Id }, leased.Select(job => job.Id));
        await CompleteAsync(database, [activity.Id]);
        leased = await LeaseAsync(database, Request(8, 6, maxPerInstance: 2, activityFirstCount: 2));
        Assert.Equal(control.Id, Assert.Single(leased).Id);

        await using var db = database.CreateDbContext();
        Assert.Equal(WorkflowJobStatuses.Queued, db.WorkflowJobs.Single(job => job.Id == capped.Id).Status);
    }

    [Fact]
    public async Task ShareJobsCountTowardTheShareAndKeepTheirAllowance()
    {
        await using var database = await ComparisonDatabase.CreateAsync(fixture.ConnectionString, "lease_share");
        // Three families with a share job each, due before everything else, and one family with scripts.
        var shares = new List<WorkflowJobEntity>();
        foreach (var index in Enumerable.Range(0, 3))
        {
            var (family, _) = await AddInstancesAsync(database, $"split-{index}", 0);
            shares.Add(NewJob(family, null, WorkflowJobClasses.Activity, dueDaysAgo: 30 - index,
                kind: WorkflowJobKinds.SignalBroadcastDeliver, phase: SignalDeliveryShares.SharePhase));
        }

        var (definition, instances) = await AddInstancesAsync(database, "scripts", 12);
        var scripts = instances.Take(6)
            .Select((instance, index) => NewJob(definition, instance, WorkflowJobClasses.Activity, dueDaysAgo: 9, dueOffsetSeconds: index))
            .ToArray();
        var timers = instances.Skip(6)
            .Select((instance, index) => NewJob(definition, instance, WorkflowJobClasses.Control, dueDaysAgo: 5, dueOffsetSeconds: index))
            .ToArray();
        await AddJobsAsync(database, [.. shares, .. scripts, .. timers]);

        // Three activity jobs first: the three share jobs lead the queue, and the allowance takes
        // one. The two it leaves out are not replaced in this round; control jobs follow, and the
        // other activity slots go to scripts.
        var leased = await LeaseAsync(database, Request(8, 6, maxSignalShareCount: 1, activityFirstCount: 3));
        Assert.Equal(shares[0].Id, leased[0].Id);
        Assert.Equal(1, leased.Count(job => SignalDeliveryShares.IsShareJob(job.Kind, job.Phase)));
        Assert.Equal(timers.Select(job => job.Id), leased.Skip(1).Take(6).Select(job => job.Id));
        Assert.Equal(scripts[0].Id, leased[7].Id);
        Assert.Equal(8, leased.Length);

        // With no allowance left, the share jobs stay out of the ranking and scripts are first.
        leased = await LeaseAsync(database, Request(4, 4, maxSignalShareCount: 0, activityFirstCount: 3));
        Assert.Equal(scripts.Skip(1).Take(4).Select(job => job.Id), leased.Select(job => job.Id));
    }

    /// <summary>One round as the repository leases it; the leased jobs in lease order.</summary>
    private static async Task<WorkflowJobRecord[]> LeaseAsync(ComparisonDatabase database, WorkflowJobLeaseRequest request)
    {
        await using var db = database.CreateDbContext();
        var repository = new WorkflowJobRepository(db, database.DataSource);
        var leases = await repository.LeaseRunnableAsync(request, CancellationToken.None);
        return [.. leases.Select(lease => lease.Job)];
    }
}
