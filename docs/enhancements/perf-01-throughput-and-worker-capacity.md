# PERF-01: Throughput and Worker capacity

[Enhancement backlog](README.md) · [Capacity planning](../deployment.md#capacity-planning) · [Documentation home](../index.md)

| Field | Value |
| --- | --- |
| Status | In progress since 2026-12-07: phases 1, 2, and 3 are implemented and measured, see [phase 1 results](#phase-1-results-2026-12-07), [phase 2 results](#phase-2-results-2026-12-09), and [phase 3 results](#phase-3-results-2026-12-12). Phase 3's measurements found that inboxes slow down between vacuums of `user_tasks`; a migration now has autovacuum vacuum the table sooner, see [vacuuming `user_tasks`](#vacuuming-user_tasks-2026-12-12). Phase 4 was planned on 2026-12-18 from its [evidence](#phase-4-evidence-2026-12-18) and agreed by the user the same day, then implemented on 2026-12-18 and 19 and measured on 2026-12-19, see [phase 4 results](#phase-4-results-2026-12-18). Phase 5 was planned on 2026-12-20 from its [evidence](#phase-5-evidence-2026-12-20) and agreed by the user the same day, with all three decisions as proposed; its steps 1 and 2, the measures and the characterization, were implemented the same day, see [phase 5 steps 1 and 2](#phase-5-steps-1-and-2-2026-12-20), and steps 3 and 4, which turned EF's automatic savepoints off and hold one connection for each request, on 2026-12-21, see [phase 5 step 3](#phase-5-step-3-no-automatic-savepoints-2026-12-21) and [phase 5 step 4](#phase-5-step-4-one-connection-for-a-request-2026-12-21). Step 5, on 2026-12-22, measured a held connection for a Worker job and did not adopt it, see [phase 5 step 5](#phase-5-step-5-a-worker-jobs-connections-2026-12-22). Step 6, implemented on 2026-12-22 and measured on 2026-12-23, leaves out statements that have nothing to do for a definition, node, or task, see [phase 5 step 6](#phase-5-step-6-statements-with-nothing-to-do-2026-12-22). Phase 6 is planned later: see [status by part](#status-by-part). The phase order and the first release were agreed on 2026-11-26, after the wider load tests. |
| Category | Performance and capacity |
| Effort | L for all six phases; the first release is S, then M to L, then M |
| Priority | Not ranked |
| Depends on | None |
| Related | [EVENT-04G](event-04g-parallel-signal-delivery.md), [INT-02](int-02-webhook-verification-follow-ups.md) |

## Summary

Keep a deployment fast as its data grows, then raise how much work it carries, in the order the load tests of 2026-11-25 and 26 suggest:

1. Apply the quick fixes: one missing index, PostgreSQL settings, and connection settings.
2. Make inboxes, searches, and the Worker's polling cost what they return, not all the data behind them.
3. Let retention remove history as fast as a deployment creates it.
4. Give the Worker's script, service, and signal jobs a guaranteed share of its slots.
5. Run fewer database statements for each transition.
6. Store less for each completed instance.

The first release is phases 1 to 3, and all three are implemented, as [status by part](#status-by-part) says. Each later phase is planned and released on its own; [phase 4](#phase-4-the-workers-job-picking-effort-m-no-migration) is implemented and measured: a Worker's rounds take half as long, and a share of its slots keeps scripts, service calls, and signal deliveries from waiting behind every timer. [Phase 5](#phase-5-fewer-statements-for-each-transition-effort-l-no-migration) is planned and agreed, and its first six steps are done: the measures, the characterization, saves without savepoints, one connection for a request, the measurement that left Worker jobs without a held connection, and leaving out the statements that have nothing to do. Its evidence shows that a purchase request spends most of its time on 541 round trips to the database, and the plan removes about a third of them. A smaller item found by [INT-02](int-02-webhook-verification-follow-ups.md) is planned beside the phases: the [webhook capture lookup](#webhook-capture-lookup-effort-s-one-migration), which can cost 18 times as much while the subscription statistics are stale.

## Why it adds value

- **Throughput falls as history grows.** On a small database, 8 users completed 3.87 purchase requests per second. After 100,000 completed requests the same machine completed 2.37, and after a million 1.31. At 3,700 requests a day, a million is nine months.
- **Inboxes slow with all open work, not with the user's own.** With 250,000 open tasks every inbox took 3.2–3.8 seconds, and a user who opens the inbox before each action completed 0.20 purchase requests per second. With 32,625 open requests on a million completed ones, a manager's inbox of 327 tasks took 57 seconds.
- **Retention cannot keep history small.** A retention run clears about 20 finished instances for each category, so the hourly runs clear about 480 a day. History then grows without limit, which makes the two problems above worse.
- **Searches across all history fail.** On a million completed requests, a node-execution search over one day's 1.37 million visits passed the 30-second timeout and returned `500`.
- **Much of this is cheap to fix.** One index should restore most of the lost throughput, and turning PostgreSQL's JIT compiler off made inboxes 3 to 4 times faster on 250,000 open tasks.
- **A setting alone gives about 30% on a small database.** Preparing statements automatically raised purchase throughput from about 3.7 to 4.9 requests per second, with no code change. It was not a default, so no deployment had it; phase 1 made it one.
- **A burst of users fails requests.** With no pool size set, 132 simultaneous users exhausted PostgreSQL's connections, and 42 instance starts failed with `500`.
- **Signals and scripts wait behind timers.** At a load one Worker can carry, timer jobs began on time while script jobs waited 4 to 7 seconds at the median. Past that load, a signal delivery waited 3 minutes behind routine timers.
- **Capacity costs too much database work.** One purchase request ran 908 database statements, about 40 for each HTTP request, and added about 54 KB.

## First release acceptance criteria

Each figure is measured with the [lifecycle load test](../../Flowbit/tools/LifecycleLoadTest/README.md) on the machine of the [recorded runs](../deployment.md#capacity-planning), with one API and one Worker. Three databases are named below, each built as that README describes:

- **The open-task database:** 150,000 purchase requests parked at the manager's review and 50,000 at the budget check, which is 250,000 open tasks.
- **The history database:** 100,000 real purchase requests copied nine times, which is about one million completed requests.
- **The combined database:** the history database with about 30,000 requests parked at the manager's review.

The targets are proposals from one set of runs, and the plan may revise them. How a figure counts, set on 2026-12-07:

- **Rates.** A rate is the median of three runs of the same configuration, and this page records all three. On a small database, five runs without prepared statements ranged from 2.03 to 3.79 purchase requests per second, so one run decides nothing.
- **Read times.** A read's time is its median over the load test's `--probe-repeat` requests, 30 by default, unless the criterion names another measure.
- **Baselines.** Each "it was" figure below comes from the runs of 2026-11-25 and 26, on an earlier build. Before a phase changes anything, measure its baseline again in the same way at the current commit, and compare with that.

Quick fixes (phase 1):

- [x] On the history database, 8 users complete at least 3.3 purchase requests per second. It was 1.31, and 3.87 on a small database. Met on 2026-12-07: 4.96, 4.72, 4.93 with phase 1, against 1.36, 1.38, 1.39 before it.
- [x] No table an instance owns is read by a full scan during a purchase-request run on the history database. `pg_stat_user_tables` shows this, and a migration adds each index that was missing. Met: only `gateway_executions` was, and `AddGatewayExecutionInstanceIndex` adds its index.
- [ ] Flowbit's database sessions run with PostgreSQL's JIT compiler off, by default or through a documented setting, and on the open-task database every inbox probe takes at most 1.2 seconds. Partly met: JIT is off by default, and the inboxes took 1.06–1.35 s instead of 3.4–3.9 s with it, but a manager's inbox (1.32–1.35 s) and the Finance pool's amount filter (1.13–1.26 s) stay above 1.2 s with or without preparation. Left to phase 2.
- [x] The Compose stack gives PostgreSQL at least 1 GB of shared memory, and the [deployment guide](../deployment.md) says why. Met: `shm_size: 1gb`, explained under the [local Compose stack](../deployment.md#local-docker-compose-stack).
- [x] The Compose stack, the documented host commands, and the deployment guide set a `Maximum Pool Size` on the API and automatic statement preparation on the API and the Worker. A comparison recorded on this page chose the values. Met: preparation is a default of the data source, so every host gets it; the comparison is under [phase 1 results](#phase-1-results-2026-12-07).
- [x] A host started without a pool size on its connection string logs a warning that names the setting, as the Worker already does for its own pool. Met for the API; the Worker sizes its own pool.
- [x] 132 virtual users starting at the same moment (`--ramp 0`) complete without a `53300` error. Met with the API's pool at 60.
- [x] On a small database, purchase requests reach at least 4.7 per second at 8 users, 25% above the 3.7 of 2026-11-25. Met: 4.52, 4.95, 4.94; 3.07, 3.27, 3.66 without preparation.
- [ ] With prepared statements on, no read probe on the three databases is slower than with them off. Not met by decision: on the history and combined databases none was, and the node-execution search forces custom plans, but on the open-task database the inboxes keep generic plans and were 1–3% slower in the last run, a manager's inbox 17% in an earlier one. Forcing custom plans for the inbox cost 5–17% of purchase throughput, so the user chose on 2026-12-08 to leave the inbox to phase 2.
- [x] Prepared statements stay correct across an upgrade: a host that outlives a migration either keeps working or stops with a clear message, and the upgrade guide says which. Met: it keeps working after one `0A000` failure for each affected statement and connection, and the [deployment guide](../deployment.md#database-connections) and the upgrade rules say so and when to restart.
- [x] The full test suite and both browser suites pass with the new settings. Met on 2026-12-08 with the final code: 6,669 tests, 157 smoke scenarios, and 193 acceptance scenarios. An earlier smoke run failed one Local-login case at 1440×900 on a page that did not become interactive within 5 seconds; that case passed on its own rerun and in the final run.

Reads at scale (phase 2), revised on 2026-12-09 with the [phase 2 evidence](#phase-2-evidence-2026-12-09):

- [x] On the open-task database, a manager's inbox of 1,500 tasks takes at most 100 ms at the median, the Finance pool's first page of 50,000 at most 500 ms, and the inbox of an actor with no tasks at most 50 ms. The first two took 3.6 and 3.4 seconds, and an empty Finance inbox took 1.1 seconds at 150,000 open tasks. Since phase 1 they take 1.35 and 1.09 seconds. Met on 2026-12-09: 35–36 ms, 360–363 ms, and 10 ms, against 1,365 ms, 1,142 ms, and 262 ms before phase 2.
- [x] On the combined database, a manager's inbox takes at most 200 ms. It took 57 seconds, and 0.41 seconds since phase 1. Met: 22–30 ms, against 451 ms before phase 2.
- [x] On the open-task database, 8 users who open the inbox before each action complete at least 2.8 purchase requests per second. They completed 0.20, and 3.76 without the inbox reads. Met: 2.76, 2.80, 2.82, against 0.61, 0.62, 0.59 before phase 2.
- [x] Task management's first page takes at most 1 second on the open-task database and on the combined database. It took 6.4 and 48 seconds, and 6.4 and 3.3 seconds since phase 1. Met: 0.39–0.57 and 0.25 seconds, against 6.6 and 3.4 before phase 2.
- [x] The first page of running instances takes at most 200 ms on the combined database. It took 6.3 seconds, and 27–29 ms since phase 1. Phase 2 does not change this statement, so this criterion is a check that it stays there. Met: 28 ms.
- [x] No search returns `500` because it ran out of time. A search that passes its limit, 15 seconds by default, returns `400` with the code `search_too_broad`. On the combined database, the node-execution search for visits completed in a window that holds at least 1.2 million of them finishes within 5 seconds, wherever in the history the window lies. Revised: the criterion named the last day, which holds no visit on a copied history. Met: 2.48–2.51 s for windows of 1,249,076 visits at the history's old end, its middle, and the window of the evidence, each of which returned `500` before phase 2. `SearchLimitTests` shows the `400` for all five reads. A search that passes the limit only because the cache is cold is now refused too; see the results.
- [x] With 150,000 queued jobs and none due, each of the Worker's polling statements takes under 5 ms on average. The wake-up query took 128 ms, and 66 ms at the current commit. Met: over five idle minutes the wake-up averaged 0.028 ms, the queue statistics 0.048 ms, and the lease of due queued jobs 0.020 ms, against 27, 60, and 32 ms; no statement of the idle Worker averaged over 0.1 ms.
- [x] Every inbox, task-management, and search response keeps its current membership, total, order, and paging. A test runs the old and the new inbox statements over generated data that covers roles, assignment, claims, delegation, one item per actor, visibility conditions, filters, and sorts, and compares their results. The plan lists its cases. Met: `InboxStatementComparisonTests` (1,155 comparisons over 399 tasks), `TaskManagementStatementComparisonTests` (1,356 over 240 tasks, task distribution included), and `NodeExecutionPageComparisonTests` agree, and each checks that its data reaches the cases.
- [x] With prepared statements on, no inbox probe on the three databases is slower than with them off. Carried over from phase 1, where the inbox kept a generic plan that was 1–17% slower. Met within noise: in alternating runs every inbox probe was faster with preparation, on the combined database by 5–50%, except the open-task Finance amount filter, 420.6 and 418.2 ms against 417.8 and 419.0. The history database is now the combined one.
- [x] An inbox whose pool tasks are claimed by other users is no slower than the same inbox with them unclaimed. Added: the claim-bypass check costs time for each such task, and no probe had one. Met: with 5,000 of 55,000 Finance tasks claimed by others, 384.5, 378.5, and 375.5 ms, against 378.4, 380.8, and 379.1 ms with them unclaimed; before phase 2, 1,239 against 884 ms.
- [x] On a small database, 8 users still complete at least 4.7 purchase requests per second, the phase 1 criterion, with the new indexes and the search limit in place. Met: 4.63, 4.73, 4.91 with the limit, and 4.73, 4.50, 4.96 without it in alternating runs on one database, so the limit's round trip costs nothing measurable and the inbox keeps it; 4.91, 4.85, 4.80 before phase 2 on another fresh database.

Retention (phase 3), revised on 2026-12-11 with the [phase 3 evidence](#phase-3-evidence-2026-12-11):

- [x] On the combined database with a 240-day policy for workflow history, variable history, node activity, and administrative audits, retention removes the history of at least 100,000 finished instances for each of those categories in 24 hours, with the Worker at its default settings. Revised: the history database is now the combined one, and the rate counts while all four categories have a backlog. At the measured 20 a run, the hourly runs remove about 480; with this policy on this database they remove none, because the scan's first statement passes its 5-second limit. Met on 2026-12-11: in 4 hours 33,680, 78,911, and 44,503 instances, about 202,000, 473,000, and 267,000 a day, and all 201,464 for administrative audits in the first run; today's build removed none in an hour.
- [x] While retention runs at that rate, 8 users lose at most 10% of their purchase-request rate. The runs last long enough to include an autovacuum of `node_executions`. Met: against the mean of the runs without retention on either side, −0.4%, +2.3%, and −2.8% with an autovacuum of `node_executions` during the run. That autovacuum needed a lower threshold for the table, because at the default it starts after about a day of retention.
- [x] Once the backlog is cleared, a scheduled run that finds nothing new to remove uses under 2 seconds of database time on that database. Added: today every scan starts again at the lowest id and visits every instance that still has rows. Met on 2026-12-12: 9 batches and 42 ms of retention's work; every statement PostgreSQL ran during the run, the Worker's polling included, took 30 ms.
- [x] The retention preview answers within 5 seconds on that database for every category, at 240 days, 1 day, and a period older than all its data, with a lower bound if it cannot count everything in time. It returned `500`. Met: 0.01–0.76 s before the backlog was cleared and 0.01–0.09 s after it; administrative audits took 2.96 s for "at least 0" before the empty-table check and 0.013 s, exactly, with it.
- [x] Retention keeps every protection it has today: referenced and current records stay, an instance's history and its pruned marker commit together, and locked instances are skipped. A test compares what retention leaves with what the rules allow, over generated data whose instances finish in an order unlike their ids. The plan lists its cases. Met: `RetentionRulesComparisonTests` agrees with batch sizes 1, 7, and 250 and checks that its data reaches each case; the two rollback tests now cover batches of several instances.
- [x] A row whose protection ends later is still removed, and so are the rows of an instance that was locked when retention reached it. Added: today the next lap of the scan finds them, and the new scan has no laps. Met: `RetentionScanTests` removes a node visit and an audit row released by variable history, a node visit released by shared-variable history, and the rows of an instance that was locked, through the revisit queue.
- [x] The Retention page and the [getting-started guide](../getting-started.md) say that history is kept forever until a policy is set. Met: the page's notice appears in a real browser while all five history categories keep forever and not otherwise, and [getting started](../getting-started.md#when-to-run-the-worker) says it where it explains the Worker. The Worker logs it once at startup.

All phases:

- [x] [Capacity planning](../deployment.md#capacity-planning) records the new figures, and the deployment guide describes each new setting and how to size it. Met for the first release: [reads at scale](../deployment.md#reads-at-scale) and [retention at scale](../deployment.md#retention-at-scale) record phases 2 and 3, and the guide sizes the pool, the search limit, and retention's pace ([how retention keeps up](../deployment.md#how-retention-keeps-up)); phase 3 adds no setting.

## Later releases

- **A share of Worker slots for activity jobs** ([phase 4](#phase-4-the-workers-job-picking-effort-m-no-migration), implemented and measured on 2026-12-19). Its criteria are measured with one Worker at its default slots beside 8 signal users, on the machine and by the method of the [phase 4 evidence](#phase-4-evidence-2026-12-18), which gives today's figures. The first two are the targets set on 2026-11-26; the others were added with the plan.
  - [ ] With 300 timer users, activity jobs begin within 0.5 seconds of their due time at the median and 2 seconds at p95, and timer jobs within 0.3 seconds at p95. Today script jobs begin after 0.47–0.74 seconds at the median and 6.5–6.6 at p95, signal deliveries after 0.17–0.20 and 2.5–2.7, and timer jobs after 0.28–0.67 at p95. Not met, kept so by the user's decision: at the default share scripts began after 0.44 and 0.26 seconds at the median and 3.2 and 1.6 at p95, signal deliveries after 0.28 and 0.12, and 1.8 and 1.2, so activity jobs met the target in one of two runs; timer jobs began within 1.0–4.4 seconds at p95, because three slots keep running activity jobs during a wave of timers. No share kept timer jobs within 0.3 seconds; see the [phase 4 results](#phase-4-results-2026-12-18). The final build, in alternation with the build before on a larger job table: scripts after 0.44 and 0.28 seconds at the median and 2.6 at p95, against 0.61–0.73 and 5.8; signal deliveries after 0.22 and 0.18, and 1.4 and 1.5, against 0.31–0.33 and 2.4–2.7; timer jobs within 1.5–4.2 seconds at p95, against 1.0–1.5.
  - [ ] With 600 timer users, a signal delivery begins within 5 seconds at p95 while timer jobs are queued. Today it begins after 141–142 seconds. Not met, kept so by the user's decision: 31–35 seconds at the default share. Only a share of 4 met it, at 2.9 seconds, and timers then began 20–21 seconds late at the median. The machine was 93–96% busy, so the share chooses which class waits. The final build: 39 and 43 seconds, against 156–169 for the build before in the same series.
  - [ ] Added: with 600 timer users at least 7 of the 8 slots run a job on average over the first 250 seconds. Today 5.2–5.3 do, while 1,600 activity jobs are due. Not met: 5.7–5.8 at the default share and 5.9–6.0 without it, and 5.9–6.0 in the final build, against 4.8–5.0 for the build before in the same series. A round still takes about 22 ms on a machine this busy, and a slot stays empty while it runs.
  - [ ] Added: with 300 timer users a round takes at most 15 ms on average, against 29–30 ms, and a round sends as many round trips for eight jobs as for one. Partly met: a round sends one batch of reads, one batch of leases, the commit, and the read of the leased jobs, whatever it leases, but it took 15.5 and 18.1 ms on average at the default share and 17.3 and 22.8 ms without it. PostgreSQL's time for a round's statements was about 3 ms of it, as before the phase; the rest is the round trips and the wait between them on a machine 83% busy. The final build took 18.9 and 15.8 ms, against 33.5 for the build before in the same series, and 14.0 and 16.6 ms beside REST calls.
  - [x] Added: the ranking statement takes at most 2 ms with 30,000 due jobs over many instances, against 85–123 ms. On the open-task database, with 150,000 queued jobs and none due, no statement of an idle Worker averages over 5 ms, as phase 2 required. Met by the final build: 0.6–1.1 ms for control jobs and 1.0–1.9 ms for activity jobs in psql, in three timings of two runs each, except one timing of 4.0 ms; an idle Worker's statements averaged 0.12 ms at most, and all of them took 80 ms of PostgreSQL time in five minutes.
  - [x] Added: without a guaranteed share, a round chooses the same jobs in the same order as the round it replaces, over generated queues. The existing lease, fairness, per-instance, and share-job tests pass unchanged. Met: `LeaseRoundComparisonTests` agrees over three generated seeds of 60 rounds each and four queues built for the frontier's cases, compares the job and attempt rows as well as the order, and checks that its queues reach every case of the plan; `DurableJobRepositoryTests` and `SignalDeliveryShareTests` pass without a change.
  - [x] Added: with two Workers under the same load no job completes twice and every case completes. Met with 600 timer users: no job completed twice, none was left unfinished, no incident opened, and all 2,178 timer and 32 signal cases completed.
  - [x] Added: 8 purchase-request users alone complete as many requests per second as before the phase, within 3%, in three runs of each build in alternation. Met: 4.93, 4.95, and 5.06 per second against 4.98, 4.91, and 4.94, a mean 0.7% higher.
  - [x] Added: the deployment guide says how to size `MaxConcurrency`, `ActivityConcurrency`, and the new option from the Worker's own series, and [capacity planning](../deployment.md#capacity-planning) records the new figures. Met: [sizing the Worker's slots](../deployment.md#sizing-the-workers-slots) and [the Worker's job picking](../deployment.md#the-workers-job-picking).
- **Fewer statements for each transition** ([phase 5](#phase-5-fewer-statements-for-each-transition-effort-l-no-migration), planned and agreed on 2026-12-20; steps 1 and 2 implemented the same day, steps 3 and 4 on 2026-12-21, steps 5 and 6 on 2026-12-22). Its criteria are measured on a small database with one API, on the machine and by the method of the [phase 5 evidence](#phase-5-evidence-2026-12-20), which gives today's figures. The first is the outline's target, stated again; the others were added with the plan. The user agreed on 2026-12-20 that the phase goes as far as its plan. The figures are estimates from one trace and one set of runs, and the phase's results may revise them.
  - [ ] In the profile of 300 purchase requests at 8 users, one purchase request runs at most 700 statements by PostgreSQL's count. Today it runs 1,639, and about 62 savepoint statements that the count misses. The outline's 550 was set when a connection reset was one statement and left about 530 for everything else; a reset is seven statements since phase 1, and 700 leaves about 540.
  - [ ] Added: a plain purchase request by one user makes at most 350 round trips to the database, against 541, and takes one connection from the pool for each HTTP request, 23 against 133. A test pins both for each kind of request.
  - [ ] Added: 8 users complete at least 6.2 purchase requests a second, 15% above today's 5.41, 5.39, and 5.33, in three runs of each build in alternation.
  - [ ] Added: every transition writes what it writes today. A test replays recorded scenarios and compares the rows of every table an instance owns, their order within a table, the jobs and subscriptions, the captured lifecycle events, and the responses. The plan lists its scenarios.
  - [ ] Added: no skipped statement had work to do. The full suite and both browser suites pass with every skip still running its statement and failing when it changes a row.
  - [ ] Added: after a task action, the new versions of its task, token, and instance rows are written under the transaction's own id, so none of their old versions carries a multixact. Today 192 of 193 did. The three saves that go on after a duplicate still do.
  - [ ] Added: the neighbours hold. With 300 timer users and 8 signal users one Worker finishes as many jobs a second as before, within 3%, and no wait is longer. 132 users starting at once complete without a `53300` error and with a start request no slower at p95. No read probe on the open-task and the combined database is slower. Two APIs and two Workers complete every case with no deadlock and no job done twice.
  - [ ] Added: the deployment guide says that a request holds one connection and how to size the pool for it, and [capacity planning](../deployment.md#capacity-planning) records the new figures.
- **Smaller rows** (phase 6). Target: a completed purchase request adds at most 35 KB.
- **What retention keeps.** Not planned. Retention may remove about 22 of the combined database's 49 GB; the [phase 3 evidence](#phase-3-evidence-2026-12-11) lists what stays whatever the policy. Removing a finished instance entirely would need its own item.
- **Remaining evidence.** Scaling with PostgreSQL on its own server, a long run at half the saturation rate, the cause of the stalls, and data more varied than nine copies of one run.
- **A capture lookup that does not depend on statistics** ([plan](#webhook-capture-lookup-effort-s-one-migration)). Targets, with 100 active subscriptions and statistics taken while all of them were paused: 1,001 calls of the lookup take at most 150 ms in psql, against 952–1,011 ms, in a table that holds only those 100 subscriptions. The 1,000-child stop commit takes at most twice as long as without subscriptions, against 6.7 times. The lookup returns the same revision ids, in the same order, as today.
- Parallel delivery of one large broadcast stays with [EVENT-04G](event-04g-parallel-signal-delivery.md), and the webhook delivery targets were measured and met in [INT-02](int-02-webhook-verification-follow-ups.md), which is Done.

## Current state

Verified on 2026-11-26: none of this is implemented, and no fix below has been tried. The hosts measured were built at commit `a367ede`. The figures come from one Windows machine with 4 logical processors and 32 GB, with PostgreSQL 17 in Docker Desktop at its default configuration, the API and Worker as Release builds, and the load tool on the same machine. The tables of the runs are in [Capacity planning](../deployment.md#capacity-planning) and are not repeated here.

Checked again on 2026-12-07, at commit `9966d78`: still none of this is implemented.

- **What changed since the measured build.** [EVENT-04G](event-04g-parallel-signal-delivery.md) (`e1ffd38`) changed the Worker's job leasing, its wake-up and queue-statistics statements, and retention's busy check, and added two migrations. [INT-02](int-02-webhook-verification-follow-ups.md) changed no product code. So the figures under [The Worker](#the-worker) and the polling times describe the earlier build, and phase 1 measures them again before it compares.
- **Code facts read again, which still hold.** `gateway_executions` has only its partial indexes for active rows. The only index on a queued job's due time leads with the queue class and priority. Retention removes one instance in a batch and at most 20 batches for a category. `compose.yaml` sets no `shm_size`, and neither it nor the data source sets a pool size or statement preparation. `flowbit.lifecycle_event_targets` is defined only in `AddOutboundLifecycleWebhooks`.
- **Not checked.** Whether the three test databases still exist; Docker Desktop was not running.

The sections after the [phase 3 evidence](#phase-3-evidence-2026-12-11) describe the state before phase 1.

### Phase 1 results (2026-12-07)

Measured on the same machine, at commit `9966d78` for the baseline and with phase 1's changes on top of it for the rest. PostgreSQL 17 ran in Docker Desktop at its default configuration, with `--shm-size=1g` and `pg_stat_statements` loaded. The API and Worker were Release builds published to one folder on one disk, the API with `Maximum Pool Size=60`. The idle Compose stack shared the machine, as in the recorded runs. Every rate is the median of three 3-minute runs at 8 users, after a warm-up. The node-execution search was given custom plans last. The purchase, Worker, burst, and migration runs measured before that never run the search; the probes of the history and combined databases did, with generic plans, and it was no slower there than without preparation.

**What changed.**

- The migration `AddGatewayExecutionInstanceIndex` builds `IX_gateway_executions_InstanceId` concurrently, outside a transaction. EF had added no index for that foreign key, because the partial indexes for active rows start with `InstanceId`.
- `FlowbitConnectionDefaults` gives every pool built from `ConnectionStrings:Flowbit` automatic statement preparation (`Max Auto Prepare=200`, `Auto Prepare Min Usages=2`) and `-c jit=off`, unless the connection string sets them. The user decided on 2026-12-07 that the data source applies both, because no deployment puts a transaction-mode pooler in front of PostgreSQL.
- The node-execution search runs through `CustomPlanScope`, in a transaction with `SET LOCAL plan_cache_mode = force_custom_plan`; see the open-task database below. It was first a session setting with a reset afterwards, and became transaction-scoped on 2026-12-08 so that it holds behind a transaction-mode connection pooler.
- The API warns at startup when its connection string sets no `Maximum Pool Size`.
- The Compose stack gives PostgreSQL `shm_size: 1gb` and the API `Maximum Pool Size=60` (`FLOWBIT_API_DB_POOL_SIZE`). The getting-started commands set the pool size too.

**The history database.** The kept `lt_history` held the million completed requests and 32,625 requests parked at the manager's review. With the user's agreement, those 32,625 were cancelled through the API before these runs, so this history database has 1,007,560 completed and 32,625 cancelled requests and no open work.

| Build | Purchase requests per second | **Approve**, p50 / p95 |
| --- | --- | --- |
| Before phase 1 | 1.36, 1.38, 1.39 | 979 / 1,652 ms |
| Before, with the index built by hand | 3.61, 3.75, 3.73 | 352 / 443 ms |
| Before, with the index, preparation, and JIT off set in the connection strings | 4.85, 4.86, 4.97 | 284 / 362 ms |
| Phase 1 | 4.96, 4.72, 4.93 | 283 / 395 ms |

- Before phase 1, `pg_stat_user_tables` showed 18,300 full scans of `gateway_executions` reading 15.3 billion rows over the three runs, and its two reads were 95% of the database's execution time. With the index, no table an instance owns was read by a full scan. The only full scans left were of settings and definition tables of a few rows, tables that were empty, and `workflow_jobs`, which the load tool's own job report reads.
- A plain `CREATE INDEX` on the 2 million rows took 2.6 seconds while 8 users ran, and up to 6 sessions waited on its lock. `CREATE INDEX CONCURRENTLY` took 3.7 seconds, and no session waited.
- Probes on this database, prepared and not, without JIT and with it: a completed instance's detail took 19–30 ms, against 128–149 ms before; the instance search filtered by amount 4.5–4.8 s, as before. Its count statement took 3.55 seconds in `psql` with JIT on and with it off. Once, probed right after three purchase runs, that search passed the 30-second timeout and returned `500`; four later probes, one of them right after runs, took 4.5–4.8 seconds. The node-execution search over the last day now covered only that day's 83,000–147,000 visits, because the copies are older, so it cannot be compared with its `500` of 2026-11-26.

**The combined database.** After those runs, 16 users parked 30,000 requests at the manager's review on the history database with the phase 1 build, at 45.7 per second throughout; on 2026-11-26 parking slowed from 35 to about 20 per second. After `ANALYZE` of the task, instance, and token tables, the probes took, median of 10:

| Probe | With preparation | Without |
| --- | ---: | ---: |
| A manager's inbox, 300 tasks | 413 ms | 420 ms |
| An empty Finance inbox | 124 ms | 125 ms |
| Running instances, first page of 30,000 | 27 ms | 26 ms |
| Task management, first page of 30,000 | 3.3 s | 3.3 s |
| Active node executions | 322 ms | 323 ms |
| Instances filtered by amount | 4.6 s | 4.6 s |
| A completed instance's detail | 20–25 ms | 23–25 ms |

On 2026-11-26 a manager's inbox of 327 tasks took 57 seconds on such a database, task management 48, and running instances 6.3. This database differs from that one in its 32,625 cancelled requests and fresh statistics, and the 57-second plan was never captured, so phase 1 is not shown to have caused the difference. Phase 2 still targets these reads.

**A small database.** A fresh database, 400 warm-up requests, the phase 1 build:

| Connection settings | Purchase requests per second | **Approve**, p50 / p95 |
| --- | --- | --- |
| Preparation off (`Max Auto Prepare=0`) | 3.07, 3.27, 3.66 | 397 / 527 ms |
| `Max Auto Prepare=200;Auto Prepare Min Usages=2` (the default) | 4.52, 4.95, 4.94 | 279 / 342 ms |
| `Max Auto Prepare=200;Auto Prepare Min Usages=5` | 4.96, 4.95, 4.92 | 278 / 343 ms |
| The default, with custom plans forced for every statement | 4.07, 4.09, 4.10 | 324 / 406 ms |
| Phase 1 as it ships: the default, with custom plans forced for the node-execution search only, measured after the runs above | 4.87, 4.88, 4.87 | 280 / 350 ms |

- The values were chosen from this comparison. Preparation raised the rate by half; the minimum usage made no difference, so the default keeps 2, the value measured on the large databases, which also prepares a statement sooner on a quiet connection. The purchase path used 165 distinct statements, and the mixed run below 245 across the API and the Worker, so 200 a connection holds nearly all of what one host runs.
- Preparation costs server memory: after the mixed run a warm API connection held 16–18 MB, against 7.4 MB without preparation, about 10 MB more for each pooled connection.
- With preparation Npgsql resets a pooled connection with seven lighter statements instead of `DISCARD ALL`, so the database ran more, cheaper statements: about 2,200 per purchase request instead of 900, at about 5% of execution time. Phase 5's first step, one connection for each request scope, removes most of them.

**The open-task database.** The phase 1 build parked 150,000 requests at the manager's review with 16 users, at 52.9, 56.8, and 55.4 per second, then 50,000 at the budget check at 16.2 per second: 250,000 open tasks and 3.4 GB, as on 2026-11-26. The probes, median of 30:

| Probe | Preparation and generic plans | Preparation off | Preparation off, JIT on | Preparation, custom plans forced | Phase 1 |
| --- | ---: | ---: | ---: | ---: | ---: |
| A manager's inbox, 1,500 tasks | 1.55 s | 1.32 s | 3.72 s | 1.31 s | 1.35 s |
| The Finance pool, 50,000 tasks | 1.11 s | 1.06 s | 3.54 s | 1.07 s | 1.09 s |
| The Finance pool, by due date | 1.09 s | 1.06 s | 3.57 s | 1.07 s | 1.10 s |
| The Finance pool, page 100 | 1.09 s | 1.07 s | 3.37 s | 1.07 s | 1.08 s |
| The Finance pool, amount filter | 1.11 s | 1.26 s | 3.90 s | 1.25 s | 1.13 s |
| Task management, first page | 6.4 s | 6.4 s | 6.4 s | 6.4 s | 6.4 s |
| Active node executions | 464 ms | 458 ms | 512 ms | 459 ms | 460 ms |
| Node executions completed in the last day, 500,000 | 1.04 s | 606 ms | 637 ms | 608 ms | 612 ms |
| Running instances, first page of 200,000 | 34 ms | 34 ms | 46 ms | 33 ms | 33 ms |

- **JIT off holds.** With JIT on, every inbox took 3.4–3.9 seconds, against 1.06–1.32 without it, and no probe was faster with it.
- **Generic plans slowed two reads.** After five executions PostgreSQL may keep one generic plan for a prepared statement. A manager's inbox was then 17% slower than without preparation, and the node-execution search over the last day 72% slower. Forcing custom plans for every statement removed both, but on the small database it lowered the rate to 4.07, 4.09, and 4.10 purchase requests per second. Forcing them for the inbox and the search alone removed both too, but replanning the inbox added about 20 ms to each of the 9 inbox reads of a purchase request: in alternating runs on the small database the rate was 4.65, 4.63, 4.70 and then 4.37, 4.07, 4.04 with it, against 4.94, 4.78, 4.89 without it. The user decided on 2026-12-08 that only the node-execution search forces custom plans (`CustomPlanScope`), and that the inbox keeps its generic plan until phase 2 rewrites it. With that build a manager's inbox took 1.35 seconds, 2.5% slower than without preparation, against 17% in the first run with generic plans: how much a generic plan costs varies with the plan PostgreSQL settles on.
- **The inbox criterion is missed.** Without JIT the inboxes took 1.06–1.35 seconds, with preparation and without, so a manager's inbox and the Finance pool's amount filter stay above 1.2 seconds whatever the connection settings. On 2026-11-26 the same probes took 0.85–0.99 seconds with JIT off; the difference is not explained. Phase 2 restructures the inbox statement.

**132 users at once.** 8 purchase-request, 120 timer, and 4 signal users with `--ramp 0` for 3 minutes completed 434, 526, and 97 cases, with no failure, no operation error, and no `53300` in the API log. PostgreSQL saw at most 75 connections: the API's 60 and the Worker's. Requests waited for a pooled connection instead: the timer cases' start took 5 seconds at p95.

**The Worker.** 300 timer users and 8 signal users for 3 minutes, one Worker with the default 8 slots, two runs each. Times are how long after its due time a job began, p50 / p95:

| Measure | Preparation off | Phase 1 defaults |
| --- | --- | --- |
| Timer firings | 0.12 / 4.24 s and 0.10 / 3.00 s | 0.08 / 0.73 s and 0.06 / 0.32 s |
| Timer boundaries | 0.08 / 1.35 s and 0.06 / 1.27 s | 0.04 / 0.66 s and 0.03 / 0.22 s |
| Reminder script jobs | 7.54 / 12.69 s and 9.08 / 17.02 s | 0.80 / 7.12 s and 0.58 / 6.68 s |
| Signal deliveries | 6.95 / 12.69 s and 0.75 / 15.32 s | 0.29 / 2.80 s and 0.19 / 3.05 s |
| Signal cases per second | 0.24 and 0.34 | 1.06 and 1.17 |
| Reminders fired before their task closed | 1,802 of 1,962 and 1,736 of 1,992 | 2,010 of 2,010, twice |
| Jobs finished per second | 21.8 and 22.1 | 23.4 and 23.6 |

The script jobs' p95 of about 7 seconds is the activity backlog that phase 4 addresses: the Worker finished about 23 jobs a second, at its limit.

**Migrations while the hosts run.** With 8 users running, applying `AddGatewayExecutionInstanceIndex` down and up again, and adding a column to `workflow_instances`, failed nothing. Adding a column to `user_tasks` failed 8 task-management searches, which read `ut.*`, within 5 seconds: one for each pooled connection. Widening `user_tasks."NodeName"` failed 80 of 695 purchase requests within about 10 seconds. Each failure was `0A000: cached plan must not change result type`, and Npgsql prepared the statement again for the next call. The [deployment guide](../deployment.md#database-connections) and the upgrade rules say so.

**Tests.** The full suite passed on the final code: 6,669 tests, and so did the browser smoke suite (157) and the acceptance suite (193). New tests cover the defaults and their explicit overrides in both spellings, the Worker's pool rewrite, every pool `AddInfrastructure` builds, and, against PostgreSQL, sessions with `jit = off` across pooled reuse, preparation from the second use, the valid index after the migration, and `CustomPlanScope` running its read in one transaction, setting the plan mode back inside a caller's transaction, and keeping a failed read's own error. Every advisory lock Flowbit takes is transaction-scoped, so a connection's reset cannot release or keep one.

### Phase 2 evidence (2026-12-09)

Measured at commit `b69d7c8` on the same machine and databases as phase 1, with the API as a Release build at its default connection settings. No product code changed.

- **How the plans were captured.** PostgreSQL logged the plan of every statement over 40 ms, with its real parameters (`auto_explain` with `log_analyze`), while the load test's probes ran. Logging makes a statement a little slower than in the phase 1 tables.
- **How the prototypes ran.** In psql, inside transactions that were rolled back, so the databases keep no index or function from them. Each prototype returned the same total as the current statement: 1,500, 50,000, 0, and 250,000.
- **The databases.** The open-task database holds 250,000 active tasks, 200,000 running instances, and 150,000 queued jobs. The combined database holds 30,000 active tasks among 4.74 million, 1,016,989 completed instances, and 13.96 million node executions.

**What the slow statements read.**

| Statement | Database | Time | What it reads |
| --- | --- | ---: | --- |
| Inbox count, a manager with 1,500 tasks | Open-task | 0.75–0.94 s | Every active task: all 250,000 through `IX_user_tasks_InstanceId_Status`, which starts with the instance, so the whole index. It checks the roles of 200,000, joins 150,000 running instances, runs the delegation lookup 150,000 times, and only then applies the assignee, which keeps 1,500. |
| Inbox page, the same manager | Open-task | 0.80 s | The same again, then 50 rows. |
| Inbox count and page, the Finance pool of 50,000 | Open-task | 0.61 and 0.62 s | The same scan. 50,000 tasks pass. The delegation lookup runs 50,000 times, and ranking one item per actor sorts all 50,000, on disk in the page statement. |
| Inbox count, a manager with 300 tasks | Combined | 0.25 s | All 30,000 active tasks through `IX_user_tasks_Status_CreatedAt_Id`, then the assignee. |
| Task management count | Open-task | 6.5 s | About 6.2 s is the manager-role check on the definition's JSON. It runs once for each of the 250,000 tasks, because its condition also names the task's status. The joins take 0.36 s. |
| Task management count | Combined | 1.8 s | The same check, 60,000 times: 1.6 s. |
| Node-execution page, visits completed in 27 days that hold 1,249,076 | Combined | 9.1 s | It walks `IX_node_executions_UpdatedAt_Id` backward from the newest visit and discards every visit newer than the window. The count took 1.55 s. |
| Instance search by amount, count | Combined | 3.4 s, and 35.7 s with nothing cached | 334,697 instances match. The variable index finds them, but with 4 MB of `work_mem` the bitmap is lossy and 7.3 million rows are checked again. With 64 MB it took 1.8 s. |
| Worker wake-up | Open-task | 66 ms | Every job, 200,000 rows on 19,432 pages, for the earliest due time of the queued ones. |
| Queue statistics | Open-task | 80 ms | The same scan, for the jobs that are due. |

**Findings.**

- **The inbox cannot start from the actor.** Ownership is one `OR` over the assignee, claims, the definition's claim-bypass flows, and a delegation lookup that runs for each task, so no index on the assignee, the owner, or the roles can select the rows. Every inbox costs all open work, once for the count and once for the page.
- **The role index cannot serve the inbox.** `IX_user_tasks_Roles` holds the roles as stored, and the inbox compares them in lowercase.
- **Task management's time is one check.** It depends only on the definition and runs for each task.
- **A node-execution page is slow when its filter and its order disagree.** PostgreSQL walks the index of the order and expects matches spread evenly, but the visits of a time window lie together. The statistics were current. The further back the window, the longer the walk, which is the `500` of 2026-11-26.
- **The last-day probe measures nothing on a copied history.** The combined database's newest visit is of 2026-12-07, so the probe finds no row.
- **The Worker's two slow statements lack one index.** No index starts with the due time of queued jobs. Their other parts already use the lease index.
- **The 57 seconds could not be repeated.** The same count takes 0.25 s on today's combined database. That database has current statistics, 32,625 cancelled requests, and 30,000 newly parked ones, and the plan of 2026-11-26 was never captured. What holds is the first finding: with no path from the actor's own tasks, the cost is that of whichever plan PostgreSQL picks for all open work.
- **Running instances are fast without a change.** The first page took 29 ms on the combined database and 42 ms on the open-task database. The statement is the one that took 6.3 seconds on 2026-11-26; that plan was not captured either.
- **Claimed pool tasks cost extra, and no probe has one.** For each pool task that another user has claimed, the inbox parses the definition's flows to look for a claim-bypass flow. With 5,000 of the 50,000 Finance tasks claimed by another user, the count took about 60 ms longer. Listing the bypass nodes of all eight definitions once took 0.4 ms.

**Prototypes.**

| Prototype | Current statements | Prototype |
| --- | ---: | ---: |
| Inbox as one statement that selects the actor's candidates first: a manager with 1,500 tasks | 0.75 s and 0.80 s | 13–16 ms |
| The same: the Finance pool of 50,000, first page and page 100 | 0.61 s and 0.62 s | 350–375 ms |
| The same: an actor with no task, whose role no task has | 0.26 s | Under 1 ms |
| Task management count with the role check once for each definition | 6.5 s | 0.39 s |
| Worker wake-up, with an index on the due time of queued jobs | 66 ms | 0.09 ms |
| Queue statistics' due jobs, with the same index | 80 ms | 0.03 ms |
| Node-execution count and page from one filtered set, 1.25 million visits | 1.55 s and 9.1 s | 2.1 s |

- **Two indexes the inbox prototype needed.** A GIN index on the lowercased roles of active, unassigned tasks, and an index on active, unassigned tasks without roles. Neither exists yet.
- **Generic plans did as well as custom ones.** With `plan_cache_mode = force_generic_plan` the three inboxes took 352–358 ms, 13–14 ms, and under 1 ms.
- **Where the pool's gain comes from.** Adding only the candidate selection to the current two statements gave the manager 29 ms for each, but left the Finance pool at 0.56 and 0.59 s. The pool gains from one statement in place of two, a delegation lookup over the actor's own grants, and ranking only the tasks of one-per-actor executions.
- **A pool's time grows with the pool.** The Finance pool meets 500 ms with an exact total, at about 7 ms for each 1,000 pool tasks.
- **The Worker statements were not rewritten.** The index alone was enough.

### Phase 2 results (2026-12-09)

Measured on the same machine and databases as the [phase 2 evidence](#phase-2-evidence-2026-12-09), at commit `ac79d87` before and with phase 2's changes on top of it after. PostgreSQL 17 ran in Docker Desktop at its default configuration with `--shm-size=1g`. The API and Worker were Release builds published to one folder on one disk, the API with `Maximum Pool Size=60` and the default connection settings. Every probe is the median of 30, one request at a time, and every rate the median of three 3-minute runs at 8 users after a warm-up, all three listed.

**The test data.** With the user's agreement on 2026-12-09, the 150,000 queued timer jobs of the open-task database and the 30,000 of the combined database, due on 2026-12-10, moved one year later with their timer subscriptions, and both tables were vacuumed. The history database no longer exists on its own: phase 1 turned it into the combined database. For the claimed-pool criterion, a copy of the open-task database got 5,000 more requests parked at the budget check with the new `--park-at budget-claimed`, each claimed by one of ten Finance users the probes never act as. The purchase runs with inbox reads added about 4,500 completed requests to the open-task database over the day.

**What changed.**

- **The inbox** is one statement that returns the total and the page. Its first stage selects the actor's candidates through indexes: assigned to the actor, unassigned with one of the actor's roles (`IX_user_tasks_open_pool_roles`, a GIN index on `flowbit.lower_text_array("Roles")`), unassigned without roles (`IX_user_tasks_open_pool_no_roles`), or owned by a user who delegated to the actor. Today's whole `WHERE` then runs on the candidates unchanged. Five refinements came from the measurements: the selections are disjoint, so `UNION ALL` needs no de-duplication, which spilled to disk on a pool of 50,000; a filter on the instance or its business key narrows each selection, so the lookup every task action makes starts from that instance; the delegation lookup joins each delegator's newest grant, chosen once, instead of running for each task; only executions with one item per actor are ranked; and the page's variables and multi-instance counts are materialized, because a generic plan aggregated them again for each row of the page.
- **Task management** decides the manager-role check once for each definition version. With 2,008 versions holding 12 MB of JSON that stage takes 57 ms per statement, under the plan's 100 ms, so the role lists stay in the JSON.
- **Task management and task distribution** test a multi-instance item with `ut."MultiInstanceExecutionId" IS NULL` instead of `mie."Id" IS NULL` after the left join. The foreign key makes them equal, but PostgreSQL estimated the second from the execution table, as one row, and then joined all 250,000 open tasks to their instances one at a time: task management's count and page took 0.68–0.76 and 0.70 s in psql with the first change alone, and 0.39 and 0.06 s with this one. Task distribution's first page took 1.5–1.9 s in psql, over the plan's one second, so it changed too: 0.12–0.13 s for the count and 2 ms for the page.
- **The node-execution page** comes from the sorted set of all matches when there are at most 2,000,000, and from a walk of the order's index otherwise. `CustomPlanScope` stays around both statements.
- **The search limit.** `SearchReadScope` sets `statement_timeout` for the count and page of the inbox, task management, task distribution, the instance list, and the node-execution search; `WorkflowSearch:TimeoutSeconds` is 15 by default, from 1 to 25 and below the connection's command timeout; and a cancelled statement becomes `400` with the code `search_too_broad` and a warning that names the route and the limit.
- **The Worker's polling.** `IX_workflow_jobs_queued_due` serves the wake-up and the queue statistics. The lease statement for due queued jobs compares the due time with `(SELECT clock_timestamp())` instead of `clock_timestamp()`. That was not in the plan: PostgreSQL never bounds an index scan with `clock_timestamp()` itself, so the statement already read every queued control job (32 ms), and with the new index it chose to read all 150,000 of its entries, 332 ms with a generic plan and 607 ms with a custom one. Reading the clock once lets the index bound the scan: 0.07 ms.
- **Migrations.** `AddLowerTextArrayFunction`, `AddInboxPoolIndexes`, and `AddQueuedJobDueIndex`, the indexes built concurrently with the guard of phase 1. They took about 4 seconds on the open-task database and about 6 on the combined one, whose 4.7 million task rows the pool indexes read twice.
- **The load test.** An actor with no tasks among the probes, `--park-at budget-claimed`, `--probe-window` for the node-execution probe's window, and `--probe-only`.

**Reads.**

| Probe | Database | Before | After |
| --- | --- | ---: | ---: |
| A manager's inbox, 1,500 tasks | Open-task | 1,365 ms | 35–36 ms |
| The Finance pool, first page of 50,000 | Open-task | 1,142 ms | 360–363 ms |
| The Finance pool by due date | Open-task | 1,129 ms | 356–358 ms |
| The Finance pool, page 100 | Open-task | 1,109 ms | 361–362 ms |
| The Finance pool, amount filter, 7,567 | Open-task | 1,129 ms | 418–421 ms |
| An actor with no tasks | Open-task | 262 ms | 10 ms |
| The Finance inbox by business key | Open-task | 42 ms | 23 ms |
| Task management, first page | Open-task | 6.6 s | 0.39–0.57 s |
| Active node executions | Open-task | 484 ms | 385–390 ms |
| Node executions completed on 2026-12-07, 500,000 | Open-task | 613 ms | 573–587 ms |
| Running instances, first page | Open-task | 33 ms | 35–39 ms |
| A manager's inbox, 300 tasks | Combined | 451 ms | 22–30 ms |
| An empty Finance inbox | Combined | 140 ms | 7 ms |
| An actor with no tasks | Combined | 131 ms | 7 ms |
| The Finance inbox by business key | Combined | 13 ms | 53–54 ms |
| Task management, first page | Combined | 3.4 s | 0.25 s |
| Active node executions | Combined | 326 ms | 128 ms |
| Node executions completed 2026-09-04 to 10-01, 1,249,076 | Combined | `500` after 30 s | 2.51 s |
| Node executions completed 2026-07-15 to 08-11, 1,249,076 | Combined | `500` after 30 s | 2.48 s |
| Node executions completed 2026-02-15 to 03-14, 1,249,076 | Combined | `500` after 30 s | 2.49 s |
| Running instances, first page | Combined | 28 ms | 28 ms |
| Instances filtered by amount, 334,697 | Combined | 4.9 s | 4.6 s cached; `400` cold |
| A completed instance's detail | Combined | 20–25 ms | 19–23 ms |

A range is the medians of separate runs of the build. The inbox figures after are from the final build in alternating runs with preparation on; the node-execution windows used 5 repeats.

**Purchase requests.**

| Database | Build | Purchase requests per second | **Approve**, p50 | Inbox page, p50 / p95 |
| --- | --- | --- | --- | --- |
| Open-task, inbox before each action | Before | 0.61, 0.62, 0.59 | 141–155 ms | 2.28–2.38 / 4.22–4.30 s |
| Open-task, inbox before each action | After | 2.76, 2.80, 2.82 | 213–217 ms | 176–184 / 1,282–1,315 ms |
| Small, fresh | Before | 4.91, 4.85, 4.80 | 284–288 ms | |
| Small, fresh | After | 4.63, 4.73, 4.91 | 280–285 ms | |
| Small, fresh | After, without the search limit | 4.73, 4.50, 4.96 | 284–300 ms | |

On the open-task database the build before the last refinement, the materialized page values, ran 2.96, 2.96, and 2.91 purchase requests per second, on about 1,600 fewer completed requests. The small-database runs alternated the two builds on one database; the build without the limit was the final build with `SearchReadScope` skipped, made for this measurement only.

**The claimed pool.** On the copy with 5,000 of 55,000 Finance tasks claimed by other users, the Finance inbox, which then holds 50,000:

| Build | Claimed by others | Unclaimed |
| --- | --- | --- |
| Before | 1,239 ms | 884 ms |
| After, three pairs | 384.5, 378.5, 375.5 ms | 378.4, 380.8, 379.1 ms |

**The Worker, idle for five minutes** on the open-task database with 150,000 queued timer jobs, none due, from `pg_stat_statements`:

| Statement | Calls | Mean before | Mean after |
| --- | ---: | ---: | ---: |
| Wake-up (`GetNextWakeAtAsync`) | 57–59 | 27.4 ms | 0.028 ms |
| Queue statistics | 60 | 59.9 ms | 0.048 ms |
| Lease of due queued jobs | 114–118 | 32.1 ms | 0.020 ms |

All its statements together took 8.8 seconds of PostgreSQL time in the five minutes before, and about 0.06 after.

**Findings.**

- **An inbox costs the actor's own work.** A manager's 1,500 tasks take 35 ms, an actor with no task 10 ms. A pool still costs what it holds, about 7 ms for each 1,000 tasks: the Finance pool's 50,000 take 360 ms. With prepared statements every inbox probe is as fast or faster than without, now that the page's values are materialized: before that, a generic plan made a manager's inbox on the combined database 1–2 ms slower.
- **The business-key inbox on the combined database is slower.** 53 ms against 13: the business key is looked up once over all 1,079,614 instances, because no index starts with it, where the old statement started from the actor's roles and found no Finance task. On the open-task database the same probe went from 42 to 23 ms. Both are well inside a page load.
- **A cold cache now meets the limit.** On the combined database, right after the index builds and the node-execution scans, the instance search by amount took 16.9 seconds in psql and the API refused it with `search_too_broad` until its pages were back in memory; warm it took 4.6 seconds, and 1.7–2.1 seconds with 64 MB of `work_mem`. Before phase 2 such a search finished, slowly, until 30 seconds. The deployment guide gives the `work_mem` finding and how to size the limit.
- **Index maintenance.** The two partial `user_tasks` indexes hold only open pool tasks and the job index only queued jobs; on the small database, where every task and job passes through them, the purchase rate is in the table above.
- **Statement counts.** The inbox now runs one statement for its total and page instead of two, so an inbox request reads one statement fewer; `InboxVisibilityPostgresApiTests` and `UserDelegationTaskAccessApiTests` count it.

**Tests.** New: `InboxStatementComparisonTests`, `TaskManagementStatementComparisonTests`, and `NodeExecutionPageComparisonTests`, against copies of the replaced statements (`ReferenceTaskStatements`) in databases of their own; `SearchLimitTests` for each of the five reads, cancellation, the scope inside a caller's transaction, and the setting's validation; and `ReadsAtScaleMigrationTests` for the indexes, the function, an invalid index rebuilt, and `Down`. The full suite passed 6,687 of 6,690 tests on the final code. Two failures were statement counts in `UserTaskApiTests` that still expected the inbox's separate count; they now expect the one statement, and that class and the third one's class then passed (61 tests). The third failure was a Webhooks page test that timed out after 5 seconds early in the run and passes alone. The browser smoke suite passed all 157 scenarios. The acceptance suite passed 190 of 193; the three failures were automatic multi-instance scenarios, one after another, that passed alone and in a rerun of their class (15). Two of them read an instance whose positions had moved on while its variables had not: instance detail read variables and positions as separate statements, so a commit between the two reads gave that result. Phase 2 did not cause it; a separate change now reads detail and the list reads in one snapshot (see [snapshot reads](../../Flowbit/README.md#snapshot-reads)). The third lost its Blazor connection. In a real browser, My work, Task management, Distribution search, Instances, and Activity each showed the `search_too_broad` message with a 1-second limit while a lock held their table, at the desktop size and at 375×812 for My work, and loaded again once the lock ended, with no console errors.

### Phase 3 evidence (2026-12-11)

Measured at commit `79dd06a` on the combined database of phase 2: 1,016,989 completed, 32,625 cancelled, and 30,000 running requests in 49 GB, with PostgreSQL 17 in Docker Desktop and `--shm-size=1g`. No product code changed, and no API or Worker ran.

- **How it was measured.** Each statement is the code's own, run in psql with the values a 240-day policy gives. Each prototype ran in a transaction that was rolled back, so the database keeps nothing from them: it still holds the 100 instances that retention pruned on 2026-11-26 and no others.
- **The data.** A 240-day policy makes 201,464 finished requests old enough. They are the oldest copies, so their ids are the highest: 805,857 and above.

**Why one instance in a batch, and 20 batches in a run.** Read from [RetentionRepository.cs](../../Flowbit/src/Flowbit.Infrastructure/Repositories/RetentionRepository.cs) and [RetentionCleanupService.cs](../../Flowbit/src/Flowbit.Worker/RetentionCleanupService.cs):

| Limit | Where it comes from | What it protects |
| --- | --- | --- |
| One instance in a batch | `NextInstanceAsync` locks the next finished instance by id, and the batch reads up to `RetentionBatchSize` (250) rows of that one instance. The saved position is one instance id and one row id. | The instance's lock is needed: it makes the deletion and the pruned marker one step and keeps a reactivation out. The limit of one instance is not: it is only how the position is stored. |
| 20 batches or 30 seconds of database work for a category | `MaximumCategoryBatches` and the elapsed-time check in `ProcessCoreAsync`. | The other categories, which get their turn in the same run, and running work, by keeping retention small: at most 5,000 rows a category each hour. |
| One run an hour | `Finish` makes the next run due an hour after the last one ended, also when it ended at its budget. | Nothing more. |

What guards running work directly stays in the new design: before every batch the busy check (`IsRuntimeBusyAsync`) pauses retention when 100 jobs are runnable or one is 30 seconds late; a batch is one short transaction with a 5-second statement limit and a 500 ms lock limit; locked instances are skipped; the Worker waits `RetentionBatchDelayMilliseconds` (1 second) between batches; and retention has its own pool of two connections. The busy check reads the Worker's job queue only, so it does not see API requests.

**What today's statements do.**

| Statement | Situation | Time | What it reads |
| --- | --- | ---: | --- |
| Next instance, history | The start of a scan | 6.4 s; cancelled at retention's 5-second limit | The instances by id. The first 805,856 are too new, and 11.6 million of their history rows are merged on the way. |
| Next instance, history | A position among the old instances, as when the oldest have the lowest ids | 1.8 ms | One instance and one history row. |
| Next instance, variables | A position at an instance pruned on 2026-11-26 | Returns that instance again | Its 12 variable rows are current values, which stay protected. |
| Completed-jobs batch | At the saved position | 2.6 ms | 250 jobs. |
| Completed-jobs batch | Few jobs old enough, with a plan that walks the ids | 0.8 s for a million jobs | Every job. With the cutoff known to the planner it used the completion-time index: 0.6 ms. |
| Preview, history, 240 days | | 2.4 and 4.2 s, with a 5-second limit | History rows by id, until 10,001 belong to old instances. |
| Preview, history, 1 day | | 16 ms | The oldest rows have the lowest ids. |

**What a purchase request holds, and what the rules protect,** over the 2,000 requests that finished first:

| Table | Rows for one request | Protected |
| --- | ---: | --- |
| `instance_history` | 14.4 | None. |
| `sequence_flow_occurrences` | 11.6 | None. |
| `instance_variables` | 12.4 | 96.8%: the source rows of current values. |
| `node_executions` | 13.6 | 36.8%: 5.0 visits of each request wrote a current value. |

**Findings.**

- **With a 240-day policy, retention removes nothing on this database.** The first statement of a scan is cancelled, retention reports that it paused because the database is busy, and the next attempt is the same statement. On 2026-11-26 that statement finished inside the limit; why it was faster then is not known.
- **The order of the ids is not the main problem.** When the oldest instances have the lowest ids, a scan starts fast. But each later scan starts again at the lowest id and visits every finished instance that still has rows, one batch each. Protected rows never go, so for variable history that is every old instance. The 100 pruned instances still hold 1,200 variable rows and 629 node visits, and the statement returned the first of them again.
- **The second table of a category waits for the first.** Those 100 instances lost all their history rows and none of their 1,160 flow occurrences. `sequence_flow_occurrences` starts only when `instance_history` has finished its whole scan.
- **The job scan can walk rows that are too new.** Its limit counts matching jobs, so one statement reads every newer job when few are old enough. It took 0.8 s for a million jobs with a plan that did not know the cutoff, which is the plan PostgreSQL may keep for a prepared statement, and retention's pool prepares its statements since phase 1. No run has stalled on it; step 9 measures it again.
- **Retention can bound about half of the growth.** The rows that the history categories and completed jobs may remove take about 22 of the 49 GB, with their indexes: history 4.9, flow occurrences 3.8, node visits 12, completed jobs 1.5. About 27 GB stays whatever the policy: tasks 4.5 and their role policies 0.8, current values 4.1 and their source rows 4.5, flow summaries 3.3, the node visits that current values pin 7, tokens 1.1, gateway rows 0.8, and instances 0.7.
- **Some protection can end later.** A node visit is protected while a variable row or a shared-variable revision refers to it, and a variable-update audit row while a variable row does. Variable-history and shared-variable retention remove such rows, possibly after node activity has passed the instance. Today the next lap of the scan finds the released row. History rows, flow occurrences, and variable rows keep the protection they have: receipts are permanent, and a variable is written only while its instance runs. In this workflow no visit was protected only by a superseded value; a workflow that overwrites a variable in a loop has such visits.
- **A pruned instance moves to the top of the instance list.** Each batch sets the instance's `UpdatedAt`, as the tests of the first retention release expect, and the Instances page sorts by it, newest first. At 20 instances an hour nobody saw it.
- **Deletes are cheap to check.** Every foreign key that a delete checks has an index, and the capture trigger on `workflow_instances` fires only when the status changes, so marking an instance records no event.
- **The preview has two equal limits.** Its statement limit and the retention pool's client timeout are both 5 seconds, so a slow preview can fail in the client before PostgreSQL cancels it.

**Prototypes.** One batch as the [plan](#phase-3-retention-that-keeps-up-effort-m-one-migration) describes it: the next 5,000 instances in finish order through `IX_workflow_instances_FinishedAt_Id`, up to 250 of their rows with today's protection test, the instances' locks, the delete, and the marker.

| Table | Instances in a batch of 250 rows | Rows deleted | Statement time |
| --- | ---: | ---: | ---: |
| `instance_history` | 18 | 250 | 22–27 ms, and 3–16 ms more to clear call snapshots |
| `sequence_flow_occurrences` | 22 | 250 | 48 ms |
| `instance_variables` | 21 | 6 | 47 ms |
| `node_executions` | 19 | 158 | 62 ms |
| `instance_variable_updates`, which is empty | 5,000 passed | 0 | 13–20 ms |

- **Larger batches cost little more.** 1,000 rows took 27–47 ms and covered 70 to 87 instances.
- **The default pace is enough.** 100,000 requests hold 5.2 million rows in the four tables, which is 20,800 batches of 250: about 6 hours at one batch a second. The backlog of 201,464 requests is about 12 hours.
- **A preview in finish order answers fast.** Counting the instances older than the cutoff took 157 ms for 201,464. The first 10,001 rows of the oldest instances, with their protection, took 11 ms for history, 57 ms for node visits, and 201 ms for variables.

### Phase 3 results (2026-12-12)

Measured on 2026-12-11 and 12 on the kept combined database of the [phase 3 evidence](#phase-3-evidence-2026-12-11), as the user decided, at commit `4ee3f82` before and with phase 3's changes on top of it after. PostgreSQL 17 ran in Docker Desktop at its default configuration with `--shm-size=1g`. The API and Worker were Release builds published to one folder on D:, the API with `Maximum Pool Size=60`, the Worker at its default settings except where a line says otherwise. Each purchase rate is a run at 8 users after a warm-up.

**What changed.** As the [plan](#phase-3-retention-that-keeps-up-effort-m-one-migration) describes, with one addition: the preview answers at once for a table that has no rows. Walking a million finished instances to find no audit row took 2.96 seconds and answered only "at least 0". A review on 2026-12-12 found that the preview did not keep the counts so far as the plan says: when its time ran out in the middle of a table, that table showed 0, so a sparse table could answer "at least 0" after counting rows. Each table's counts now grow as its rows are read and are kept when the preview stops, and the preview's 3 seconds are measured with the repository's `TimeProvider`, so a test can run them out.

- **The scan.** The six tables of the four instance history categories are read in finish order from a saved position (`RetentionRepository.InstanceScan.cs`), several instances in a batch, with the revisit queue for locked instances and released rows.
- **The budget.** A category's turn ends after 30 seconds of database work, and a run that ends with a category at its turn makes the next run due at once. The Worker pauses the longer of `RetentionBatchDelayMilliseconds` and three times the batch's work.
- **The preview** reads in finish order from the positions, and jobs and incidents in age order, within 3 seconds, and reports a lower bound instead of `500`.
- **What an administrator sees.** `processedThrough` on each instance history policy, **History removed for instances finished before** on the Retention page, the notice and the startup message while history is kept forever, and "Continues in the next run".
- **Migration.** `AddRetentionScanPositions`: `retention_coordinator."ScanPositionsJson"` and `retention_revisits`. It took under a second on this database.

**Retention alone,** with the 240-day policy for the four categories, for 4 hours at the Worker's defaults. The positions count the instances each table has dealt with; a category has dealt with an instance once all its tables have.

| Category | Before, one hour | After, 4 hours | After, per day |
| --- | --- | ---: | ---: |
| Workflow history | Nothing; the first statement passed its 5-second limit and the category failed | 33,680 | about 202,000 |
| Variable history | Nothing; 20 batches read 240 protected rows | 78,911 | about 473,000 |
| Node activity | Nothing; 20 batches read 100 protected rows | 44,503 | about 267,000 |
| Administrative audits | Nothing | 201,464, all, in the first run | |

- **A turn.** 30 seconds of database work took 1,214 to 1,496 batches, 20–25 ms each, and 21–25 minutes with the 1-second pause. Workflow history removed 318,000–319,250 rows a turn, all its rows being removable: about 26 rows for each request, so about 12,000 requests a turn. Variable history read 374,000 rows a turn and removed 12,064 of them; the others are the source rows of current values.
- **A cycle.** The first run gave each category its turn in 2 hours, completed jobs included, which removed more than 282,000 jobs in its first turn. Once completed jobs had no backlog, a run took about 80 minutes. Every run ended with a category at its turn, so the next began at once.
- **Calm.** Neither the busy check nor a failure paused a batch in 4 hours alone or in 4½ hours beside the purchase load: the Worker logged no pause and no warning.

**Retention beside the purchase load.** Three pairs of 30-minute runs, the policy set before each run with retention and taken away before each run without; then, after `user_tasks` was vacuumed by hand (see the findings), a run without, a run with retention during an autovacuum of `node_executions`, and a run without.

| Run | Retention | Purchase requests per second | **Approve**, p50 | Inbox page, p50 | Instances that retention first pruned |
| --- | --- | ---: | ---: | ---: | ---: |
| 1 | Working | 4.90 | 283 ms | 33 ms | 8,526 |
| 2 | Off | 4.85 | 277 ms | 47 ms | |
| 3 | Working | 4.65 | 277 ms | 62 ms | 6,887 |
| 4 | Off | 4.49 | 271 ms | 80 ms | |
| 5 | Working | 4.30 | 274 ms | 89 ms | 7,895 |
| 6 | Off | 3.92 | 276 ms | 121 ms | |
| 7 | Off, after the vacuum of `user_tasks` | 4.84 | 276 ms | 33 ms | |
| 8 | Working, with the autovacuum of `node_executions` | 4.54 | 288 ms | 52 ms | 8,695 |
| 9 | Off | 4.50 | 276 ms | 70 ms | |

- **What retention costs the load.** Each run with retention against the mean of the runs on either side: −0.4% (run 3), +2.3% (run 5), and −2.8% during the autovacuum (run 8). Run 1 has a later neighbor only and ran 1.0% faster. No session waited on a lock for more than a moment in any run (at most one, averaging 0.0), and there was no deadlock or rollback.
- **The autovacuum.** For run 8 the table's `autovacuum_vacuum_scale_factor` was lowered to 0.01, because at the default 0.2 it starts after about 2.8 million dead rows, a day of retention at this rate. It began 30 seconds into the run and took 8 minutes 40 seconds: 1,684,157 dead rows, 527,590 heap blocks (4.1 GB), and one pass over the 22 indexes, which took 6 minutes of it. The setting was reset afterwards.
- **The rate falls run by run, with retention and without,** because of `user_tasks`, not retention: see the findings.

**Previews.** Every category at 240 days, 1 day, and 36,500 days, through the API:

| Category | Before, 240 days | After, 240 days | After, 1 day | After, 36,500 days |
| --- | --- | --- | --- | --- |
| Workflow history | `500` after 5.0 s | 0.76 s, at least 10,000 eligible in each table | 0.11 s, lower bound | 0.02 s, none |
| Variable history | `500` after 5.0 s | 0.07 s, at least 324 eligible and 9,676 protected | 0.04 s, lower bound | 0.01 s, none |
| Node activity | `500` after 5.0 s | 0.06 s, at least 6,323 eligible and 3,677 protected | 0.05 s, lower bound | 0.01 s, none |
| Administrative audits | 0.02 s, none | 2.96 s, lower bound of 0; 0.013 s and exact with the empty-table check | 2.96 s, lower bound of 0 | 0.01 s, none |
| Completed jobs | 0.58 s, lower bound | 0.06 s, lower bound | 0.03 s, lower bound | 0.02 s, none |
| The other five | 0.01–0.04 s | 0.01–0.04 s | 0.01–0.04 s | 0.01–0.04 s |

The "after" columns are from before the backlog was cleared, with no saved positions for the instance tables. The administrative audits row with the empty-table check was measured after the backlog, with that category's positions taken away for the measurement and put back.

After the backlog was cleared, every category answered within 0.01–0.09 s at each period. At 240 days every count was an exact zero, since nothing new was old enough; at 1 day workflow history, variable history, node activity, and completed jobs reported a lower bound from the instances after the positions; administrative audits answered exactly. In the Retention page, a preview of each of the ten categories showed the same counts.

**A run with nothing new.** Once the backlog was cleared, a requested run followed the same rules as a scheduled one: 9 batches over the ten categories, of which retention counted 42 ms of database work, and 9.3 seconds with the pauses. Every statement PostgreSQL ran during it, the Worker's polling and busy check included, took 30 ms in all, from `pg_stat_statements` reset just before the run.

**Clearing the backlog faster.** To reach the state after the backlog, the Worker ran with `RetentionBatchDelayMilliseconds` at 100 for its last part. Workflow history then cleared about 115,000 requests an hour, against 8,400 at the default, while the full suite and both browser suites ran beside it; the last of the 201,464 requests was pruned at 00:00 UTC on 2026-12-12.

**The completed-jobs scan at its tail** keeps its id order, because no statement of it took a second. On the open-task database, where all 205,177 jobs are too new for a 30-day policy, the batch statement took 0.4 ms with a custom plan, which uses `IX_workflow_jobs_CompletedAt_Id`, and 118–180 ms with a generic plan, which walks every id. On this database its 3,478 calls during the measurements took 1.3 ms on average and 422 ms at most.

**Findings.**

- **Retention now keeps up with this workflow.** At the defaults it removes the history of about 200,000 purchase requests a day for each category, more than the 60,000 a day that one Worker and one API completed in the [recorded runs](../deployment.md#capacity-planning). The slowest category is workflow history, whose rows all go; variable history reads twice as many instances a turn, because most of its rows stay and need no delete.
- **The pause rule leaves the database alone.** A batch's work was 20–25 ms, so the 1-second delay set the pace and three times the work never did. A deployment that needs retention faster can lower `RetentionBatchDelayMilliseconds`; at 100 ms it ran about 14 times as fast here.
- **Inboxes slow down as open-pool entries die, until `user_tasks` is vacuumed.** Phase 2's `IX_user_tasks_open_pool_roles` holds an entry for every task that entered a role pool, and an entry stays after the task leaves the pool until a vacuum removes it. After about 50,000 purchase requests in 3 hours, the Finance pool held no task but its index returned 104,054 entries, and counting it read 12,525 table blocks in 45 ms; after `VACUUM user_tasks`, which took 26 seconds, 0.09 ms. Autovacuum starts on `user_tasks` only after about a million dead rows, 20% of its 5 million. The inbox page went from 33 to 121 ms at the median and the purchase rate from 4.90 to 3.92 over those runs, and both returned at once after the vacuum. Phase 2's measurements were too short to see it. It is not part of phase 3; a migration after it has autovacuum vacuum the table sooner, see [vacuuming `user_tasks`](#vacuuming-user_tasks-2026-12-12).
- **Autovacuum of `node_executions` is affordable.** Its first run after a day of retention takes about 9 minutes and cost the purchase load about 3%.
- **The first cycle is long when every category has a backlog.** Each category waits for the others' turns: 2 hours here. That is a quarter of each category's time, which is still enough.

**Tests.** New: `RetentionRulesComparisonTests` (what retention leaves against a fixpoint of the rules, with batch sizes 1, 7, and 250, over generated instances that finish in reverse, shuffled, and equal order), `RetentionScanTests` (positions, changed periods, the revisit queue, turns, the preview's lower bounds and age order), and `RetentionScanMigrationTests`. The existing repository, concurrency, Worker, API, and page tests were rewritten for positions, turns, and the pause rule where they named the old budget. The 96 retention tests pass. The full suite passed 6,724 of 6,725 tests; the failure was `DatabaseSchemaTests`, which counts the mapped tables and now expects `retention_revisits`, and its class then passed (11 tests). The browser smoke suite passed all 157 scenarios and the acceptance suite all 193, both while retention cleared the backlog on the load database beside them. In a real browser, at 1440×900, the pane's 1024×768, and 375×812, the Retention page showed the position line on the four instance history policies, "Continues in the next run" with its message, a preview of each of the ten categories, and the notice while all five history categories kept forever and not while a period was set; nothing overflowed the width at 375, and the console had no error or warning.

The review added two tests to `RetentionScanTests`. `PreviewKeepsTheCountsOfTheTableItWasReadingWhenItsTimeRunsOut` runs the preview with a clock that moves 800 ms at each reading, so it stops after counting the first 500 of 600 instances, and expects those 500 rows. `PreviewSamplesResolvedIncidentsOldestFirstThroughTheirAgeIndex` covers the incidents half of the plan's age-order case: no resolved incident is protected, so the counts cannot show the order, and the test explains the sample's statement instead, which must read `IX_workflow_incidents_ResolvedAt_Id` with no sort. Each test failed with its fix reverted. The 98 retention tests pass. The comparison test does not generate call snapshots or automatic-body payloads as the plan lists; `RetentionRepositoryTests` covers both through the same batch code.

### Vacuuming `user_tasks` (2026-12-12)

Measured on 2026-12-12 on the same database, machine, and PostgreSQL configuration as the [phase 3 results](#phase-3-results-2026-12-12), with phase 3's changes and this migration, after the user asked for the proposed answer to the [open question](#open-questions).

**What changed.** The migration `LowerUserTaskVacuumThreshold` sets `autovacuum_vacuum_scale_factor` to 0.01 on `user_tasks`, so autovacuum vacuums the table once its dead rows reach 50 plus 1% of its rows instead of 20%. The model declares it with `HasStorageParameter`. The migration sets nothing when the table already has a scale factor of its own, and its Down resets only the value it set. It changes no column, and its `SHARE UPDATE EXCLUSIVE` lock blocks no transition.

**The upgrade.** When the migration ran at 07:09 UTC, the table held 5.09 million tasks and 189,917 dead rows from the 1½ hours of purchase runs since it was last vacuumed. Counting the empty Finance pool read 49,978 index entries and 9,729 table blocks in 348 ms (with a cold cache). Autovacuum began on the table about a minute after the migration and took 42.5 seconds; it read about 4 GB, most of it the 3.5 GB of the table's 20 indexes. The same count then read no entry, in 0.09 ms.

**Six 30-minute purchase runs** at 8 users after a 60-second warm-up, without history retention, as phase 3's runs without retention were.

| Run | Purchase requests per second | **Approve**, p50 | Inbox page, p50 | Inbox page, p95 |
| --- | ---: | ---: | ---: | ---: |
| 1 | 4.94 | 284 ms | 28.9 ms | 51 ms |
| 2 | 4.96 | 284 ms | 28.2 ms | 50 ms |
| 3 | 4.97 | 284 ms | 27.9 ms | 49 ms |
| 4 | 4.76 | 292 ms | 29.5 ms | 53 ms |
| 5 | 4.85 | 286 ms | 27.3 ms | 50 ms |
| 6 | 4.96 | 283 ms | 26.9 ms | 48 ms |

- **No drift.** Over 3 hours the rate stayed between 4.76 and 4.97 per second and the inbox page at 27–29.5 ms at the median, with no trend. Without the setting, phase 3's runs 1 to 6 went from 4.90 to 3.92 per second and from 33 to 121 ms in the same 3 hours, and its runs 7 to 9, after a vacuum by hand, from 4.84 to 4.50 and from 33 to 70 ms in 1½ hours.
- **Autovacuum every 25 minutes.** Dead rows grew by about 2,300 a minute. Autovacuum ran seven times during the runs, each time at 51,000–56,000 dead rows, for 29–62 seconds, reading about 3.7 GB, mostly indexes, because PostgreSQL's cache here is 128 MB.
- **Between vacuums,** counted every 5 minutes, the empty Finance pool held 414–14,706 dead entries (median 6,907), and counting them took 1.4–44 ms (median 18 ms), against 104,054 entries after phase 3's 3 hours.
- **What a vacuum costs.** Each one lowered the rate in about one 15-second interval of its run, to 4.6–4.8 per second from about 5.0. Run 4 was slower for 9 minutes, at 3.9–4.7 per second: the slowdown began 40 seconds before that run's autovacuum, which took 62 seconds, and lasted 7 minutes after it. PostgreSQL's log showed only its 5-minute checkpoints, as in the other runs, and the cause was not found. No session waited on a lock for more than a moment, and there was no deadlock or rollback.
- **Larger tables.** The scale factor grows with the table: on 50 million tasks, 1% waits for 500,000 dead rows. Such a deployment can lower the scale factor, or set it to 0 with a fixed `autovacuum_vacuum_threshold`; the [deployment guide](../deployment.md#reads-at-scale) says so, and the migration keeps a value it finds.

**Tests.** New: `UserTaskVacuumMigrationTests`, on a database of its own. A fresh database gets the scale factor. A value of the deployment's own stays through Up and Down, together with another option beside it. Without one, Up adds the scale factor beside the other option and Down takes away only the scale factor. The schema and phase 3 migration tests pass beside it (13 tests), and the full suite passed all 6,726 tests. No page changed, so the browser suites were not run.

### Phase 4 evidence (2026-12-18)

Measured at commit `44cdcab`, the build with phases 1 to 3, on a new database, `perf_p4`, in the same PostgreSQL 17 container as before (Docker Desktop, `--shm-size=1g`). One API with a pool of 60, one Worker at its defaults (8 slots, 6 of them for activity jobs), and the load tool ran on the same machine with 4 processors. No product code changed.

- **How it was measured.** 300 and 600 timer users with 8 signal users, 3 minutes of new work, two runs each after a warm-up. Beside the load tool's report, each run took the Worker's `/metrics` before and after, `pg_stat_statements` reset before it, the processor time of each process, and one sample a second of the due and the running jobs of each queue class.
- **Words.** A *round* is one pass of the dispatcher's leasing (`LeaseRunnableAsync`): it finds due jobs and leases them, and the dispatcher runs one round at a time. *Control* jobs are timer firings and other short engine steps. *Activity* jobs are script tasks, service tasks, and signal deliveries.

**The runs.** Times are how long after its due time a job began, p50 / p95. The samples cover the first 250 seconds of each run.

| Measure | 300 timer users | 600 timer users |
| --- | --- | --- |
| Jobs leased per second | 23.5 and 23.5 | 32.6 and 32.9 |
| Timer boundary jobs | 0.03 / 0.54 s and 0.03 / 0.28 s | 0.42 / 4.68 s and 0.46 / 3.29 s |
| Intermediate timer jobs | 0.05 / 0.67 s and 0.05 / 0.32 s | 0.83 / 5.06 s and 0.71 / 7.90 s |
| Reminder script jobs | 0.74 / 6.53 s and 0.47 / 6.64 s | 123 / 158 s and 115 / 149 s |
| Signal deliveries | 0.20 / 2.68 s and 0.17 / 2.51 s | 0.85 / 142 s and 0.42 / 141 s |
| Signal cases per second | 1.14 and 1.16 | 0.10 and 0.11 |
| Reminders fired before their task closed | 2,007 of 2,007, twice | 309 of 3,906 and 317 of 3,918 |
| A job ran for, median | 150–157 ms, and 190–193 ms for signal deliveries | 101–158 ms |
| Rounds per second | 23.2 and 23.6 | 22.0 and 21.6 |
| A round took, mean | 30.1 and 29.4 ms | 39.9 and 40.9 ms |
| Share of the time the dispatcher spent inside a round | 70% and 69% | 88% and 88% |
| Jobs leased in a round, mean | 1.01 and 0.99 | 1.49 and 1.52 |
| Jobs running, mean of the samples, of 8 slots | 3.7 and 3.8 | 5.2 and 5.3 |
| Samples with all 8 slots running | 3% and 8% | 11% and 11% |
| Due control jobs, mean and most | 1.3 and 1.1; 21 and 17 | 32 and 26; 278 and 327 |
| Due activity jobs, mean and most | 13 and 13; 135 and 134 | 1,618 and 1,533; 3,062 and 2,883 |
| Samples with an activity job due | 58% and 54% | 94% and 94% |
| Of those, with a free slot that an activity job may use | 92% and 85% | 88% and 86% |
| Of those, with no activity job running | 22% and 19% | 63% and 60% |
| Machine busy, of its 4 processors | 83% and 82% | 92% and 93% |
| PostgreSQL / Worker / API / Docker's network backend, in processors | 1.05 / 0.51 / 0.43 / 0.36 and 1.07 / 0.51 / 0.44 / 0.36 | 1.38 / 0.64 / 0.43 / 0.42 and 1.41 / 0.65 / 0.44 / 0.42 |

**How the ranking statement grows.** Each round ranks the due queued jobs of a class by fairness key. This is the code's statement in psql, over generated due jobs in a transaction that was rolled back. The activity statement also checks each job's instance against `MaxPerInstance`.

| Due jobs of the class | Control | Activity |
| ---: | --- | --- |
| 100 | 0.4–0.6 ms | 0.4–0.5 ms |
| 1,000 | 2.2–2.4 ms | 2.6–4.2 ms |
| 3,000 | 7.5–9.5 ms | 9.0–16.3 ms |
| 10,000 | 27–29 ms | 36–37 ms |
| 30,000 | 85–98 ms | 105–123 ms |

**Findings.**

- **The Worker is not short of slots.** With 600 timer users about 1,600 activity jobs and 30 control jobs were due on average, and still only 5.2 of the 8 slots ran a job. All 8 ran in 11% of the samples. With 300 users 3.7 slots ran a job.
- **Its lease loop is the limit.** The dispatcher runs one round at a time, and a finished job's slot stays empty until the next round ends. A round took 30–40 ms and a job about 150 ms, so the jobs that finish during one round free about 1.5 slots for the next, which is what a round leased. With 600 users the dispatcher was inside a round 88% of the time: about 22 rounds a second is what the loop can do at that cost.
- **A round is about eleven round trips for one job.** From the code, it sends one after another:
  - the check for exhausted leases;
  - three ranking statements for control jobs (recovered results, expired leases, queued jobs), and three for activity jobs when a slot is left;
  - for each job a lease update and an attempt insert, and before them, for an activity job with an instance, an advisory lock and a count;
  - the commit, and the read of the leased jobs.

  A round trip from this host to the container took 0.76 ms at the median on the idle stack (`--ping`), and several times that under load. PostgreSQL's own time for a round's statements was about 3 of the 30 ms with 300 users and 9 of the 40 ms with 600.
- **The ranking statement reads every due job of its class.** Its time grows with the queue, as the table shows. With 600 users it averaged 4.4 and 4.8 ms, took up to 155 ms, and was the most expensive statement in the database, at 12.8% and 14.4% of execution time. With 300 users it averaged 0.58 and 0.34 ms. A backlog therefore slows the loop that has to clear it.
- **Control jobs take every free slot first.** With 600 users no activity job was running in 60–63% of the samples in which one was due, and script jobs waited two minutes while timer jobs waited under a second at the median. With 300 users activity jobs waited only while a wave of timers was due. In one 10-second wave 2 to 21 control jobs were due, 4 to 7 ran, no activity job ran, and the due activity jobs grew from 6 to 91.
- **At light load most rounds find nothing.** Every enqueue notifies the Workers, also for a job that is due later, and a waiting dispatcher answers each notification with a round. In the warm-up, with 60 timer users and 4 signal users, the Worker ran 1,534 rounds for 559 jobs. Under load a round is usually running when a notification arrives: with 600 users 662 of 6,514 rounds leased nothing. This costs statements at light load, not capacity under load.
- **Two Workers reach for the same jobs.** From the code, not measured: a ranking statement chooses its candidates first and locks them afterwards with `SKIP LOCKED`, so a second Worker whose round overlaps gets none of those candidates, not the next ones. It may be one reason why two Workers on one machine were no faster.

**Prototype: a ranking statement that reads a frontier.** It reads the first 64 due jobs in queue order through the existing index `IX_workflow_jobs_runnable_class_priority_due`, one priority at a time, so that it never passes a job that is not due. It ranks those 64 by fairness key. Only when they hold fewer keys than the round asked for, and more due jobs exist, does it rank all due jobs as today, in the same statement. The answer is the same because the first job in queue order is also the first job of its own key: walking the queue in order and keeping the first job of each new key gives the keys that ranking everything gives, in the same order.

Both statements ran in psql without their row locks, at the same clock value, with JIT off as in the Worker's sessions. The queues were generated in transactions that were rolled back, except on the open-task database of phase 2, which was only read.

| Queue | Today's statement | With a frontier |
| --- | --- | --- |
| 100 due of 150 queued, 100 instances | 0.41–0.52 ms | 0.38–0.48 ms |
| 10,000 due of 15,000 queued | 26.6–29.7 ms | 0.40–0.66 ms |
| 30,000 due of 45,000 queued, control | 79–86 ms | 0.37–0.78 ms |
| The same, activity | 89–97 ms | 0.74–1.13 ms |
| The same, control, over three priorities | 78–81 ms | 0.54–0.90 ms |
| 30,000 due over 26 instances | 63–68 ms | 0.37–0.68 ms |
| 5,000 due jobs of one instance ahead of 3 other instances | 5.9–6.9 ms | 6.0–6.3 ms |
| 300 due jobs of one instance ahead of 2,000, activity | 6.0–6.7 ms | 6.7–7.7 ms |
| Open-task database: 150,000 queued, none due | 0.17–0.22 ms | 0.26–0.37 ms |
| The same database with the clock set after their due time: 150,000 due | 481–506 ms | 0.49–0.78 ms |

- **The same jobs.** In these queues and three smaller ones, thirteen in all, both statements returned the same job ids in the same order.
- **A first version failed on the open-task database.** It read the frontier with one `ORDER BY` over all priorities, and with none of 150,000 queued jobs due it read every entry of the class in the index, 963 pages in about 5 ms, where today's statement reads 3 pages. Reading one priority at a time gives the index a bound on the due time. Flowbit creates every job with priority 0, so that is one probe.
- **One busy instance costs what it costs today.** When more due jobs of one instance stand at the head of the queue than the frontier holds, the statement ranks all due jobs, in the time today's statement takes.

### Phase 4 results (2026-12-18)

Measured on 2026-12-18 on `perf_p4`, on the machine, in the container, and by the method of the [phase 4 evidence](#phase-4-evidence-2026-12-18), whose runs are the figures before. The build after is commit `44cdcab` with phase 4's changes, published to the same disk as the build before. One API with a pool of 60, and one Worker at its defaults, 8 slots of which 6 may run activity jobs, with the guaranteed share that each column names. Each run had 300 or 600 timer users and 8 signal users for 3 minutes of new work, after a warm-up; the samples cover its first 250 seconds. The share at 3, the default, and at 0 ran twice each, at 2 and 4 once.

**What changed.** As the [plan](#phase-4-the-workers-job-picking-effort-m-no-migration) describes. A review before the measurements changed two details. The round reads every answer of its lease batch and matches it to its job by id, so a lease that another round took in the meantime cannot shift the answers of the others; a new test holds that case. The activity candidates also allow for keys that the round's first pass looked at and left out because of the share-job allowance. The runs of the neighbours below then asked for three more changes, none of them a migration:

- **The busy instances once.** The ranking statement checked each candidate's instance against `MaxPerInstance` with a subquery that rescanned every running activity job, about 70 times a round. With REST calls that answered after a second, the statement averaged 5.7 and 30.9 ms against 1.5 and 2.3 ms before the phase, and in the second run the Worker fell behind. It now finds the instances at the limit once per statement.
- **Sorting turned off for that statement.** At 30,000 due jobs it took 28–40 ms, not under 2: the queue's partial indexes kept the pages of past backlogs (38 jobs over 2,147 pages), and with the statistics of a small queue PostgreSQL read every queued job of both classes through another index and sorted them. The round now runs the statement with `enable_sort` off, set for that statement only.
- **Job state saved without a savepoint.** The round's checks for exhausted and expired leases slowed through the day in both builds, because every job that left `running` left an index entry that no scan could mark dead; see [open questions](#open-questions). The five changes of a job's state now save in the transaction that locked the job, without EF's automatic savepoint.

**600 timer users.** Times are how long after its due time a job began, p50 / p95, in seconds.

| Measure | Before | Share 0 | Share 2 | Share 3, the default | Share 4 |
| --- | --- | --- | --- | --- | --- |
| Jobs leased per second | 32.6 and 32.9 | 35.5 and 35.1 | 33.4 | 31.9 and 32.3 | 27.1 |
| Intermediate timer jobs | 0.83 / 5.1 and 0.71 / 7.9 | 0.36 / 4.9 and 0.42 / 5.0 | 5.1 / 9.7 | 7.6 / 11.4 and 7.9 / 11.8 | 21 / 28 |
| Timer boundary jobs | 0.42 / 4.7 and 0.46 / 3.3 | 0.18 / 3.1 and 0.20 / 3.1 | 4.9 / 9.5 | 7.7 / 12.8 and 7.9 / 14.2 | 20 / 26 |
| Reminder script jobs | 123 / 158 and 115 / 149 | 102 / 134 and 102 / 136 | 62 / 97 | 23 / 38 and 24 / 38 | 0.82 / 3.8 |
| Signal deliveries | 0.85 / 142 and 0.42 / 141 | 0.36 / 139 and 0.28 / 139 | 0.55 / 77 | 2.4 / 35 and 1.8 / 31 | 0.73 / 2.9 |
| Reminders fired before their task closed | 309 of 3,906 and 317 of 3,918 | 349 of 3,930 and 338 of 3,918 | 552 of 3,561 | 1,632 of 3,366 and 1,607 of 3,378 | 2,211 of 2,916 |
| A round took, mean | 39.9 and 40.9 ms | 26.6 and 22.6 ms | 30.2 ms | 25.7 and 28.6 ms | 37.7 ms |
| Share of the time the dispatcher spent inside a round | 88% and 88% | 82% and 77% | 82% | 70% and 74% | 73% |
| Jobs leased in a round, mean | 1.49 and 1.52 | 1.16 and 1.03 | 1.23 | 1.17 and 1.25 | 1.39 |
| Jobs running of the 8 slots, mean: control + activity | 4.1 + 1.1 and 4.0 + 1.3 | 4.3 + 1.6 and 4.4 + 1.6 | 3.5 + 2.2 | 3.3 + 2.6 and 3.2 + 2.5 | 2.7 + 2.6 |
| Samples with all 8 slots running | 11% and 11% | 18% and 19% | 13% | 22% and 22% | 21% |
| Due control jobs, mean and most | 32 and 26; 278 and 327 | 19 and 20; 293 and 295 | 105; 366 | 143 and 151; 379 and 367 | 256; 445 |
| Due activity jobs, mean and most | 1,618 and 1,533; 3,062 and 2,883 | 1,416 and 1,415; 2,681 and 2,715 | 794; 1,738 | 262 and 264; 644 and 662 | 12; 77 |
| Samples with an activity job due and none running | 63% and 60% | 54% and 55% | 3% | 0% and 0% | 3% |
| Machine busy, of its 4 processors | 92% and 93% | 96% and 94% | 95% | 93% and 95% | 91% |

**300 timer users.**

| Measure | Before | Share 0 | Share 2 | Share 3, the default | Share 4 |
| --- | --- | --- | --- | --- | --- |
| Jobs leased per second | 23.5 and 23.5 | 23.4 and 24.0 | 23.9 | 23.2 and 24.3 | 24.1 |
| Intermediate timer jobs, p95 | 0.67 and 0.32 | 2.14 and 0.58 | 0.97 | 4.38 and 2.90 | 4.24 |
| Timer boundary jobs, p95 | 0.54 and 0.28 | 0.70 and 0.21 | 0.66 | 2.18 and 1.02 | 1.66 |
| Reminder script jobs | 0.74 / 6.5 and 0.47 / 6.6 | 0.60 / 14.7 and 0.17 / 5.3 | 0.44 / 3.5 | 0.44 / 3.2 and 0.26 / 1.6 | 0.32 / 2.0 |
| Signal deliveries | 0.20 / 2.7 and 0.17 / 2.5 | 0.11 / 1.8 and 0.07 / 1.7 | 0.15 / 2.0 | 0.28 / 1.8 and 0.12 / 1.2 | 0.28 / 1.1 |
| A round took, mean | 30.1 and 29.4 ms | 22.8 and 17.3 ms | 22.0 ms | 18.1 and 15.5 ms | 25.0 ms |
| Share of the time the dispatcher spent inside a round | 70% and 69% | 64% and 57% | 60% | 52% and 51% | 63% |
| Jobs running of the 8 slots, mean | 3.7 and 3.8 | 3.8 and 3.9 | 4.0 | 4.3 and 4.2 | 4.4 |
| Due control jobs, most | 21 and 17 | 57 and 20 | 30 | 134 and 77 | 112 |
| Due activity jobs, most | 135 and 134 | 269 and 136 | 82 | 82 and 40 | 62 |
| Samples with an activity job due and none running | 22% and 19% | 22% and 18% | 4% | 0% and 3% | 1% |
| Machine busy, of its 4 processors | 83% and 82% | 82% and 82% | 82% | 83% and 83% | 84% |

**Findings.**

- **Cheaper rounds gave 8% more jobs.** With control jobs first, as before (share 0), one Worker finished 35.1–35.5 jobs a second with 600 users, against 32.6–32.9, and a round took 23–27 ms, against 40–41. With 300 users a round took 17–23 ms, against 29–30.
- **The busy machine now sets the pace, the lease loop's too.** With 600 users the machine was 93–96% busy, and more jobs came due each second than it finished, whatever the order. The Worker ran 5.7–6.0 of its 8 slots on average, not the 7 the plan estimated, because a slot stays empty while the round that refills it runs. A round is four round trips, but on a machine this busy each takes several milliseconds: PostgreSQL's time for a round's statements was about 3 ms with 300 users and 8 ms with 600, against 3 and 9 before the phase, and the rest of a round is waiting.
- **The share moves the wait between the classes; it cannot remove it.** At the default of 3 with 600 users, reminder scripts began 23–24 seconds after their due time at the median, against 115–123, and signal deliveries within 31–35 seconds at p95, against 141–142. Timers began 7.6–7.9 seconds late at the median, against 0.4–0.8. About half the reminders fired before their task closed, against 8%. Only a share of 4 brought signal deliveries within 5 seconds, and then timers began 20–21 seconds late.
- **With 300 users the share shortens activity's waits and lengthens the timers' in waves.** At the default, scripts began within 1.6–3.2 seconds at p95, against 6.5–6.6, and signal deliveries within 1.2–1.8, against 2.5–2.7; an activity job was due with none running in 0–3% of the samples, against 19–22%. Intermediate timer jobs began within 2.9–4.4 seconds at p95 and timer boundary jobs within 1.0–2.2, against 0.3–0.7 and 0.3–0.5. In the largest wave of the first run, 134 timer jobs were due, five control jobs and three activity jobs ran, and the oldest timer job had waited 4.5 seconds. Waves differ from run to run: without the share, one run had a wave of 57 and timers within 2.1 seconds at p95.
- **The default stays at 3.** The user kept it on 2026-12-18 after these runs, and the two timing criteria that no share met together are recorded as not met; see [open questions](#open-questions).

**The final build.** Measured on 2026-12-19 on `perf_p4`, with the three changes above, in alternation with the build before the phase, two runs of each, and a warm-up first. The tables above were measured before the three changes. `workflow_jobs` was vacuumed before every run, so each build started without dead entries. The table then held about 370,000 rows, and autovacuum waits for a fifth of them to be dead, more than one run leaves. The build before still saves through the savepoint, the third change above, so within each run its rounds read the entries of every job that the run had finished. It was slower here than in the evidence, with rounds of 59–69 ms against 40–41 ms with 600 users, and its check against `MaxPerInstance` reads the running jobs again for every candidate. The Worker ran at its defaults, so the share was 3 in the build after.

| Measure | 300 timer users, before | 300 timer users, after | 600 timer users, before | 600 timer users, after |
| --- | --- | --- | --- | --- |
| The run took, with the backlog's end | 240 s, twice | 240 s, twice | 375 and 336 s | 240 and 239 s |
| Jobs leased per second over the run | 23.2 and 23.2 | 23.6 and 23.7 | 25.4 and 28.3 | 33.8 and 33.2 |
| Intermediate timer jobs, p50 / p95 | 0.07 / 1.5 and 0.06 / 1.4 s | 0.07 / 3.9 and 0.05 / 4.2 s | 1.0 / 7.4 and 0.74 / 7.1 s | 7.0 / 12.1 and 7.3 / 13.1 s |
| Timer boundary jobs, p50 / p95 | 0.04 / 1.1 and 0.04 / 1.0 s | 0.04 / 1.5 and 0.03 / 1.8 s | 0.62 / 3.5 and 0.52 / 3.7 s | 7.0 / 10.3 and 7.1 / 13.1 s |
| Reminder script jobs, p50 / p95 | 0.73 / 5.8 and 0.61 / 5.8 s | 0.44 / 2.6 and 0.28 / 2.6 s | 170 / 178 and 144 / 160 s | 29 / 47 and 29 / 42 s |
| Signal deliveries, p50 / p95 | 0.33 / 2.4 and 0.31 / 2.7 s | 0.22 / 1.4 and 0.18 / 1.5 s | 32 / 169 and 21 / 156 s | 12 / 43 and 12 / 39 s |
| Signal cases per second | 1.13 and 1.13 | 1.34 and 1.40 | 0.04 and 0.05 | 0.11 and 0.11 |
| Timer cases completed | 1,323 and 1,324 | 1,321 and 1,320 | 2,531 and 2,528 | 2,262 and 2,229 |
| Reminders fired before their task closed | all, twice | all, twice | 300 of 3,795 and 310 of 3,792 | 1,208 of 3,390 and 1,277 of 3,342 |
| A round took, mean | 33.5 and 33.5 ms | 18.9 and 15.8 ms | 69.4 and 59.4 ms | 22.4 and 21.7 ms |
| Share of the time the dispatcher spent inside a round | 70% and 71% | 56% and 50% | 90% and 90% | 67% and 65% |
| Ranking statement for queued jobs, mean | 0.31 and 0.38 ms | 0.23 and 0.19 ms | 23.3 and 16.9 ms | 1.00 and 0.61 ms |
| Statement for expired leases, mean | 0.32 and 0.35 ms | Not among the 30 costliest statements | 0.55 and 0.70 ms | Not among the 30 costliest |
| Check for exhausted leases, mean | 0.89 and 0.97 ms | Under 0.24 and 0.21 ms: not among the 30 costliest | 1.14 and 1.30 ms | Under 0.34 and 0.35 ms: not among the 30 costliest |
| Jobs running of the 8 slots, mean: control + activity | 1.9 + 2.0, twice | 1.9 + 2.3 and 2.0 + 2.2 | 4.0 + 0.8 and 4.1 + 0.9 | 3.3 + 2.5 and 3.5 + 2.5 |
| Samples with all 8 slots running | 9% and 7% | 16% and 16% | 11% and 14% | 28% and 29% |
| Samples with an activity job due and none running | 15% and 19% | 1% and 2% | 71% and 69% | 0% and 0% |
| Machine busy, of its 4 processors | 84% and 84% | 82% and 83% | 82% and 90% | 95% and 94% |

**REST service tasks beside the timers.** 300 timer users, 8 signal users, and 16 REST users whose stub answered after one second, so that each REST job holds an activity slot for a second.

| Measure | Before | After |
| --- | --- | --- |
| REST cases per second | 1.88 and 1.77 | 2.25 and 2.02 |
| From the REST job's creation to the next task, p50 / p95 | 5.7 / 8.9 and 5.1 / 10.6 s | 4.0 / 6.5 and 4.4 / 8.4 s |
| Service and script jobs began after due, p50 / p95 | 4.8 / 8.0 and 4.1 / 9.1 s | 2.8 / 6.2 and 3.2 / 7.5 s |
| Signal deliveries, p50 / p95 | 4.5 / 7.8 and 3.4 / 9.9 s | 2.7 / 5.3 and 3.2 / 7.8 s |
| Intermediate timer jobs, p95 | 1.2 and 1.7 s | 2.4 and 2.7 s |
| A round took, mean | 28.9 and 29.8 ms | 14.0 and 16.6 ms |
| Ranking statement for queued jobs, mean | 0.95 and 0.76 ms | 0.30 and 0.28 ms |
| Jobs running of the 8 slots, mean | 4.7 and 4.8 | 5.2 and 5.2 |
| Samples with an activity job due and none running | 8% and 13% | 0% and 0% |
| Machine busy | 83% and 81% | 82% and 88% |

**The neighbours.** With the final build unless a line says otherwise, each beside the timer and signal load.

- **Two Workers** with 600 timer users and `sql/replica-checks.sql`: no job completed twice, no job was left unfinished, no incident opened, and every case completed (2,178 timer and 32 signal cases, none failed). Seven attempts ended cancelled because their work ended while they ran, as in the one-Worker runs with 600 users. Together the two finished 31.1 jobs a second without the cancelled ones, against 33.3–34.0 for one Worker of the same build: the machine was 97% busy, and a second Worker on it added nothing. The first Worker's rounds took 45.9 ms and its ranking statement 1.26 ms, against 67.6 and 3.81 ms before the savepoint change and 105 and 14.0 ms before the three changes.
- **More slots.** 12 slots of which 9 for activity jobs, with 300 timer users: rounds of 21.2 ms, 6.0 slots running a job, scripts 0.25 / 2.8 s, signal deliveries 0.16 / 1.7 s, intermediate timers 0.05 / 4.9 s, and timer boundaries 0.03 / 2.4 s, about the waits of 8 slots. 16 slots of which 12, measured before the three changes only, shortened the waits in its one run: scripts 0.16 / 1.1 s, signal deliveries 0.11 / 0.86 s, and intermediate timers within 2.1 s at p95, against 1.6–3.2, 1.2–1.8, and 2.9–4.4 s at p95 with 8 slots in that build, and PostgreSQL was busier, 1.31 processors against 1.13–1.16. With one run each and waves that differ from run to run, neither is a clear gain on this machine, so the defaults stay at 8 and 6, as the plan said.
- **REST calls that answer after 100 ms,** before the three changes only: 2.58 REST cases a second, service and script jobs at 3.4 / 6.6 s, rounds of 36.7 ms.
- **One large broadcast** of 10,000 deliveries with 600 timer users, on a database of its own: delivered in 436 seconds, 23.0 a second, by its two share jobs, none failed, against 447 seconds and 22.4 a second before the savepoint change. The machine was 3.4 of 4 processors busy, and a delivery cost about 233 statements, other clients included.
- **Purchase requests alone,** 8 users, three runs of each build in alternation on a database of their own: 4.98, 4.91, and 4.94 per second before, 4.93, 4.95, and 5.06 after, a mean 0.7% higher. Before the three changes the phase's build ran 0.8% lower than the build before, so the round's changes cost a purchase request nothing these runs could measure.
- **An idle Worker** for five minutes on the open-task database, with 150,000 queued jobs and none due: all its statements took 80 ms of PostgreSQL time. The ranking statement averaged 0.12 ms and took 1.2 ms at most; the check for exhausted leases averaged 0.02 ms.
- **The ranking statement in psql,** over generated due jobs: 0.45–0.80 ms with 100, 0.55–0.66 ms with 10,000, and with 30,000 over as many instances 0.6–1.1 ms for control and 1.0–1.9 ms for activity, in three timings of two runs each, except one timing of 4.0 ms. With 100 due jobs of one instance at the head of 30,000, the frontier holds fewer keys than a round asks for and the statement ranks every due job: 95–210 ms, as the statement before the phase did for every queue of that size (85–123 ms in the evidence).

**Findings for the final build.**

- **Rounds take half as long.** With 300 timer users a round took 15.8–18.9 ms against 33.5, beside REST calls 14.0–16.6 ms against 29–30, and with 600 users 21.7–22.4 ms against 59–69. The checks for exhausted and expired leases, which in the build before read the finished jobs' entries again in every round, now take under 0.35 ms each, and the ranking statement stays at about a millisecond with several hundred activity jobs due.
- **With 600 users the Worker leased 17–33% more jobs a second.** 33.2–33.8 against 25.4–28.3, pairing the runs in their order, and no sample had an activity job due with none running, against 69–71% of them. Scripts began about 29 seconds late at the median, against 144–170, and signal deliveries 12 seconds, against 21–32; timers began 7 seconds late, against 0.5–1.0. The machine was 94–95% busy, so the share still decides which class waits.
- **With 300 users and beside REST calls, activity jobs wait less and timers more.** Scripts began within 2.6 seconds at p95, against 5.8, and signal cases completed at 1.34–1.40 a second, against 1.13; REST cases at 2.02–2.25, against 1.77–1.88. Timer jobs began within 1.5–4.2 seconds at p95, against 1.0–1.7, because three slots keep running activity jobs during a wave of timers, as the share runs above showed.
- **Slots still wait for rounds.** With 600 users 5.9–6.0 of the 8 slots ran a job on average, against the 7 the plan estimated: a round still takes 22 ms on a machine this busy, and the round trips, not PostgreSQL's time for the statements, are most of it.

### Phase 5 evidence (2026-12-20)

Measured at commit `6419f6a`, the build with phases 1 to 4, on a new database, `perf_p5`, in the same PostgreSQL 17 container as before (Docker Desktop, `--shm-size=1g`, `pg_stat_statements`). One API with a pool of 60 and the default connection settings, and the load tool, ran on the same machine with 4 processors. No Worker ran beside the purchase requests, so their statements are the API's and the triggers'. No product code changed.

- **How it was measured.**
  - **The profile.** 300 purchase requests at 8 users after 500 warm-up requests, 20% of them with the board vote, with `pg_stat_statements` reset before: 6,780 HTTP requests at 5.28 purchase requests a second.
  - **The trace.** One user and one request at a time, after 6 warm-up requests, with EF's command, connection, and transaction events logged by the API, so each HTTP request's database work can be counted. Traced once without the board vote, a *plain* request, and once with it.
  - **The server's log.** The same single-user requests with `log_statement = all`, to see what the statistics leave out.
  - **The rates.** Three 3-minute runs at 8 users, with the processor time of each process, and 15,000 round trips of `SELECT 1` on one connection beside a fourth run.
- **Words.** A *round trip* is one exchange with PostgreSQL: an EF command, which may carry several statements, a savepoint statement, or a commit. A *connection taken* is one rent from the pool; Npgsql sends seven reset statements with the first command after each.

**One purchase request in the profile,** beside the [profile of 2026-11-25](#statements-for-one-purchase-request):

| Statements | 2026-11-25 | 2026-12-20 | Share of execution time |
| --- | ---: | ---: | ---: |
| All that PostgreSQL counts | 908 | 1,639 | 100% |
| Connection resets | 223, one `DISCARD ALL` each | 1,012, seven statements 144.6 times | 5.3% |
| `SELECT` and `WITH` from the application | 392 | 393 | 36% |
| `UPDATE` | 95 | 95 | 27% |
| `INSERT` | 81 | 81 | 31% |
| `BEGIN` and `COMMIT` | 32 | 44 | under 1% |
| A check that the capture triggers run at commit | Not listed | 13 | under 1% |
| `SAVEPOINT` and `RELEASE` | 62 | 0 counted, about 62 sent | Not counted |

PostgreSQL executed these statements for 30.9 seconds, 103 ms for each purchase request.

**The rates.** 5.41, 5.39, and 5.33 purchase requests a second, with no failure, deadlock, or rollback; the slowest request of each run took 0.67, 1.10, and 0.84 seconds. One user spends 1.48 seconds on a purchase request.

| Measure | Three runs |
| --- | --- |
| API, in processors, and for one purchase request | 1.19, 1.16, 1.13; 0.22 s |
| PostgreSQL | 1.25, 1.27, 1.20; 0.23–0.24 s |
| Docker's network backend | 0.41, 0.41, 0.40; 0.08 s |
| Machine busy, of its 4 processors | 97%, 96%, 94% |
| PostgreSQL's sessions, sampled each second | 9 connected; 4.6–4.8 idle inside a transaction; 1.5–2.0 running a statement |
| Round trip of `SELECT 1`, idle | 0.77 ms at the median, 0.83 ms on average |
| The same beside 8 purchase users | 1.45 ms at the median, 1.76 ms on average, 3.9 ms at p95 |

**The trace of a plain purchase request,** 21 HTTP requests. Round trips are commands, two for each savepoint, and one for each commit:

| Request | Times | Connections taken | Commands | Savepoints | Round trips |
| --- | ---: | ---: | ---: | ---: | ---: |
| Start, `POST /api/instances` | 1 | 9 | 46 | 7 | 61 |
| Inbox search | 8 | 4 each | 5 each | 0 | 6 each |
| A task's available flows, `GET` | 4 | 11 each | 11 each | 0 | 11 each |
| A task action, `POST …/flows/{flowId}` | 4 | 7 each | 88, 57, 76, 46 | 9, 2, 7, 3 | 108, 63, 92, 54 |
| Claim | 1 | 12 | 26 | 1 | 29 |
| Task-management search | 1 | 1 | 7 | 0 | 8 |
| Assign | 1 | 3 | 12 | 1 | 15 |
| Instance detail, `GET` | 1 | 1 | 15 | 0 | 16 |
| The whole request, with the tool's two lookups of the definition | 23 | 133 | 460 | 30 | 541 |

- **Statements.** PostgreSQL counted 1,522 and received 60 savepoint statements more: 1,582. Of them 931 are resets, 366 reads, 171 inserts and updates, 42 `BEGIN` and `COMMIT`, and 12 the triggers' check.
- **With the board vote** the request is 29 HTTP requests. With the two lookups it takes 206 connections, 616 commands, 35 savepoints, 713 round trips, and 2,295 statements.

**Where one task action's 108 round trips go.** The manager's **Approve**, whose routing passes three automatic steps and a parallel split into two tasks:

| Part | Round trips |
| --- | ---: |
| Before the transaction: settings, and the task with its visit's id read twice | 5 |
| Locks: the instance and five more statements, then the task and its visit's id | 8 |
| Checks and reads before the write: inbox visibility, the position (instance, tokens, tasks), variables, flow summaries | 6 |
| Savepoints, nine | 18 |
| Bulk cancellations of timer subscriptions, conditional-boundary subscriptions, and jobs, for six token moves; one move has a timer and its job to cancel | 20 |
| Saves: a batch for each move, and a second command for the token | 18 |
| Reads while routing: the position, the variables, a setting, a calendar | 8 |
| Reads after routing: tokens, the position, the tasks twice, the whole history | 8 |
| Commit | 1 |
| The full instance detail in a snapshot, for the acknowledgement | 16 |

**Findings.**

- **The application sends what it sent on 2026-11-25.** 393 reads, 95 updates, and 81 inserts for a purchase request, against 392, 95, and 81. Phases 1 to 4 changed how statements run, not how many there are. The total grew from 908 to 1,639 because Npgsql resets a connection with seven statements once statements are prepared, as phase 1 recorded.
- **Execution is 7% of a request.** PostgreSQL executes a purchase request's statements for 103 ms of the 1.48 seconds a user spends on it. Its sessions sit idle inside a transaction more than twice as often as they run a statement. A round trip of the cheapest statement takes 1.76 ms on average beside the load, and a purchase request makes about 575, which is about one second.
- **The machine is full.** At 8 users it is 94–97% busy. A purchase request costs the API 0.22 processor-seconds, PostgreSQL 0.23–0.24, and Docker's network backend 0.08; the load tool and the virtual machine use most of the rest. More throughput on this machine therefore needs less processor time for each request, which fewer round trips and fewer statements give in all three.
- **The statistics miss savepoints.** `pg_stat_statements` does not count a `SAVEPOINT` or `RELEASE` that runs as a prepared statement, and Npgsql prepares both after their second use on a connection. The server's log shows them, two statements and two round trips for each save inside a transaction. The profile of 2026-11-25 counted them because nothing was prepared then.
- **A request takes a connection for nearly every statement outside a transaction.** 133 for a plain purchase request, 6.4 for each HTTP request in the profile. A read of a task's flows runs 11 statements on 11 rents. Each rent costs seven reset statements, no round trip, and 5% of execution time in all.
- **Savepoints are 11% of the round trips, and three saves need one.** A plain request has 30, which is 60 round trips. From the code, only the job enqueue for a timer or conditional-boundary occurrence and the saves of timer and conditional-boundary subscriptions catch a database error and go on in the same transaction; two of the 30 are theirs. The engine catches only its own domain errors, and six repository saves that report a taken name or key throw a conflict out of their transaction. This completes the answer to the open question on savepoints.
- **Rows that every transition locks get a multixact.** After 60 purchase requests with autovacuum paused on those tables, 60 of 60 replaced versions of token rows carried one, 94 of 94 of instance rows, 38 of 39 of task rows, and 1,446 of 1,868 of node-execution rows. It is the pattern phase 4 found on jobs: the row is locked under the transaction's id and updated under a savepoint's. A scan never marks the index entry of such a version dead, so the indexes on tasks, tokens, and instances keep those entries until a vacuum. How much the inbox and the instance list read because of it was not measured.
- **Most cancellation statements cancel nothing.** Each token move sends an update for timer subscriptions, one for conditional-boundary subscriptions, and one for jobs: 35 statements in a plain request. Four of them belong to the one move that has something to cancel, when the token leaves the task with the timer boundary: the timer subscription, its job, and the two updates that follow a cancelled job. The showcase has no conditional boundary.
- **The position is read again to find the definition.** `LoadVariablesAsync` reads the instance, its tokens, and its tasks, three statements, before it reads the variables, though its caller holds the instance and the definition. A plain request reads the variables 15 times. In all, 142 of its 460 commands read instances, tokens, or tasks without a lock.
- **A task is read twice before its lock, and its visit's id each time.** The task-addressed action reads the task, calls the shared action code, and that reads it again. Every task read runs a second statement for the id of the task's node execution, 20 times in a plain request.
- **A task action builds the full detail for a short answer.** After its commit the action reads the instance detail in a snapshot, 15 statements and a commit, and its acknowledgement uses the status, the current node, the update time, the fault, the positions, and the completion. Four actions make 64 of the 541 round trips.
- **Reads after routing run whatever the definition has.** Each transition reads the active tokens for inclusive merges and for multi-instance tasks, the active tasks for assignment and claim inheritance, and for claim inheritance the instance's whole history. The showcase uses three of the four; a definition that uses none pays for all, and the history read grows with every loop.
- **Saves are already batches.** EF sends each save as one command with all its rows, and a second command for the token, because a token and its new visit refer to each other and the visit's id comes from the database. A plain request has 48 such commands in its 30 saves. Merging the saves of successive routing steps would remove an estimated 15 to 20 round trips, and with them most of the 13.6 updates of `workflow_instances."UpdatedAt"`, which take 3.0% of execution time, 3 ms a purchase request.
- **The six lock statements are 36 round trips** of a plain request, one set for each transaction. The showcase has no complex gateway, so one of the six never finds a row.
- **Settings are 32 statements.** Workflow settings are read once in each request, 18 times, and an engine setting 14 times. Both are contracts and stay.
- **A Worker job, roughly.** In a 92-second run with 2 timer users and 1 signal user, 72 jobs, 57 of them signal deliveries, took about 9 connections, 50 commands, 4 savepoints, and 4 transactions each, after subtracting an idle Worker's periodic services, which alone take 108 connections and run 228 commands a minute. The count mixes job kinds and does not include the lease rounds, which do not go through EF.
- **No stall.** No request took longer than 1.1 seconds in the nine minutes of rate runs.

**Not measured.** No change was tried: every saving in the plan is counted from the trace, not timed. The trace is of one workflow, the showcase. The large databases were not used: a transition sends the same statements there.

### Phase 5 steps 1 and 2 (2026-12-20)

Implemented on 2026-12-20 on commit `6419f6a`, as the [plan](#phase-5-fewer-statements-for-each-transition-effort-l-no-migration)'s steps 1 and 2. No product code changed; these are the measures and the guard that the later steps are checked against.

**The budget test.** `PurchaseRequestBudgetTests` sends the load test's purchase request through an API host whose `AppDbContext` counts its work (`DatabaseRoundTripCounter`), after one warm-up request, and holds each request to a budget. It counts what the evidence's trace counted, request by request:

| Path | HTTP requests | Connections taken | Commands | Savepoints | Commits | Round trips |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Plain | 21 | 130 | 457 | 30 | 21 | 538 |
| With the board vote | 29 | 203 | 613 | 35 | 27 | 710 |

The evidence's 133 connections and 541 round trips, and 206 and 713 with the board vote, also hold the load test's two reads of the definition at its start. The budgets are these counts. On the board path the budget, supplier, and order actions each take two round trips more than on the plain path, and so does the instance detail.

**The load test.** With `pg_stat_statements` the report adds a statements line. In the 300-request profile at 8 users it gave 1,639 statements for each purchase request, the evidence's figure, 72.5 for each HTTP request. `sql/top-statements.sql` now lists every kind of statement, so connection resets show.

**The characterization.** `TransitionCharacterizationTests` holds 54 scenarios, each on a workflow of the example catalog, some with an error boundary removed:

| Group | Scenarios |
| --- | ---: |
| The purchase-request showcase: plain path, board vote with early quorum, rejection, review deadline, terminate end | 5 |
| Starts: by request and by message, each with a business key and an idempotency key; by signal; by timer | 4 |
| User tasks: claim, unclaim, and claim bypass; assign and unassign; claim inheritance; assignment inheritance; a visibility condition true and false; an action a flow condition refuses; a delegated action | 7 |
| Gateways: exclusive, parallel, inclusive, complex with a cancelling join, complex start and reset, scoped interrupt | 6 |
| Events: message catch with a delivery receipt, timer catch, both conditional catches, both conditional boundaries, timer boundaries of both kinds, signal boundaries of both kinds, link events, signal throw, signal end | 11 |
| Activities: scripts and REST calls inline and as jobs, each failing into an error boundary and without one; a call activity that completes and one that fails; a multi-instance user task; an automatic multi-instance body | 16 |
| Administration: cancel, terminal reactivation, version change, administrative action, variable update | 5 |

- **Each scenario checks its case** before it compares: a history note, a node visit, a cancelled task, an incident, or an instance status that only that case produces.
- **The records** are one file per scenario, 1.4 MB in all. The 54 run in about two minutes.
- **Stable.** The full suite found one value that followed the clock: a snapshot's `SizeBytes` counts stored JSON whose times print without trailing zeros, so it read 395 once against a record of 396. Byte counts of stored JSON are now `<size>`, as times are; re-recorded, the records changed in those values only. Replayed three times after that, alone, every scenario matched its record.
- **Sensitive.** With the cancellation of timer subscriptions removed from one call site, the plain path's record differed at the review deadline's subscription: `active` where the record has `cancelled`. That is the fault a wrong skip of design part 4 would make.

**What differs from the plan.**

- **Ids are kept as they are,** not replaced by their order of appearance. Each scenario has a database of its own, where a table's ids follow the order of its inserts, so they are stable and stricter: they change when the rows a table receives, or their order, change.
- **Times become `<time>`,** not their order of appearance. Two clock readings in one transaction can be equal on one run and differ on the next, so their order is not stable. A change that only moves a time, such as one write of `UpdatedAt` in a transaction instead of several, is therefore not seen; the phase plans none.
- **The record holds the tables that differ from the template,** whatever owns their rows. The harness's own webhook subscription and the key ring are left out.
- **The timer start** is scheduled by one pass of the Worker's timer-start reconciliation, called as `CronTimerStartRuntimeTests` call it.

**Tests.** The full suite ran 6,816 tests: 6,815 passed, and the one failure was the `SizeBytes` value above, fixed in the normalizer before the records were taken again. No page changed, so the browser suites were not run.

### Phase 5 step 3: no automatic savepoints (2026-12-21)

Implemented and measured on 2026-12-21, as the [plan](#phase-5-fewer-statements-for-each-transition-effort-l-no-migration)'s step 3 (design part 3).

**What changed.**

- `AppDbContext` turns `Database.AutoSavepointsEnabled` off in its constructor, so every host, test context, and design-time context gets it.
- The three saves that read the existing row after a unique violation, in the same transaction, save through `AppDbContext.SaveWithSavepointAsync`: `WorkflowJobRepository.EnqueueAsync` for a job that names a timer or conditional-boundary occurrence (other jobs save plainly), `TimerSubscriptionRepository.CreateAsync`, and `ConditionalBoundarySubscriptionRepository.CreateManyAsync`.
- Phase 4's `SaveInLockingTransactionAsync` is gone; its five callers save plainly. Its test, `JobStateChangesSaveInTheLockingTransactionWithoutASavepoint`, stays, and its control now turns savepoints on itself.
- **The audit.** Every `catch` of a database error in the product code was read. The six saves that report a taken name or key throw a conflict out of their transaction; the batch processors and signal delivery record a failure in a new scope and transaction; retention's catches are of raw statements, which never had a savepoint. No code goes on in a transaction after a failed save, as the plan's evidence found.

**Tests.**

- **New:** `SavepointSaveTests`. In one transaction, each of the three saves meets a duplicate, returns the existing row, and leaves the transaction usable, and each uses one savepoint while a job without an occurrence uses none. An ordinary save that meets a duplicate fails, and the next statement gets `25P02`. After a task action, the task, token, and instance rows were last written by one transaction id and carry no other's lock; with savepoints turned back on in the host, at least one does.
- **Characterization:** all 54 scenarios matched their records, unchanged.
- **Budgets:** commands stayed at 457 and 613 and savepoints fell to 2 on both paths: the reminder's timer subscription and its job at the start. Each task action lost its savepoints and every request kept its connections. The budgets are lowered to these counts.

| Path | Round trips before | After step 3 |
| --- | ---: | ---: |
| Plain | 538 | 482 |
| With the board vote | 710 | 644 |

- **Full suite:** 6,820 tests, all passed. No page changed, so the browser suites were not run.

**Rate.** Three runs of each build at 8 users for 180 seconds on `perf_p5`, in alternation, the database vacuumed before each run, API only as in the evidence. The build before is `1d1b322`, whose product code is `6419f6a`'s.

| Run | Build before | Step 3 |
| --- | ---: | ---: |
| 1 | 5.63/s | 5.94/s |
| 2 | 5.68/s | 5.99/s |
| 3 | 5.67/s | 5.89/s |
| Mean | 5.66/s | 5.94/s (+4.9%) |

- **Processor time for each purchase request,** means of the three runs: the API 219.8 ms against 215.1 ms (−2.1%), PostgreSQL 230.3 ms against 222.6 ms (−3.3%), and Docker's network backend 76.4 ms against 72.0 ms (−5.8%). The machine was 94–97% busy in every run.
- **Statements:** PostgreSQL counted 1,639 for each purchase request in both builds. The savepoints the build before sends are prepared statements, which that count leaves out, so the change shows in the round trips above, not here.
- No deadlock or rollback in any run.

**Between vacuums.** One 30-minute run of each build at 8 users, the build before first, each after a vacuum of the whole database, with autovacuum off on `user_tasks`, `execution_tokens`, `workflow_instances`, and `node_executions`. Three reads were sampled every 5 minutes.

- **Multixacts.** At the end, the replaced row versions still on the pages of those four tables carried a multixact in the build before: 1,007 of 1,059 on tokens, 16,060 of 20,812 on node visits, 56 of 62 on tasks, and 149 of 149 on instances. In step 3's build, none of 1,092, 24,418, 82, and 390.
- **The reads did not change.** Counting the empty Finance pool read 25–59 buffers in the build before and 3–40 in step 3's; PostgreSQL chose `IX_user_tasks_Status_DueAt_Id` for it, because few tasks were active, so the pool's GIN index was not read. The instance list's first page read about 560 buffers with about 690 heap fetches in both. The first page of running instances read about 21,000 buffers, with about 24,000 heap fetches, from minute 5 to minute 30 in both builds: the index entries of updated instances in that busiest region were not marked dead in either build.
- **Rate.** 5.72/s for the build before, 10,303 requests, steady at 5.62–5.80 for each 5 minutes. Step 3's build: 5.81/s, 10,464 requests, at 6.06–6.12 for 15 minutes, then at 5.45–5.66. PostgreSQL's time in statements was the same over the two runs, 1,150 s against 1,153 s for 1.6% more statements, with the same mean for each statement, so the later slowdown was not in the database's statements. It began when autovacuum, on for the other tables, vacuumed about a dozen of them, among them `instance_history`, `instance_variables`, and `workflow_jobs`; its cause was not found. The pair was not alternated, and step 3's run had the larger database: 33,151 completed instances at its end against 22,587.
- **Growth.** The database grew by 617 MB in the build before's run (61.3 KB for each instance) and by 544 MB in step 3's (53.3 KB). One run each, so it is not established.

### Phase 5 step 4: one connection for a request (2026-12-21)

Implemented and measured on 2026-12-21, as the [plan](#phase-5-fewer-statements-for-each-transition-effort-l-no-migration)'s step 4 (design part 2).

**What changed.**

- `IScopeConnection` (service layer) with `HoldAsync` and `ReleaseAsync`, implemented by `ScopeConnection`. A hold sets `AppDbContext.HoldsConnection`, and `HeldConnectionInterceptor`, which the context adds in its `OnConfiguring`, suppresses Entity Framework's closes while it is set. The connection opened for the scope's first statement then serves every later statement and transaction; the release closes it.
- `ScopeConnectionFilter` holds the connection around the handler and the endpoint filters of every route that `MapFlowbitApiEndpoints` maps, through one group around them all, and releases it in a `finally`, before the response is written. A host without `IScopeConnection` passes requests through.
- The AI assistant's document extraction and its two turn routes are marked `.WithoutScopeConnection()`. The other AI routes are short and are held.
- `WorkflowJobRepository.GetQueueStatisticsAsync`, which the job statistics route reaches, read through a connection of its own; it now reads through the context's connection. It was the only code a request reaches that took a second runtime connection; retention and webhooks use pools of their own, and only Worker job processors open a scope of their own.

**What differs from the plan.** The plan opened the connection before the handler. The first full suite with that ran 31 tests into a refused connection: endpoint tests whose hosts replace the services and have no database. In production a route that never reaches the runtime database, such as webhook management, retention, or the authentication context, would have taken a connection for nothing. The hold therefore begins at the request's first statement, and a request that never reaches the database takes none.

**Tests.**

- **New:** `ScopeConnectionTests`. A start, an instance detail, and a take-flow that fails with `400` after it used the database each take one connection, and the connection is closed when the response starts. Eight requests at once complete on a pool of two, three of them job statistics. With the statistics read's own connection put back, that test fails twice in two runs with the pool exhausted.
- **Budgets:** every request takes one connection; the connection budgets are lowered to 1. Round trips are unchanged, because a connection taken is not a round trip.

| Path | Connections before | After step 4 |
| --- | ---: | ---: |
| Plain | 130 | 21 |
| With the board vote | 203 | 29 |

- **Characterization:** all 54 scenarios matched their records, unchanged.
- **Full suite:** 6,822 tests, all passed, after the change above. No page changed, so the browser suites were not run.

**Rate.** Three runs of each build at 8 users for 180 seconds on `perf_p5`, in alternation, with the pool at 60, the database vacuumed before each run, API only. The build before is step 3's, `556f68a`.

| Run | Step 3 | Step 4 |
| --- | ---: | ---: |
| 1 | 6.00/s | 6.26/s |
| 2 | 6.05/s | 6.30/s |
| 3 | 6.05/s | 6.29/s |
| Mean | 6.03/s | 6.28/s (+4.1%) |

- **Statements:** PostgreSQL counted 785 for each purchase request, against 1,639. Connections taken, read from the reset statements, fell from about 145 to about 23 for each purchase request, the load test's own sampling included.
- **Processor time for each purchase request,** means of the three runs: the API 213.8 ms against 209.4 ms (−2.1%), PostgreSQL 215.3 ms against 199.7 ms (−7.2%), and Docker's network backend 73.4 ms against 68.1 ms (−7.1%). The machine was 94–97% busy.
- No deadlock or rollback in any run.

**132 users at once.** Phase 1's burst: 8 purchase, 120 timer, and 4 signal users with `--ramp 0` for 180 seconds, the API's pool at 60, a Worker of the same build running, the two builds in the order step 3, step 4, step 4, step 3.

| | Step 3 | Step 4 |
| --- | --- | --- |
| Purchase requests | 3.34/s, 3.29/s | 3.48/s, 3.56/s |
| Timer and signal cases | 541 and 136, 541 and 135 | 547 and 142, 546 and 141 |
| Purchase start, p95 | 408 ms, 405 ms | 376 ms, 369 ms |
| Signal start, p95 | 341 ms, 332 ms | 304 ms, 283 ms |
| Timer start, p50 and p95 | 352 and 2,618 ms, 343 and 2,393 ms | 305 and 2,596 ms, 292 and 2,664 ms |

- No case failed, no operation returned an error, and no API log holds a pool or `53300` error. PostgreSQL saw at most 75–76 connections in both builds. The one error line in the logs, in both builds, is the script's readiness check of the OpenAPI document cancelled at startup.
- Every start was no slower at p95, except the timer starts, which arrive together in the first second: 2.39–2.62 s before against 2.60–2.66 s, while their median fell by about 14%. A held request waits for a connection at its first statement, where before each of its statements waited.

**A pool of 8.** 8 purchase users with the API's pool at 8, the builds in the order step 3, step 4, step 4, step 3: 6.03/s and 6.03/s against 6.14/s and 6.30/s, with no failure. PostgreSQL saw at most 9 connections, and the start's p95 was 152 and 154 ms against 159 and 147 ms. Eight users need no more than eight connections, as they did before.

### Phase 5 step 5: a Worker job's connections (2026-12-22)

Counted and measured on 2026-12-22, as the [plan](#phase-5-fewer-statements-for-each-transition-effort-l-no-migration)'s step 5. **A Worker job does not get a held connection:** the count showed fewer connections taken, but the run showed no gain, and the plan asked for both. No product code changed.

**The count.** The characterization harness runs a job as the Worker's dispatcher does, in one scope through the job processor, so it now counts each job's connections and round trips. Over the 54 scenarios, 44 jobs, with a trial build that held a connection beside it:

| Kind of job | Jobs | Connections taken | With a held connection |
| --- | ---: | ---: | ---: |
| Timer catch, timer boundary, timer start | 5 | 1 | 1 |
| Conditional wake, async-after, multi-instance dispatch and completion | 8 | 1 | 1 |
| Call start, call resume | 4 | 2 | 1 |
| Script task as a job | 12 | 1–4, mean 3.2 | 1 |
| REST task as a job | 6 | 3–4, mean 3.7 | 2 |
| Multi-instance script item | 3 | 3 | 1 |
| Signal delivery, one recipient | 6 | 9–11 | 6–7 |

- The count is of the job's own scopes, a signal delivery's scope for each page and each delivery included. The dispatcher's lease rounds and lease checks are not in it, and neither is the lease check a multi-instance job makes on a connection of its own.
- **The trial.** An engine job held its scope's connection for its length and gave it back around a REST call, so a REST job took two. A signal delivery job held one in each page read and each delivery, which have scopes of their own; the job's own scope held none, so no job had two. The batch processors, which open a scope for each item, were left as they are. All 54 scenarios matched their records with it.

**The run.** 300 timer users and 8 signal users for 180 seconds on `perf_p5`, each build with its own API and Worker at their defaults, in the order step 4, trial, trial, step 4, the queue drained before each run:

| | Step 4's build | With a held connection |
| --- | --- | --- |
| Timer cases completed | 1,311 and 1,329 | 1,329 and 1,326 |
| Signal cases completed | 255 and 291 | 285 and 281 |
| Jobs completed | 5,678 and 5,854 | 5,836 and 5,810 |
| Worker processor time for each job | 22.7 and 22.7 ms | 23.2 and 23.4 ms |
| PostgreSQL processor time | 276.9 and 276.4 s | 275.7 and 281.9 s |
| Script job, median run time | 172 and 162 ms | 164 and 168 ms |
| Signal delivery job, median run time | 209 and 190 ms | 183 and 197 ms |
| Timer boundary job, median run time | 134 and 129 ms | 128 and 131 ms |
| Script job, p95 wait to start | 3.71 and 2.24 s | 2.37 and 2.84 s |
| Connections taken, all clients | 44,790 and 47,537 | 40,814 and 40,378 |

- **No gain.** About one connection fewer was taken for each job, an eighth of all the run's, and nothing else moved beyond the difference between two runs of one build: as many jobs, the same run times, the same PostgreSQL time, and 2–3% more Worker processor time for each job. The first run of the series, of step 4's build, had the longest waits; the second run of that build equals the trial's.
- **Why.** Half of this load's jobs are timer jobs, which take one connection as they are. For the others a job's work is about 40 commands in two to four transactions, beside which one or two connection resets are small; an API request before step 4 took five connections more than it needed for half as many commands.
- No case failed and no deadlock or rollback occurred in any run.

**What stays.**

- The per-job count, as a budget at today's numbers: `VerifyAsync` holds every job of the 54 scenarios to its kind's connections (1; 2 for a call's messages; 3 for a multi-instance script item; 4 for a script or REST job; 11 for a signal delivery). `FLOWBIT_JOB_PROFILE` names a file that lists every job of a run with its counts.
- A check in the REST-job scenario: while a job waits for its REST call's answer, no session of the database is in a transaction or runs a statement.

**Tests.** The 54 scenarios, the purchase budgets, and `ScopeConnectionTests` pass, 58 tests, with the product code as committed in step 4; the full suite was not run again, because only the test harness changed.

### Phase 5 step 6: statements with nothing to do (2026-12-22)

Implemented on 2026-12-22 and measured on 2026-12-23, as the [plan](#phase-5-fewer-statements-for-each-transition-effort-l-no-migration)'s step 6 (design part 4). No record of the characterization changed.

**What changed.**

- `DefinitionRuntimeFacts`, cached by immutable definition id in `DefinitionRuntimeFactsCache` beside `GatewayTopologyCache`, records what a definition can never need. Each fact about a read is built from the node test the engine applies to the rows that read returns, and the engine's loops now call the same test.
- **Reads left out by the definition:** for claim inheritance (the instance's history, its active tasks, and each task's token), for assignment inheritance, for multi-instance user tasks to initialize, and for inclusive merges to release.
- **The inbox-visibility statement** is left out when the task row the request holds has no visibility condition. `UserTaskRecord.HasInboxVisibilityCondition` is null unless the row's reader set it, and null runs the statement, so a record built elsewhere can never skip the check.
- **Cancellations left out where a token leaves a node:** of timer subscriptions and timer jobs unless the node is a timer event or hosts a timer boundary, and of conditional-boundary subscriptions unless the definition has a conditional boundary. `CancelAttachedBoundaryWaitsAsync` now takes the node the token leaves. The existing skip of signal subscriptions reads its fact from the same cache.
- **Not changed:** instance cancellation, a cancelled gateway scope, terminate and error ends, a boundary that interrupts its host, and the administrative timer action still send every cancellation. They cancel for several tokens or run rarely.
- **Checked skips.** `WorkflowDiagnostics:VerifySkips`, bound in the API and the Worker, runs every skipped statement after all and throws `SkippedStatementException` when a cancellation changes a row, a read would have led to work, or the visibility statement would have hidden the task. Both hosts log a warning at startup while it is on.

**What differs from the plan.**

- The checked mode also verifies the signal-subscription skip, which the plan left as it was.
- Five existing tests assert that a definition without signal waits sends no signal statement. The checked mode sends that statement to verify the skip, so those assertions now leave out the mode's own cancellation; they still refuse every other signal statement.

**Budgets.** Round trips of a purchase request; every request still takes one connection.

| Request | Plain, before | Plain, step 6 | Board vote, before | Board vote, step 6 |
| --- | ---: | ---: | ---: | ---: |
| Start | 51 | 45 | 51 | 45 |
| A task's available flows | 11 | 10 | 11, and 14 for a vote | 10, and 13 |
| Claim | 27 | 26 | 27 | 26 |
| Manager's approval | 90 | 70 | 76 | 65 |
| Board votes | – | – | 35 and 81 | 34 and 65 |
| Budget confirmation | 59 | 52 | 61 | 54 |
| Supplier selection | 78 | 68 | 80 | 70 |
| Order | 48 | 44 | 50 | 46 |
| The whole request | 482 | 430 | 644 | 582 |

- Inbox searches, the task-management search, the assignment, and the instance detail are unchanged.
- Of the plain request's 52: 31 cancellations, which leaves the 4 statements of the one token move that has a timer to cancel; 9 visibility checks; and, by elimination, 12 reads of the active tokens for inclusive merges. The showcase has claim and assignment inheritance and a multi-instance task, so those three reads stay for it.

**Checked runs.** Each with `WorkflowDiagnostics__VerifySkips=true` in the test process, which the hosts inherit.

| Run | Result | Skips |
| --- | --- | --- |
| Full suite | 6,826 of 6,831 | 30,569 verified; 2 refused, both in the tests that plant a wrong skip |
| Browser smoke suite | 157 of 157 | The API's log shows the mode on and no refusal |
| Browser acceptance suite, with Workers | 193 of 193 | Every stack's API and every Worker log shows the mode on and no refusal |

- The 5 failures of the full suite were the signal-statement assertions above. After the change they pass with the mode on and off; the whole suite was not run a second time with it on.
- `FLOWBIT_SKIP_PROFILE=<file>` makes the test process write the counts and each refusal as it exits, which is where the full suite's figures come from. The browser suites' hosts are separate processes, so their evidence is the startup warning and the absence of `SkippedStatementException` in their logs.
- **The full suite with the mode off:** 6,831 of 6,831.

**Tests.**

- **New:** `SkippedStatementTests`, 8 tests. The facts follow a definition's nodes. A token that leaves a task without a timer boundary sends no cancellation, and one that leaves a task with a timer boundary cancels the subscription and its job. A definition with a conditional boundary still cancels its subscription. A version change is refused while the timer boundary or the conditional boundary of an open subscription is missing. A task without a visibility condition skips the check, and a task whose condition is false is still hidden from its flows and its action. With the mode on, a timer subscription planted on a token that rests on a task without a timer boundary fails the action, and with it off the action succeeds and leaves the row; facts that deny a definition's claim inheritance fail the start and action that would have inherited; an ordinary run verifies at least ten skips and refuses none.
- **Characterization:** all 54 scenarios matched their records, with the mode off and on.
- `PurchaseRequestBudgetTests` pins its host to the mode off, because the mode sends what the budgets leave out. `DefinitionPlanCacheEvictionTests` covers the new cache.

**Rate.** Runs of each build at 8 users for 180 seconds on `perf_p5`, in alternation, with the pool at 60, the database vacuumed before each run, API only. The build before is step 5's, `b45b94b`, whose product code is step 4's.

| Round | Step 5 | Step 6 |
| --- | ---: | ---: |
| 1 | 6.21/s | 6.87/s |
| 2 | 6.26/s | 4.88/s, disturbed |
| 3 | 5.56/s, disturbed | 6.80/s |
| 4 | 6.27/s | 6.82/s |
| 5 | 6.34/s | 6.87/s |
| Mean of the four undisturbed runs | 6.27/s | 6.84/s (+9.1%) |

- **Two runs were disturbed.** From the middle of round 2's second run to the end of round 3's first, about five minutes, something outside the test used processor time: in both runs the machine was 95–98% busy while the API and PostgreSQL used about their usual time for each request, and no session waited on a lock. What it was is not known. Rounds 4 and 5 were added for that reason, and the mean leaves the two runs out.
- **Statements:** PostgreSQL counted 731 for each purchase request, against 785, in every run. The 54 fewer equal the budgets' 52 and 62 at the load test's 20% share of board votes.
- **Processor time for each purchase request,** means of the four undisturbed runs: the API 208.9 ms against 193.9 ms (−7.2%), PostgreSQL 197.1 ms against 183.2 ms (−7.1%), and Docker's network backend 67.5 ms against 60.5 ms (−10.4%). The machine was 94–97% busy.
- No request failed and no deadlock or rollback occurred in any of the ten runs.
- **Not measured:** the Worker's jobs, which take the same paths when a token moves. Step 8 measures 300 timer users with 8 signal users for both builds.

### History slows every transition

From [months of history](../deployment.md#months-of-history):

- **The cause found.** `gateway_executions` has only partial indexes on `InstanceId`, for active rows. `ListGatewayExecutionsAsync` and the branch read beside it in [WorkflowRuntimeRepository.cs](../../Flowbit/src/Flowbit.Infrastructure/Repositories/WorkflowRuntimeRepository.cs) read all of an instance's gateway executions, so each read scans the whole table. A purchase request made about five of each.
- **Its cost.** One read took 114 ms after 100,000 completed requests and 320–400 ms after a million. That is 1.2 seconds of the 3.4 seconds each request took at 100,000, and 3.8 of the 6.1 seconds at a million.
- **What an index should give.** Without those reads, the same arithmetic gives about 3.5 purchase requests per second on both databases. This is an estimate; the index has not been tried.
- **No other table showed it.** After the 100,000-request run, `pg_stat_user_tables` showed heavy sequential reads on `gateway_executions` only, apart from two settings tables of a few rows.
- **Other reads slowed too.** A completed instance's detail took 21–26 ms on a small database, 65–68 ms at 100,000, and 128–149 ms at a million.

### Open work slows inboxes and polling

From [many open tasks](../deployment.md#many-open-tasks):

- **The inbox reads all open work.** The inbox statement, built by `BuildInboxWhere` in the same file, reads every active task the actor's roles could match and every running instance, and only then applies the assignee and claim rules; then it counts and ranks the result. The count and the page each do this. At 250,000 open tasks every inbox took 3.2–3.8 seconds, and at 150,000 an empty one took 1.1 seconds.
- **JIT costs most of that.** Past about 100,000 open tasks PostgreSQL compiled the inbox statement on every call, about 0.75 seconds each. With `jit = off` inboxes took 0.85–1.2 seconds.
- **On top of history it is far worse.** With 32,625 open requests on a million completed ones, a manager's inbox of 327 tasks took 57 seconds, with JIT on or off. The statement's generic plan reads all 4.6 million task rows, though its filters alone found the 327 tasks through the indexes in 0.19 seconds. The plan of the call that ran was not captured.
- **Task management counts everything.** Its first page counts every open task the manager may see, joined to its token and instance: 6.4 seconds at 250,000 open tasks and 48 seconds on the combined database.
- **Transitions do not slow down.** Without the inbox reads, purchase requests ran at 3.76 per second on 250,000 open tasks.
- **The Worker scans its queue.** Its wake-up query in [WorkflowJobRepository.cs](../../Flowbit/src/Flowbit.Infrastructure/Repositories/WorkflowJobRepository.cs) reads every queued job on each poll, because the only index on the due time leads with the queue class and priority: 128 ms on average with up to 150,000 future timer jobs, about 30% of one processor of PostgreSQL time with nothing due. The queue statistics statement (`GetQueueStatisticsAsync`) reads the same rows and averaged 97 ms, then 276 ms as the queue grew.

### Wide searches and retention

- **Wide searches time out.** On a million completed requests, an instance search filtered by a variable took 4.4 seconds, the first page of running instances 6.3 seconds once 32,625 were running, and a node-execution search over 1.37 million visits passed the API's 30-second command timeout and returned `500`. Searches narrowed to a business key or one instance stayed fast.
- **Retention clears about 480 instances a day.** [RetentionRepository.cs](../../Flowbit/src/Flowbit.Infrastructure/Repositories/RetentionRepository.cs) removes one finished instance in a batch and stops a category after 20 batches or 30 seconds. A run removed 288 history rows, 172 node visits, 8 variable rows, and 5,000 completed jobs, and took about 90 seconds.
- **The retention preview failed.** It passed its 5-second statement limit on the history database and returned `500`.
- **Docker's default shared memory fails parallel queries.** With 64 MB of `/dev/shm`, large queries failed with `53100`; the runs then used `--shm-size=1g`. The Compose stack sets no `shm_size`.

### External calls, webhooks, and replicas

- **A synchronous REST call holds its transaction** ([REST service tasks](../deployment.md#rest-service-tasks)). With 1-second calls and 64 users, up to 54 of the API's 60 connections waited idle inside a transaction. A Worker job holds none, but one Worker finished only about 5 one-second calls per second, because it runs 6 at once.
- **Webhooks** ([webhooks](../deployment.md#webhooks)). Capture and fanout cost 6–11% of purchase throughput with 1 to 100 subscriptions, and 6–10% of concurrent starts. With delivery on beside the load, throughput fell 20%. [INT-02](int-02-webhook-verification-follow-ups.md#performance-package-a-2026-11-27) measured delivery again with no other load. One subscription received 25.7–26.1 per second and ten 110.8–111.8, which meets its targets; the rates of 22.6 and 94.7 had been measured beside the load. INT-02 left two observations for the user to place: finalize's lock on a subscription's dispatch-state row is most of a delivery's database time, and two thirds of the acquisitions with one subscription find nothing. It also found the [capture lookup](#webhook-capture-depends-on-subscription-statistics) below, which the user placed here on 2026-11-27.
- **Replicas are correct, not faster here** ([several processes](../deployment.md#several-api-and-worker-processes)). Two APIs and two Workers ran every case with no job done twice and no deadlock, also when one Worker was killed. On four processors a second Worker shortened job waits but did not raise throughput.

### Webhook capture depends on subscription statistics

Found on 2026-11-27 by [INT-02](int-02-webhook-verification-follow-ups.md#the-1000-child-commit-measured), at commit `e1ffd38`, and placed here by the user the same day. Nothing is changed yet.

- **What it is.** Every capture trigger calls `flowbit.lifecycle_event_targets(event_type, workflow_key)` once for each event it records. The function is defined in the migration `AddOutboundLifecycleWebhooks`. It joins `webhook_subscriptions` in state `active` to `webhook_subscription_revisions` through `CurrentRevisionId`, and returns the matching revision ids.
- **What goes wrong.** Statistics taken while most subscriptions were paused, as right after creating them, make the planner expect one active subscription. It then joins in a nested loop that reads every revision row for each active subscription, testing the event-type array of each.
- **Its cost.** In one database with 100 active subscriptions and 100 revision rows, 1,001 calls took 952–1,011 ms in psql. After `ANALYZE` they took 51–56 ms, with a hash join. Inside the triggers, `pg_stat_user_functions` charged the function 0.97 ms a call.
- **It needs a small table.** With 200 subscriptions in the table, 100 of them archived, the same stale statistics gave an index lookup for each active subscription: 124–137 ms, against 81–84 ms after `ANALYZE`. The slow plan appears when the estimate is wrong and the revisions table is small enough that the planner scans it. Fewer than 100 active subscriptions were not measured.
- **The effect on a large commit.** A 1,000-child multi-instance task's commits took 1.3–1.4 seconds to start and 1.4–1.8 seconds to stop, against about 0.46 and 0.37–0.41 seconds once the statistics were current. Without subscriptions they took 0.30 and 0.21 seconds. Every captured event pays the same cost, not only large commits.
- **How long it lasts.** Until autovacuum analyzes `webhook_subscriptions`, which needs 50 rows plus a tenth of the table changed since the last analysis. In the runs that took about a minute. A deployment that changes fewer rows than that keeps the slow plan.
- **The other lookup is not affected.** `flowbit.lifecycle_capture_wanted` joins the same tables in an `EXISTS` that stops at the first match. It cost 0.02 ms a call in the slow state.
- **Today's mitigation.** The [deployment guide](../deployment.md#webhooks) tells operators to run `ANALYZE flowbit.webhook_subscriptions, flowbit.webhook_subscription_revisions;` after creating or resuming many subscriptions. The load test's `--mi-commit` analyzes after each change of its subscriptions, so it measures only the steady state.

### Statements for one purchase request

Measured with `pg_stat_statements` over 300 purchase requests at 8 users (6,780 HTTP requests, 3.79 purchase requests per second). The counts are statements the application sent; another 85,800 ran inside triggers and foreign-key checks.

| Statement | For one purchase request | Share of execution time |
| --- | ---: | ---: |
| All | 908 | 100% |
| `SELECT` | 392 | 17% |
| `DISCARD ALL` | 223 | 13% |
| `UPDATE` | 95 | 22% |
| `INSERT` | 81 | 36% |
| `SAVEPOINT` and `RELEASE` | 62 | under 1% |
| `BEGIN` and `COMMIT` | 32 | under 1% |

- **Connection resets.** Npgsql sends `DISCARD ALL` each time a pooled connection is reused. An HTTP request took a connection from the pool about 10 times.
- **Repeated reads.** One purchase request read the instance row by ID 30 times, the user-task row 30 times, and the execution-token row 28 times, across its 7 or 8 writing requests.
- **Many small saves.** One purchase request created 31 savepoints. No code creates a savepoint itself; EF Core adds one around each `SaveChanges` inside a transaction. So a transition saves in many small steps, and most inserts and updates travel one row at a time.
- **Writes that cost most.** Inserting `node_executions` rows took 9% of execution time (13 rows, 1.3 ms each), `instance_variables` 8%, `instance_history` 5%, and the flow-evidence tables 6%. `UPDATE workflow_instances SET "UpdatedAt"` ran 14 times.
- **Statements that may have nothing to do.** Bulk updates that cancel conditional-boundary subscriptions, timer subscriptions, and jobs each ran 11 times for one purchase request, whatever the node had. The showcase has one timer boundary and no conditional boundary. Signal subscriptions already skip their statement when the definition has no signal wait.
- **Execution is the smaller part.** Statements executed for 58 seconds of a 79-second run, while PostgreSQL used about two processors in the equivalent recorded run. The rest is work around each statement, such as parsing and planning, which the next table confirms.
- **Measured again.** The [phase 5 evidence](#phase-5-evidence-2026-12-20) repeats this profile on the build with phases 1 to 4 and traces one purchase request statement by statement. The application sends the same reads and writes; a reset is now seven statements, and the round trips, 541 for one request, are where its time goes.

### Connection settings tried

Purchase requests at 8 users, 300 for each run, on one small database. Only the API's connection string changed.

| Connection string | Purchase requests per second | **Approve**, median |
| --- | --- | --- |
| `Maximum Pool Size=60` | 3.38, 2.03, 3.62, 2.89, and 3.79 in the profiled run | 363–494 ms |
| plus `Max Auto Prepare=200;Auto Prepare Min Usages=2` | 4.90, 4.90, 4.82 | 283–285 ms |
| plus `No Reset On Close=true` | 5.06, 5.00, 4.99 | 273–283 ms |

- Preparing statements gave about 30% and steadier runs. Two of the runs without it stalled for 6 to 8 seconds; the cause is not known. In the 8-hour run of 2026-11-26, also without it, no request took longer than 3.6 seconds.
- Skipping the reset added about 3%, because Npgsql already sends a lighter reset once a connection has prepared statements. It is not worth the risk of session state reaching the next request.
- None of these settings was tried on a large database.

### The Worker

300 timer users and 8 signal users with the Worker's default 8 slots. The last column had automatic preparation on the API and the Worker; its API also had `No Reset On Close=true`.

| Measure | Without preparation, two runs | With preparation |
| --- | --- | --- |
| Timer jobs began after due, p50 / p95 | 0.05 / 0.19 s and 0.05 / 0.18 s | 0.03 / 0.13 s |
| Script jobs began after due, p50 / p95 | 6.6 / 8.5 s and 3.9 / 7.9 s | 0.29 / 1.12 s |
| Signal deliveries began after due, p50 / p95 | 1.2 / 7.9 s and 1.0 / 5.9 s | 0.30 / 1.13 s |
| Signal cases per second | 0.43 and 0.58 | 1.44 |
| Timer boundary job ran for, median | 191 and 182 ms | 147 ms |
| Reminders fired before their task closed | 1,769 of 1,923 and 1,280 of 1,311 | 1,314 of 1,314 |

- **Job picking is expensive.** The query that ranks due jobs ran 29 times a second while about 20 jobs a second finished. It was the second most expensive statement in the database, at 7% of execution time.
- **Timers are picked first.** `LeaseRunnableAsync` in `WorkflowJobRepository.cs` leases `control` jobs with every free slot, then gives `activity` jobs what is left. [JobDispatcher.cs](../../Flowbit/src/Flowbit.Worker/JobDispatcher.cs) caps activity jobs at `ActivityConcurrency`, which keeps two slots for control jobs, and reserves none for activity jobs.
- **Slots were idle while jobs waited.** In the runs without preparation, the job counts and run times account for about four of the eight slots. The Worker was slow to pick jobs, not short of slots, which is why faster statements helped so much.
- **Past capacity the order matters.** With 600 timer users and 16 slots, timer jobs began 7 to 11 seconds late and activity jobs 2 to 3 minutes late. That run did not have preparation.
- **Measured again.** The [phase 4 evidence](#phase-4-evidence-2026-12-18) repeats these runs on the build with phases 1 to 3, and says how much of the wait comes from the ranking query, from one round at a time, and from control jobs first. The [phase 4 results](#phase-4-results-2026-12-18) say what the phase changed: a round leases in four round trips, and a share of the slots goes to activity jobs first.

### Other findings

- **Pool size.** The data source is built from the connection string in [ServiceCollectionExtensions.cs](../../Flowbit/src/Flowbit.Infrastructure/DependencyInjection/ServiceCollectionExtensions.cs), which sets no pool size or preparation. Npgsql's default of 100 connections for each API process equals PostgreSQL's default `max_connections`. `compose.yaml` passes the same connection string to the API and the Worker.
- **Storage.** A completed purchase request added 50–54 KB and about 100 rows. `node_executions` was the largest table at about 1.7 KB a row, because each row carries its role and node snapshots; at a million requests it held 19 of the database's 48 GB.
- **A long run.** The 8.1-hour run of 100,000 requests had no failure, deadlock, or rollback. Its slowest request took 3.6 seconds, and one 30-second stretch, seven hours in, ran at about half the rate around it.

### What the runs do not show

- **No fix is measured.** The index's effect is arithmetic, and the inbox's 57 seconds has no captured plan.
- **The large data is uniform.** The million requests are nine copies of one run, the open tasks sit at two steps, and old instances have the highest ids, which real data does not.
- **One machine, one run each.** Every process shared four processors, and no configuration was repeated.
- **The Worker figures predate EVENT-04G.** The leasing statements changed after the runs, so the Worker table and the polling times are measured again before phase 1 compares with them.

## Builds on

- The [lifecycle load test](../../Flowbit/tools/LifecycleLoadTest/README.md): its `--database` report, read probes, `--park-at`, and `sql/copy-history.sql`, which builds the history database from 100,000 real requests in 26 minutes.
- `pg_stat_statements` and `pg_stat_user_tables`, for the statement profile and for tables read by full scans.
- The indexes `user_tasks` already has for an actor's own work: by lowercase assignee, by lowercase owner, and a GIN index on roles.
- The retention preview's `isLowerBound` field, and the [retention](../deployment.md#retention-and-backup) categories, protections, and Worker cleanup.
- `IX_workflow_instances_FinishedAt_Id`, the index on finished instances by finish time, which retention's scan does not use yet, and the `("InstanceId", "Id")` index that each history table has.
- The Worker's acquisition telemetry (`RecordAcquisition`) and its startup warning for a pool below `MaxConcurrency` plus 8.
- The Worker's fairness key and `MaxPerInstance` rule, and their lease tests.
- The definition check that already skips signal-subscription statements (`SignalEventRules.HasSignalWaits`).

## Open questions

Grouped by phase on 2026-12-07. A question that a step answers does not hold its phase back. A decision is needed before the step named with it.

Phase 1, which can start with these open:

All six were answered on 2026-12-07; [phase 1 results](#phase-1-results-2026-12-07) has the measurements.

- **Does the index restore the rate?** Step 1 answers it: create the index by hand on the history database and measure before anything else. If the rate stays low, what is the next cost? *Answered: yes, from 1.38 to 3.73 purchase requests per second, and no other table an instance owns was read by full scans.*
- **Building the index.** Step 1 records the build time and whether writes waited, and that decides step 2. Does a plain `CREATE INDEX` hold writes too long on a large live table, or must it be built `CONCURRENTLY` in a migration of its own that runs outside a transaction? *Answered: concurrently, in a migration of its own. On 2 million rows a plain build took 2.6 seconds and held up to 6 sessions; a concurrent one took 3.7 seconds and held none.*
- **Where to turn JIT off.** A decision, needed before step 3. In the connection string (`Options=-c jit=off`), applied by the data source, or only documented as `ALTER DATABASE ... SET jit = off`? Step 3 also measures whether any Flowbit statement runs faster with JIT on. *Decided by the user: the data source applies it unless the connection string sets `jit` itself.*
- **Prepared statements on large tables.** Step 6 answers it with the read probes. After a few uses PostgreSQL may keep one generic plan for a prepared statement. Is that plan as good as a fresh one for the inbox and the searches, or do those statements need `plan_cache_mode = force_custom_plan`? *Answered: on the history and combined databases no probe was slower with preparation, but on the open-task database generic plans made a manager's inbox 17% slower and the node-execution search over a day 72% slower. Forcing custom plans everywhere cost about 17% of purchase throughput, and forcing them for the inbox alone 5–17%, because every task action reads it. The user decided on 2026-12-08 that only the node-execution search forces them, through `CustomPlanScope`; the inbox's 17% stays for phase 2.*
- **Prepared statements and migrations.** Step 6 answers it. Does a host that outlives a schema change fail with `cached plan must not change result type`? Which upgrades already stop every host, and what should the others do? *Answered: yes, once for each affected statement and pooled connection, when a migration changes a returned column or adds a column to a table read with `*`; an index changes nothing. The deployment guide tells operators to stop or restart hosts around such migrations, or to run without preparation through them.*
- **Connection poolers.** Only the user can answer, and step 7 needs the answer. Does any deployment put a transaction-mode pooler in front of PostgreSQL? Prepared statements need care there, so the answer decides whether preparation may be a default in code or only a documented connection-string value. *Answered by the user: no deployment does, so preparation is a default of the data source. On 2026-12-08 the user asked what PgBouncer would need. The only code change was to make the node-execution search's plan setting transaction-scoped; the [deployment guide](../deployment.md#database-connections) now gives the settings for each pool mode: PgBouncer 1.21 or later with `max_prepared_statements` in transaction mode, or `Max Auto Prepare=0` with an older one; JIT turned off for the database where the pooler drops the `options` startup parameter; and the Worker and migrations on direct connections. None of it was measured behind a pooler.*

Phase 2, each needed for its design:

All four were answered on 2026-12-09; [phase 2 evidence](#phase-2-evidence-2026-12-09) has the measurements.

- **Why 57 seconds?** Step 1 answers it. What plan did the inbox statement run with on the combined database, and why did the planner not start from the actor's own tasks? *Not answered, and no longer needed: the 57 seconds could not be repeated, and that plan was never captured. The planner cannot start from the actor's own tasks with the current statement, whatever the plan; the new statement selects them first through indexes.*
- **Exact totals.** A decision. Inboxes, task management, and searches return an exact total today, and counting is much of their cost. Keep it, cap it, or make it optional? Any change is an API contract change. *Decided by the user: totals stay exact. Every target was reached in a prototype with an exact total.*
- **Searches that cannot finish.** A decision. Which limit applies, and what does the caller get: a `400` that asks for a narrower search, or a partial page? *Decided by the user: a search that passes its limit, 15 seconds by default, returns `400` with the code `search_too_broad`.*
- **Role pools.** Raised on 2026-12-07. Selecting an actor's own tasks first narrows an assignee's or a claimant's inbox, but every task of a role pool matches by role. Can the Finance pool's first page of 50,000 meet 500 ms while its total stays exact, or does that target depend on the decision on exact totals? *Answered: yes. A prototype returned the page and the exact total in 350–375 ms. The time grows with the pool, about 7 ms for each 1,000 tasks, so a pool of 500,000 would take about 3.5 seconds.*

Phase 3. Both design questions were answered on 2026-12-11; the [phase 3 evidence](#phase-3-evidence-2026-12-11) has the measurements.

- **Retention's budget.** Why one instance in a batch and 20 batches in a run? Which of these protect running work, and which can grow with the backlog? *Answered: the instance's lock protects running work and stays. One instance in a batch is how the position is stored, 20 batches is a fixed cap on retention's writes, and the hourly run is a schedule; all three can grow. The busy check, the short transaction, its limits, and the pause between batches protect running work and stay.*
- **Retention on real data.** Old instances had the highest ids in the copied database. Did that slow each batch, and what does a run remove when old instances have the lowest ids? *Answered without the option in `copy-history.sql`. The order slows the first statement of each scan, not each batch: 6.4 seconds here, over the limit, against 1.8 ms among the old instances. With the lowest ids oldest, a first scan removes 20 instances a run from the start, and each later scan visits again every instance that still has rows. The plan's scan reads instances by finish time, so it depends on neither.*

Three decisions were the user's before phase 3 started. All three were decided on 2026-12-11, each as proposed:

- **Where the rate is measured.** Retention with a 240-day policy removes the history of the 201,464 oldest requests. On the kept combined database, phase 2's node-execution probes of windows before 2026-04-15 then find fewer visits, so later phases could not repeat them. A copy of the database needs another 49 GB. *Proposed: a copy if the disk has room, the kept database otherwise. Decided: the kept database; the Docker disk had 17 GB free.*
- **`UpdatedAt` of a pruned instance.** Retention sets it today, so the default instance list leads with instances that retention has just pruned: for about 12 hours while the test backlog clears, and for a few thousand instances a day after that. Keep it, or stop moving it? Stopping changes a tested contract: reactivation and the instance diagram read `UpdatedAt` as the instance's revision. *Proposed: keep it in this phase, say so in the [Flowbit.Ui guide](../ui-guide.md), and decide separately if it bothers users. Decided: keep it.*
- **A position in the status.** The plan adds one field to the retention status and one line to the Retention page: the finish time up to which a category has removed history. Nothing in the criteria asks for it; without it nobody can see whether retention keeps up. *Proposed: add it. Decided: add it.*

Found by phase 3's measurements, on 2026-12-12, and needing a decision:

- **Vacuuming `user_tasks`.** Phase 2's open-pool indexes keep an entry for every task that left a pool until a vacuum removes it, and autovacuum starts on a table of 5 million tasks only after a million dead rows. Between vacuums every pool inbox reads the dead entries: after 50,000 purchase requests, 45 ms for an empty pool instead of 0.09 ms, and the purchase rate fell from 4.90 to 3.92 per second. Three ways out: a migration that sets a lower `autovacuum_vacuum_scale_factor` (or a fixed `autovacuum_vacuum_threshold`) on `user_tasks`, only a deployment-guide recommendation, or an inbox statement that reads the pool through an index whose entries leave with the task. *Proposed: the migration, with a scale factor of 0.01, measured with the same 3 hours of purchase runs; it is a small item of its own, outside phase 3. Decided: the user asked for it on 2026-12-12, and the proposed migration was taken; see [vacuuming `user_tasks`](#vacuuming-user_tasks-2026-12-12).*

Phase 4. Its design question was answered on 2026-12-18; the [phase 4 evidence](#phase-4-evidence-2026-12-18) has the measurements.

- **The Worker's idle slots.** Is the wait in the ranking query, in running one acquisition round at a time, or in picking control jobs first? Measure with the acquisition telemetry before choosing a design. *Answered: in all three, in this order of weight.*
  - *One round at a time costs the most. A round took 30–40 ms for about eleven round trips, so only 5.2 of the 8 slots ran a job while 1,600 jobs were due.*
  - *Control jobs first is why the wait falls on activity jobs: with 600 timer users no activity job ran in 60–63% of the samples in which one was due.*
  - *The ranking query costs little until a backlog builds, then grows with it: 4.4–4.8 ms on average with 600 users, and 27 ms at 10,000 due jobs.*

Two decisions were the user's before phase 4 started. Both were decided on 2026-12-18, each as proposed:

- **Cheaper rounds in this phase.** The outline had the share, a bound for the ranking query, and the review of the slot defaults. The evidence says that the share alone only moves the wait from activity jobs to timers, because the Worker runs about five of its eight slots whatever the order. *Proposed: add the round of four round trips, design part 1 of the [plan](#phase-4-the-workers-job-picking-effort-m-no-migration), to this phase. It is most of the phase's risk, because it rewrites how a lease is written. Left out, the two targets for timer and activity jobs are unlikely to hold together. Decided: add it.*
- **A share for activity jobs.** Reserve slots with a new option, or alternate which class is picked first? What happens to deployments that tuned `ActivityConcurrency`? *Proposed: a new option, `FlowbitWorker:GuaranteedActivityConcurrency`, which is half of `ActivityConcurrency` rounded up when unset, 3 of the 8 slots at the defaults, and which keeps today's order at 0. It holds no slot empty: activity jobs are only picked first while fewer of them run than the option says. An overloaded Worker at its defaults then starts timers later than today, so that scripts, service calls, and signal deliveries start at all. Decided: the option, with that default. The alternatives were:*
  - *A default of 0. Nothing changes until a deployment sets the option, and the criteria are then not met at the defaults.*
  - *Alternating the two classes. It needs no option, gives each class about half of the slots under a backlog, and cannot be tuned.*

One decision came back to the user after phase 4's measurements, as its plan's risks said it would:

- **The default share after the runs.** No share met both timing criteria. With 300 users no run kept its timer jobs within 0.3 seconds at p95: intermediate timer jobs took 0.58–4.4 seconds at every share, and before the phase three of the four timer figures were above 0.3 too. With 600 users only a share of 4 brought signal deliveries within 5 seconds at p95, while timers then began 20–21 seconds late at the median; at 3 the deliveries took 31–35 seconds and timers 7.6–7.9. The machine was 93–96% busy, so the share only chooses which class waits; see the [phase 4 results](#phase-4-results-2026-12-18). *Proposed: keep 3, because no class then waits minutes and at 300 users every wait stays within seconds, and record both criteria as not met with this cause. Decided on 2026-12-18: keep 3.*
- **Dead entries that no scan skips.** Found on 2026-12-18 by the runs that followed. The round's checks for exhausted and expired leases took 0.3–0.9 ms in the morning and 2–8 ms in the evening, in both builds, and set most of a round's time. Each job that leaves `running` leaves an index entry until the next vacuum. PostgreSQL normally marks such an entry dead the first time a scan passes it, but not here: the job's row was locked in the job's transaction and saved in EF's automatic savepoint, so the replaced row version carries a multixact, and a scan never marks such a version's entries dead. Every round read them all again, and autovacuum waits for 20% of the table, so the wait grows with the job table. Three ways out: save the five changes of a job's state without the savepoint, in this phase; record it and change every save in phase 5; or vacuum the job table sooner with a migration, which limits the dead entries without removing their cost. *Proposed: the first, because the round is this phase's subject and it needs no migration. Decided on 2026-12-19: the first; see the [phase 4 results](#phase-4-results-2026-12-18).*

Phase 5. Its three design questions were answered on 2026-12-20; the [phase 5 evidence](#phase-5-evidence-2026-12-20) has the measurements.

- **Repeated reads.** Which reads may be reused inside one transaction? A row read before its `FOR UPDATE` lock must be read again after it. *Answered: that rule stays, and two more follow from the trace. After the lock, the tracked row is the row. A list read without tracking may be used again only while the transaction has saved nothing since. The repeats the trace found need no cache: a caller passes on what it holds. They are the position that `LoadVariablesAsync` reads again to find the definition, the task read twice before its lock, the id of a task's visit, and the full detail read for an acknowledgement.*
- **Fewer saves.** Does combining `SaveChanges` calls change the lock order, the order the commit-time triggers see, or what an error boundary keeps when a script fails? *Answered: it can change what the triggers see, and it is not needed. EF already sends each save as one batch, so merging the saves of successive routing steps would remove an estimated 15 to 20 of a purchase request's 541 round trips. It would also turn two updates of one row into one, or an insert and an update into one insert, and the capture triggers fire for each change of a row. The plan merges no saves across a statement that reads. What an error boundary keeps does not depend on a savepoint: the engine validates a whole batch before it stages a write, and catches only its own errors.*
- **Savepoints.** Does any path depend on EF's automatic savepoint to continue a transaction after a failed save? *Partly answered on 2026-12-19: the job enqueue and the saves of timer and conditional-boundary subscriptions catch a duplicate and read the existing row in the same transaction, so they need it; the saves that report a taken name end their transaction with a conflict. The five changes of a job's state did not and no longer use it. Elsewhere a save after a `FOR UPDATE` lock still leaves a multixact on the rows the transaction locked; phase 5 should check which of their indexes a scan reads often. Answered on 2026-12-20: those three saves are the only ones. Every `catch` of a database error in the source was read: six repository saves turn a unique violation into a conflict and leave their transaction, retention's two catches follow a rollback, and the engine catches domain errors only. The multixacts are on the rows every transition locks: 192 of 193 replaced versions of task, token, and instance rows carried one. What the scans of their indexes then read was not measured; the plan's step 3 measures it.*

Three decisions were the user's before phase 5 started. All three were decided on 2026-12-20, each as proposed:

- **How far to go.** What throughput is enough? Phase 5 is the costly one, and its target should come from a real deployment's needs. *Proposed: the four parts of the [plan](#phase-5-fewer-statements-for-each-transition-effort-l-no-migration): one connection for a request, no automatic savepoint, no statement with nothing to do, and no repeated read. Counted from the trace, they take a plain purchase request from 541 round trips to about 340 and from 1,582 statements to about 600; the rate criterion asks for 15%. None of them changes the order of two writes. Decided: the four parts. The alternatives were:*
  - *Only the connection and the savepoints. About half the statements and a tenth of the round trips go, with two small changes and no change to any read or cancellation.*
  - *Everything in the outline, with merged saves and one write of `UpdatedAt` in a transaction. It adds 15 to 20 round trips to the saving, through the one change that can alter what the capture triggers record.*
- **Savepoints for every context.** *Proposed: `AppDbContext` turns automatic savepoints off in every host, and the three saves that go on after a duplicate ask for one. A later save that must survive a database error then has to ask too, and `AGENTS.md` will say so. The alternative keeps the default and turns the savepoint off save by save, as phase 4 did for five job saves: nothing unknown can break, but every save added later pays two round trips and leaves multixacts until someone notices. Decided: off in every host.*
- **Skips that rely on what is stored.** *Proposed: the cancellation of timer subscriptions and timer jobs is skipped when the node a token leaves is not a timer catch and has no timer boundary, after the checked run of step 6 has passed with every skip still executed and verified. On the showcase that skips 31 of 35 cancellation statements. The alternative skips by the definition only, as signal subscriptions are skipped today: 11 of 35 on the showcase, because it has one timer boundary. Decided: by the node, once the checked run has passed.*

Later phases:

- **Stalls.** What caused the 6-to-8-second stalls in two runs without preparation: checkpoints on the Docker disk, or something in Flowbit? *Not answered. The rate runs of 2026-12-20, with preparation, showed none: their slowest request took 1.1 seconds.*
- **Synchronous REST calls.** Should saving warn about a service task without `asyncBefore` whose timeout is long?
- **The capture lookup.** Which fix should it get?
  - Rewrite `lifecycle_event_targets` so that no row estimate can multiply its work, for example by reading each active subscription's current revision through its primary key.
  - Or refresh the statistics when subscriptions change state.
  - Or both.

  Should it ship with phase 1, or on its own?

  Proposed on 2026-12-07 and not yet agreed: the rewrite, because refreshed statistics can go stale again, shipped on its own after phase 1, because the function runs inside every captured commit.

## Plan

Each phase ends with its figures recorded on this page and in [Capacity planning](../deployment.md#capacity-planning).

### Status by part

Set on 2026-12-07, updated on 2026-12-09 when phase 2 was planned and then implemented, on 2026-12-11 and 12 when phase 3 was planned, implemented, and measured, on 2026-12-18 when phase 4 was planned, on 2026-12-19 when it was implemented and measured, and on 2026-12-20 when phase 5 was planned. Phases 1 to 4 are implemented, and phase 5 has its plan. The steps under phase 6 are an outline, and that phase needs the parts of a [written plan](README.md#writing-a-plan) that apply to it before its work starts.

| Part | Status | Before work starts |
| --- | --- | --- |
| Phase 1: quick fixes | Implemented | Implemented and measured on 2026-12-07 and 08; see its [results](#phase-1-results-2026-12-07). Two of its criteria are not met and pass to phase 2: inboxes on 250,000 open tasks take up to 1.35 s, not 1.2 s, and with prepared statements the inbox keeps generic plans, by the user's decision. |
| Phase 2: reads at scale | Implemented | Planned and implemented on 2026-12-09, and measured the same day; see its [results](#phase-2-results-2026-12-09). The user chose to move the test databases' timer jobs one year later. Three changes went beyond the plan, each because a measurement asked for it: task distribution's statements, the multi-instance condition of task management, and the Worker's lease statement for queued jobs. |
| Phase 3: retention | Implemented | Planned on 2026-12-11 from the [phase 3 evidence](#phase-3-evidence-2026-12-11), agreed by the user with all three decisions as proposed, implemented the same day, and measured on 2026-12-11 and 12; see its [results](#phase-3-results-2026-12-12). One addition went beyond the plan because a measurement asked for it: the preview answers at once for an empty table. |
| Vacuuming `user_tasks` | Implemented | Found by phase 3's measurements, decided by the user on 2026-12-12 as proposed in [open questions](#open-questions), implemented and measured the same day; see [vacuuming `user_tasks`](#vacuuming-user_tasks-2026-12-12). |
| Phase 4: Worker job picking | Implemented | Planned on 2026-12-18 from the [phase 4 evidence](#phase-4-evidence-2026-12-18), which was its measuring step, and agreed by the user the same day with both decisions as proposed: cheaper rounds belong to the phase, and the share is a new option that defaults to half the activity slots; see [open questions](#open-questions). Implemented on 2026-12-18 and 19 and measured on 2026-12-19; see its [results](#phase-4-results-2026-12-18). Three changes went beyond the plan, each because a measurement asked for it: the ranking statement finds the instances at `MaxPerInstance` once, runs with sorting turned off, and the five changes of a leased job's state save without EF's savepoint, which the user chose on 2026-12-19. Five of its nine criteria are met. The two timing criteria are not, by the user's decision to keep the default share at 3, and neither are seven of eight slots in use or rounds of 15 ms with 300 timer users on this machine. |
| Phase 5: fewer statements | In progress | Planned on 2026-12-20 from the [phase 5 evidence](#phase-5-evidence-2026-12-20), which was its measuring step, and agreed by the user the same day with all three decisions as proposed: the phase goes as far as its four parts, savepoints are off for every context, and a cancellation is skipped by the node a token leaves once the checked run has passed; see [open questions](#open-questions). Steps 1 and 2, the budget test, the load test's statement line, and the characterization of transitions, were implemented the same day and change no product code; see [phase 5 steps 1 and 2](#phase-5-steps-1-and-2-2026-12-20). Step 3, saves without EF's automatic savepoints, was implemented and measured on 2026-12-21: 56 round trips fewer for each purchase request and 4.9% more purchase requests a second; see [phase 5 step 3](#phase-5-step-3-no-automatic-savepoints-2026-12-21). Step 4, one connection for each request, was implemented and measured the same day: 21 connections for a plain purchase request against 130, 785 statements against 1,639, and 4.1% more purchase requests a second; see [phase 5 step 4](#phase-5-step-4-one-connection-for-a-request-2026-12-21). Step 5 counted a Worker job's connections on 2026-12-22 and measured a held connection for a job: fewer connections taken but no gain in the run, so jobs are left as they are; see [phase 5 step 5](#phase-5-step-5-a-worker-jobs-connections-2026-12-22). Step 6 left out the statements with nothing to do on 2026-12-22: 430 and 582 round trips against 482 and 644, 6.84 purchase requests a second against 6.27 (+9.1%), and no skip refused by the full suite or either browser suite with checked skips on; see [phase 5 step 6](#phase-5-step-6-statements-with-nothing-to-do-2026-12-22). Step 7 is next. The plan left out two of the outline's steps, merged saves and one write of `UpdatedAt`, because the evidence puts their gain at 15 to 20 of 541 round trips. |
| Phase 6: smaller rows | Not planned | Planned on its own, starting from its own measuring step. |
| Webhook capture lookup | Needs a decision | The choice of fix and of when it ships. Its steps are otherwise complete. |

### Risk to current features

No phase is meant to change what a workflow does, what an API returns, or what a page shows, except where an open question above decides otherwise. That is an intention, not a guarantee, and the risk differs by phase:

| Phase | Risk | What could go wrong | What contains it |
| --- | --- | --- | --- |
| 1. Quick fixes | Low | Building an index on a large table can hold its writes. Without JIT, a rare heavy statement over many rows may run slower. A host that keeps running through a schema change can fail on a prepared statement until it reconnects. A deployment behind a transaction-mode connection pooler cannot use prepared statements. PostgreSQL may reuse one plan where a fresh plan was faster, which matters most on a large database. A pool that is too small makes requests wait for a connection. | The index is measured by hand first. The settings are connection-string or database values, so a deployment can turn them off without a new build. The test suites and the probes on the large databases run with them on before they become defaults. |
| 2. Reads at scale | High | The inbox statement carries the rules for who sees a task: roles, assignment, claims, delegation, one item per actor, and visibility conditions. A rewrite could show or hide a task wrongly, or change a count, an order, or a page. A wrong wake-up time could start Worker jobs late. | The existing inbox and search tests, a test that compares the old and the new statements over generated data, and the probes. The Worker still polls on its interval if a wake-up is missed. |
| 3. Retention | Medium | Removing more in a run holds locks longer and writes more, which can slow running work. A mistake could remove a protected row, or history without its pruned marker. A saved position that passes an instance too early leaves its rows forever. | The existing retention tests and protections, the busy-queue check, a test that compares what retention leaves with what the rules allow, and a purchase run beside retention. |
| 4. Worker job picking | Medium | A mistake could starve timer jobs in place of activity jobs, break the one-job-for-each-instance rule, or lease a job without its attempt row. Under overload, timers start later than today because activity jobs take a share. | The change stays inside job leasing. A test compares the new round's choices with those of the round it replaces, the existing lease and fairness tests keep running, and a new test holds a backlog of each class. |
| 5. Fewer statements | Medium as planned; high with merged saves | This phase edits the transaction code of the engine. A reused row can be stale, a skipped cancellation can leave a subscription open, a save that should have continued can fail its transaction, and a request that holds a connection can exhaust a small pool. A combined save could change what webhook capture sees, which is why the plan combines none. | One step at a time, each behind a recorded characterization of what transitions write, a run of every suite with each skip still executed and checked, the lock-order and capture tests, and a rerun of the load test. A step that cannot be shown safe is dropped. |
| 6. Smaller rows | Medium | Moving the snapshots out of `node_executions` needs a migration and changes what the node-activity pages read. | A migration with a backfill, the node-execution API tests, and a browser check of the Activity pages. |
| Capture lookup | Medium | The function runs inside the commit of every captured transition. A mistake could record an event for the wrong subscriptions, miss one, or fail the commit. | The capture tests, a test that compares the old and the new function over generated subscriptions, and the whole-suite producer sweep. |

What is verified so far: phases 1 and 2 are implemented and measured; see [phase 1 results](#phase-1-results-2026-12-07) and [phase 2 results](#phase-2-results-2026-12-09). One phase 1 risk showed: with preparation on, a host that runs through a migration that changes a returned column fails some requests once, so the deployment guide asks for a restart around such migrations. Phase 2's inbox, task-management, and task-distribution statements return what the replaced ones returned over generated data, and its node-execution page what the index walk returned, in tests that compare them. Two phase 2 risks showed in measurement and were handled: the new job index made the Worker's unchanged lease statement read every queued entry, so that statement now reads the clock once, and a business-key inbox read the business key once per candidate selection, so it now reads it once. A third stays: a search that passes the limit only because the cache is cold is refused where it used to finish slowly. Phase 3 is implemented and measured; see [phase 3 results](#phase-3-results-2026-12-12). What it leaves matches a fixpoint of the rules over generated data with batch sizes 1, 7, and 250, and beside the purchase load it cost at most 2.8%, also during an autovacuum of `node_executions`. Its measurements showed a phase 2 risk that phase 2's short runs could not: inboxes slow down between vacuums of `user_tasks`. A migration now has autovacuum vacuum that table once 1% of it is dead, and in 3 hours of purchase runs the inbox no longer slowed; see [vacuuming `user_tasks`](#vacuuming-user_tasks-2026-12-12). Phase 4 is implemented and measured; see [phase 4 results](#phase-4-results-2026-12-18). Its round chooses the jobs that the replaced round chose, in the same order and with the same job and attempt rows, over generated queues, and two Workers completed no job twice. Two of its risks showed as the plan expected: under overload timers start later, and no share met both timing criteria, so the user kept the share at 3. Three costs showed that the plan had not foreseen, and each was removed: the statement for queued jobs rescanned the running jobs for each candidate; with the statistics of a small queue PostgreSQL sorted every queued job for it, a second plan of the kind the risk "one statement, two plans" named; and the statements for exhausted and expired leases, which the plan expected to stay cheap, read an entry for every job finished since the last vacuum. With the final build the full test suite (6,760 tests) passed, and so did both browser suites: 157 smoke tests and the 193 acceptance tests, which run real Workers. None of phases 5 and 6 has been tried.

### Phase 1: quick fixes (effort S, one migration)

1. Measure the index first. On the history database, measure the 8-user purchase run and the probes again at the current commit, counted as the [acceptance criteria](#first-release-acceptance-criteria) say. Then create an index on `gateway_executions ("InstanceId")` by hand and rerun both. Record the build time and whether writes waited. If the rate stays low, find the next cost with `sql/top-statements.sql` before going on.
2. Add the index in a migration, built as step 1 and the open question decide. After a purchase run on the history database, read `pg_stat_user_tables` for any other table an instance owns that was read by full scans, and add what is missing.
3. Turn JIT off for Flowbit's sessions where the open question decides, and rerun the open-task probes.
4. Give the Compose PostgreSQL service a `shm_size` of at least 1 GB.
5. Choose the connection values: a `Maximum Pool Size` for the API, and `Max Auto Prepare` with `Auto Prepare Min Usages` for the API and the Worker. Leave `No Reset On Close` off.
6. Check correctness with all of these on:
   - the full test suite, the browser smoke suite, and the acceptance suite;
   - a migration applied while a host runs, and a host restarted after one;
   - the Worker's notification connection, advisory locks, and transaction-local settings;
   - the read probes on the three databases with prepared statements on and off.
7. Decide where the connection defaults live: in the connection strings of `compose.yaml` and the documented commands, or applied in `ServiceCollectionExtensions.cs` when the connection string leaves them out. Prefer the second if step 6 finds no risk, so every deployment gets them.
8. Warn at startup when the API's connection string has no pool size.
9. Update `compose.yaml`, `.env.example`, [getting started](../getting-started.md) in PowerShell and Bash, [deployment](../deployment.md) configuration and capacity planning, the [database schema reference](../database-schema.md) for the index, and the load test's README.
10. Rerun the connection-settings and Worker tables above, the 132-user burst, and the purchase runs on the large databases, and record them. Measure the columns without the settings again too, because the Worker's leasing changed after the runs above.

### Phase 2: reads at scale (effort M to L)

Planned on 2026-12-09 from the [phase 2 evidence](#phase-2-evidence-2026-12-09), which replaces the outline's first step, and implemented the same day; the [results](#phase-2-results-2026-12-09) record what was measured and what went beyond this plan. No step may change who sees a task or an instance, or a total, an order, or a page.

#### Scope and decisions

- **In scope.** The inbox statement, task management's count and page, the node-execution page, a time limit for searches with its error, one index for the Worker's polling, and the load test's probes.
- **Decided by the user on 2026-12-09.** Totals stay exact. A search that passes its limit returns `400` with the code `search_too_broad`, and the limit is 15 seconds by default.
- **Not in scope.**
  - No response changes except the new `400`. The inbox keeps its offset paging.
  - Wide variable searches are bounded, not made fast. The instance search by amount still reads every match; the deployment guide gets the `work_mem` finding.
  - The instance list keeps its statements. Its probes meet their targets since phase 1.
  - Task distribution keeps its statement unless step 9 measures its first page over one second. It joins the same tables as task management, but it has no check on the definition's JSON.
  - The variable-filter compiler, the Worker's job picking (phase 4), and the existing `IX_user_tasks_Roles` stay as they are.

#### Design

**1. The inbox** (`ListInboxAsync` and `BuildInboxWhere` in [WorkflowRuntimeRepository.cs](../../Flowbit/src/Flowbit.Infrastructure/Repositories/WorkflowRuntimeRepository.cs)). One statement returns the total and the page. It keeps every condition of today's statement and adds a first stage that selects the actor's candidate tasks through indexes. Its stages, in order:

- **`my_delegations`.** The grants the actor may use at the request's time, read once, with today's delegation conditions.
- **`task_candidates`.** The union, without duplicates, of four selections of active tasks. Each writes the task status as a literal, so a generic plan can use the partial indexes.

  | Selection | Condition | Index |
  | --- | --- | --- |
  | Assigned to the actor | `lower("Assignee") = lower(@user)` | `IX_user_tasks_AssigneeLower_Status_UpdatedAt_Id` |
  | Unassigned, with a role of the actor | `"Assignee" IS NULL`, and the lowercased roles overlap the actor's | New: `IX_user_tasks_open_pool_roles` |
  | Unassigned, without roles | `"Assignee" IS NULL AND cardinality("Roles") = 0` | New: `IX_user_tasks_open_pool_no_roles` |
  | Owned by a delegator of the actor | `lower(COALESCE("Assignee", "ClaimedBy")) = lower("Delegator")` for a grant in `my_delegations` | `IX_user_tasks_Owner_Lower_Status_UpdatedAt_Id` |

- **`base_candidates`.** Today's joins and today's whole `WHERE`, reading `task_candidates` in place of `user_tasks`. Two lookups change where they read, not what they test:
  - The delegation lookup reads `my_delegations`, with the same match on the delegator and the workflow key and the same choice of the newest grant.
  - The claim-bypass test reads a list of bypass nodes, built once from the definitions of the candidates that another user has claimed, with today's three flow conditions.
- **The visibility stages.** Unchanged.
- **`eligible`.** Tasks of executions without one item per actor pass without ranking. The others keep today's `ROW_NUMBER`, with the same partition and order.
- **The result.** The total joined to the page's rows, so a page past the end still returns the total. The page's enrichment with variables and multi-instance counts is unchanged. With one statement, the count and the page no longer need the repeatable-read transaction.

Why membership cannot change: every task today's statement returns is active, and it is assigned to the actor, or unassigned with no roles or with a role of the actor, or owned by a delegator whose grant the delegation lookup found. Each of these is one of the four selections. The selections are wider than today's conditions, never narrower, and today's `WHERE` then runs on the candidates unchanged. The comparison test checks this on generated data.

**2. Task management** (`ListManageableUserTasksAsync`, same file). A first stage, `manageable_definitions`, computes two values for each definition version, with today's JSON expressions: whether the caller holds a `taskAssignmentRoles` role, and whether the caller holds a `taskRoleManagementRoles` role. The count and the page join it, and the task condition becomes "the task is active and the caller may assign, or the caller may manage roles". They stay two statements.

- The check then runs once for each definition version in the database. Step 5 measures it with 2,000 versions. If it takes over 100 ms there, the two role lists should become columns of `workflow_definitions`; that is a migration with a backfill, so it goes to the user before it is added.

**3. The node-execution page** (`SearchAsync` in [NodeExecutionQueryRepository.cs](../../Flowbit/src/Flowbit.Infrastructure/Repositories/NodeExecutionQueryRepository.cs)). The count is unchanged and runs first, as today. The page then depends on the total:

- **At most 2,000,000 matches.** The page comes from a materialized set of the matching rows' ids and sort keys, sorted for the requested order. Its cost follows the matches, not the rows an index walk passes.
- **More matches.** Today's statement. With that many matches a walk of the order's index finds a page soon, unless they all lie at the far end; the search limit bounds that case.
- **The price.** A search under the threshold takes about twice its count's time. Step 6 records the node-execution probes before and after, and lowers the threshold if a probe that was fast becomes slower than its count.
- `CustomPlanScope` stays around both statements.

**4. The search limit.** A new `SearchReadScope` beside `CustomPlanScope` in `Flowbit.Infrastructure/Data` runs a read in a transaction with `SET LOCAL statement_timeout`, and sets the value back when the caller owns the transaction.

- **Where.** Around the count and page statements of five reads: the inbox, task management, task distribution, the instance list, and the node-execution search. Each serves its `GET` list route and its `POST` search route. Page-bounded reads that follow, such as variables for the returned rows, stay outside.
- **The error.** PostgreSQL cancels the statement with SQLSTATE `57014`. When that happens inside the scope and the caller has not cancelled the request, the scope throws `WorkflowSearchTooBroadException`. The error-mapping middleware in `Program.cs` answers `400` with `{"code":"search_too_broad","error":"The search did not finish within 15 seconds. Narrow it with more filters or a shorter time range, or try again."}` and logs a warning that names the route and the limit, never a filter value.
- **The setting.** `WorkflowSearch:TimeoutSeconds`, a host setting of the API: 1 to 25, default 15. The API refuses to start when the limit is not below the connection string's `Command Timeout`, so PostgreSQL's limit always fires before the client's.
- **Its cost.** One more round trip for each of these reads. The inbox is read before every task action, so step 7 measures the purchase rate with and without it. If the limit costs more than 2%, the inbox gets its limit from the command's timeout, which needs no round trip.

**5. The Worker's polling.** One index, `IX_workflow_jobs_queued_due`, on the due time of queued and retrying jobs. `GetNextWakeAtAsync` and `GetQueueStatisticsAsync` keep their text; the prototype used the index with both as they are. Step 8 then lists every statement an idle Worker runs. Any other statement that averages over 5 ms gets an index or a narrower statement in this phase, and this page records it.

#### Migrations

Three, with no column change, so prepared statements keep working through them and a host needs no restart. As for every upgrade, the migrations run before the new API starts: the new inbox statement calls the new function. Each index is built with `CREATE INDEX CONCURRENTLY` outside a transaction, with the guard of `AddGatewayExecutionInstanceIndex` that drops an invalid index left by a build that stopped. `Down` drops what `Up` adds.

| Migration | In a transaction | Adds |
| --- | --- | --- |
| `AddLowerTextArrayFunction` | Yes | `flowbit.lower_text_array(text[])`, `IMMUTABLE` and `PARALLEL SAFE`: the array with each element in lowercase. |
| `AddInboxPoolIndexes` | No | `IX_user_tasks_open_pool_roles`: GIN on `flowbit.lower_text_array("Roles")` where `"Status" = 'active' AND "Assignee" IS NULL`. `IX_user_tasks_open_pool_no_roles`: on `("UpdatedAt" DESC, "Id" DESC)` where `"Status" = 'active' AND "Assignee" IS NULL AND cardinality("Roles") = 0`. |
| `AddQueuedJobDueIndex` | No | `IX_workflow_jobs_queued_due`: on `("DueAt", "Id")` where `"Status" IN ('queued', 'retry')`. |

- The function compares as today's statement does: `lower()` on each stored role against the roles the API lowercases.
- An index goes into `AppDbContext` where EF can express it, and into raw SQL otherwise, as the existing lowercase indexes of `user_tasks` are. The model snapshot must show no pending change.

#### API and Flowbit.Ui

- **API.** The list and search routes of the inbox, task management, task distribution, instances, and node executions can answer `400` with the code `search_too_broad`. Nothing else in any request or response changes.
- **Flowbit.Ui.** No code change is expected: the five search pages show an API error's message. Step 9 checks each page in a real browser.

#### Tests

- **Inbox comparison** (new, against PostgreSQL). The test project keeps today's count and page statements, copied as they are, as a reference. For every generated actor, filter, sort, and page, it compares the reference's total and ordered task ids, with each row's delegation id and represented owner, against the new statement's. Rows are inserted directly, so the test also covers combinations the engine never produces; that is intended, because it compares two statements. The reference stays until the next change of an inbox rule, which retires it. Its cases:
  - **Roles:** a task with none, one, and several; a role whose letter case differs from the actor's; an actor with no roles and with many.
  - **Assignment:** to the actor in another letter case, to another user, to nobody; `RequiresAssignment` with and without an assignee; assigned to the actor, who lacks the task's role.
  - **Claims:** unclaimed; claimed by the actor; claimed by another user with and without `RequiresClaim`; claimed by another user where a selectable, non-default flow has `canActWithoutClaim`, and where only a default or an engine-only flow has it.
  - **Delegation:** a grant from the assignee and from the claimant; a grant for another workflow key; revoked, not yet valid, expired, awaiting acceptance, and rejected grants; two grants from one delegator, where the newest decides the delegation id; a delegator whose letter case differs from the owner's; a task the actor reaches both directly and through a grant.
  - **One item per actor:** several open items of one execution; the actor has completed one; the represented owner has completed one; the representative's order, which is assigned first, then claimed, then newest; executions without the option.
  - **Visibility conditions:** none, true, false, a missing variable, a condition on `sys.user` and on `sys.actingFor`, and a shared-variable alias.
  - **State:** an active task of a completed or cancelled instance; pending, completed, and cancelled tasks.
  - **Filters:** instance id, workflow id, workflow key, business key, node id, node external id, each due status alone and combined, due range, priority range, a variable filter with `$eq`, `$gte`, `$or`, and `$not`, and combinations of these.
  - **Sorts:** each of the eight fields in both directions, two and three keys, tasks without a due time or priority last, and equal keys decided by the task id.
  - **Pages:** the first, a middle, a partial last, and one past the end, which still returns the total; page sizes 1 and 200.
- **Task management comparison** (new). The same method over definitions whose `taskAssignmentRoles` or `taskRoleManagementRoles` hold the caller's role, both, or neither, and a missing or non-array value; task statuses `active`, `pending`, and `open`; an inactive token; a finished multi-instance execution; each filter and ownership kind.
- **Node-execution page** (new). The sorted-set page and today's page return the same rows in the same order for each sort, filter group, and page, with the threshold forced to each side.
- **Search limit** (new). For each of the five reads, a test holds an `ACCESS EXCLUSIVE` lock on a table the read uses, with the limit at 1 second, and expects `400` with the code, a warning without filter values, and a working connection afterwards. A cancelled request is not reported as a too-broad search. The scope sets the limit back inside a caller's transaction. Startup refuses a limit that is not below the command timeout, and values outside 1 to 25.
- **Migrations** (new). Each index is valid after `Up`, an invalid one is rebuilt, and `Down` removes it. `lower_text_array` returns an empty array for an empty one and lowercases each element.
- **Existing suites.** The inbox, task-management, task-distribution, instance-list, node-execution, and Worker lease tests, the full suite, and both browser suites.

#### Documentation

- [API reference](../api-guide.md): the `400` and its code on the ten routes, and the limit.
- [Developer guide](../developer-guide.md): how a client should answer `search_too_broad`.
- [Deployment](../deployment.md): `WorkflowSearch:TimeoutSeconds`, the three migrations in the upgrade notes, the `work_mem` finding for wide variable searches, and the new figures in capacity planning.
- [Database schema reference](../database-schema.md): the function and the three indexes.
- [Flowbit.Ui guide](../ui-guide.md): what a search page shows when a search is too broad.
- [Runtime reference](../../Flowbit/README.md) and `AGENTS.md`: the inbox statement's two stages and why its `WHERE` stays whole, the search scope, and the polling index.
- The load test's [README](../../Flowbit/tools/LifecycleLoadTest/README.md): the new options and probes.
- This page: the results, and each criterion checked or explained.

#### Steps

1. **Settle the test data, then measure the baselines.** The open-task database has 150,000 queued timer jobs and the combined database 30,000, all due on 2026-12-10 at 17:00 UTC. A Worker started on either database after that fires them, and the criterion on polling needs them queued and not due. The user chooses: move those due times forward in both databases, or rebuild the open-task database when it is needed. Then, at the current commit, record the probes on the three databases with 30 repeats, three purchase runs on a small database, three purchase runs with inbox reads on the open-task database, and an idle Worker's statements.
2. **Write the comparison tests first.** They pass against today's statements on both sides, which shows the generated data reaches every case in the list.
3. **Add the three migrations**, with their tests.
4. **Change the inbox statement.** Run the comparison test and the inbox tests, then the inbox probes with preparation on and off.
5. **Change task management's statements.** Run its comparison test, then its probe and the check with 2,000 definition versions.
6. **Change the node-execution page.** Run its test, then the node-execution probes and a window of at least 1.2 million visits in the middle of the history and at its old end.
7. **Add the search limit, its error, and its setting.** Run its tests, then the purchase runs with and without the limit.
8. **Measure the Worker's polling** on the open-task database: reset `pg_stat_statements`, run an idle Worker for five minutes, and list its statements.
9. **Extend the load test and measure every criterion.**
   - New probes: an actor with no tasks, and a Finance inbox whose pool tasks other users have claimed. The second needs a new `--park-at budget-claimed`, which parks at the budget check and claims each Finance task.
   - A new option that sets the node-execution probe's completed window, because the last day is empty on a copied history.
   - Task distribution's first page, timed with its statements in psql, because the showcase has no distribution credentials.
   - The full suite and both browser suites. In a real browser, each of the five search pages with a search that passes a 1-second limit while a table lock is held.
10. **Update the documentation** listed above, and record the results on this page and in [capacity planning](../deployment.md#capacity-planning).

Steps 4 to 8 do not depend on each other and can land one at a time, each with its measurement.

#### Risks of this design

- **A selection misses a kind of task.** Then a task disappears from an inbox. The argument above, the comparison test, and the existing inbox tests contain it; any new way to own a task must add a selection.
- **Two more indexes on `user_tasks` and one on `workflow_jobs`.** Every pool task and every queued job maintains them. The purchase runs of step 9 and a Worker run with 300 timer users show the cost.
- **A busy database answers "too broad".** A search that would finish on an idle database can pass the limit under load. The message says to try again, the warning tells an operator, and the limit is a setting.
- **The threshold of the node-execution page.** A page that was fast can come to cost as much as its count. Step 6 measures it.
- **Many definition versions.** Task management's check runs once for each version. Step 5 measures 2,000.

### Phase 3: retention that keeps up (effort M, one migration)

Planned on 2026-12-11 from the [phase 3 evidence](#phase-3-evidence-2026-12-11), which replaces the outline's first step. Agreed and implemented on 2026-12-11; the [phase 3 results](#phase-3-results-2026-12-12) record the measurements. No step may remove a row that today's rules protect, or separate an instance's deletion from its pruned marker.

#### Scope and decisions

- **In scope.**
  - The scan of the four instance history categories, `workflowHistory`, `variableHistory`, `nodeActivity`, and `administrativeAudits`, over their six tables: `instance_history`, `sequence_flow_occurrences`, `instance_variables`, `node_executions`, `instance_variable_updates`, and `workflow_instance_version_changes`.
  - The run budget of every category, and the pause between batches.
  - The preview.
  - What the retention status, the Retention page, the getting-started guide, and the Worker's log tell an administrator.
- **Decided by the user** on 2026-12-11, each as proposed: the rate is measured on the kept combined database, a pruned instance's `UpdatedAt` still moves, and the status carries the position; see [open questions](#open-questions).
- **Not in scope.**
  - No protection, age rule, category, or policy contract changes. `HistoryPrunedAt`, `NodeActivityPrunedAt`, and the block on reactivation work as today.
  - The scans of `sharedVariableHistory`, `completedJobs`, `resolvedIncidents`, the two webhook categories, and `signalBroadcasts` keep their statements and gain only the new budget. Two exceptions: the shared-revision delete also reports the node visits its rows referred to, for design part 3, and the completed-jobs scan changes to completion-time order if step 9 measures a statement of it over one second.
  - What retention keeps: instances, tasks, tokens, current values, and flow summaries stay; see [later releases](#later-releases).
  - Disk space. Deleted rows become free space inside their tables after autovacuum; the files do not shrink. The deployment guide says so.
  - `sql/copy-history.sql` gets no option for the order of ids, because the new scan does not read ids in order.
  - A backlog metric. The status route carries the position.
  - Partitioning, which phase 6 decides.

#### Design

**1. Finish order and a saved position.** Each of the six tables keeps a position: the finish time and id of the last instance the scan has dealt with. A scan reads `workflow_instances` after that position and before the category's cutoff, in the order of `("FinishedAt", "Id")`, through the existing `IX_workflow_instances_FinishedAt_Id`. The positions are one JSON document on the coordinator row, saved in the batch's transaction.

- **What it costs.** A run reads the instances that became old enough since the last one. An instance behind the position is not read again, so a run with nothing new costs one index probe for each table.
- **Why no instance is missed.** A finish time is the time of the terminal transition, and a cutoff is at least one day old, so an instance that finishes now lies after every cutoff, and a position never lies after a cutoff. A reactivated instance loses its finish time and gets a later one when it finishes again. This holds while the hosts' clocks differ by less than a day.
- **A changed period.** A longer period puts the cutoff behind the position, and the scan has nothing to do until the cutoff passes it again. A shorter period continues from the position.
- **No row frontier.** These tables no longer need `TableUpperIds`: the cutoff ends the scan. Each run takes its own cutoff. The other categories keep their frontier and their kept cutoff.

**2. A batch covers several instances.** One transaction, under the coordinator's lock and the policy's share lock as today:

1. Take the queued instances of design part 3, then read the next instances after the position: at most 20 times `RetentionBatchSize` of them, 5,000 by default, each with whether it has a row in the table.
2. Read up to `RetentionBatchSize` rows of the instances that have rows, in scan order, each with today's protection test.
3. Lock the instances that own a row to delete, by id, with `FOR UPDATE SKIP LOCKED`, checking again that each is finished and older than the cutoff.
4. Delete those rows of the locked instances. The `DELETE` repeats the protection test, as today.
5. Set the markers of every instance that lost a row, in one statement. After history rows, clear its settled call snapshots and automatic-body payloads, as today.
6. Move the position to the last instance whose rows were all read. An instance with more rows than one batch reads keeps a row position, as today, and the position waits before it.
7. Save the positions, the queue changes, and the run's counters, and commit.

- **Lock order.** Coordinator, policy, then instances by id. Retention still never waits for an instance: it skips a locked one. The runtime locks at most one existing instance in a transaction, so two instance locks cannot form a cycle. A row lock that makes the delete wait ends at the 500 ms lock limit, which rolls the whole batch back, as today.
- **How long a lock is held.** One batch: 22–62 ms of statements in the prototype, for 18 to 22 instances.
- **Instances without rows** are passed without a lock, 5,000 in a batch, so a table that few instances use costs little.
- **Two tables of one category take turns,** batch by batch. Flow occurrences no longer wait for all of history.

**3. Instances to visit again.** A new table, `retention_revisits` (`TableName`, `InstanceId`), holds instances that a position has passed and that still need a visit. Only retention reads and writes it, in its batch transaction.

- **Locked.** An instance that step 3 could not lock is queued for the table, and the position passes it.
- **Released.** A batch that deletes a variable row or a shared revision learns from `DELETE ... RETURNING` which node visit and which audit row it referred to. When the position of that row's table has already passed the instance, the instance is queued for that table.
- **Used.** Each batch of a table first takes its queued instances that are finished and older than the cutoff, lowest id first. An instance leaves the queue when a batch has locked it and read all its rows.
- **Why a queue.** The alternative is a second full scan from time to time. It would read what the first pass left, 12 variable rows and 5 node visits for each request here, for all history, to find rows that this workflow never has.

**4. The budget.**

- **A turn.** A category's turn in a run ends after 30 seconds of database work, as today. The limit of 20 batches goes. At 50 ms a batch that is about 600 batches, ten minutes at the default pause.
- **Runs that continue.** A run that ends with a category at its budget makes the next run due at once, not in an hour. Each run reads the policies again and gives every category a turn, so a backlog in one category delays each other category by one turn at most.
- **Otherwise as today.** A run that ends with no category at its budget schedules the next in an hour. A manual run follows the same rules. A changed policy still stops its category in the running run.
- **For tests.** `RetentionExecutionOptions` carries the turn's length and an optional batch limit, so a test can end a turn after a known number of batches.

**5. What bounds retention while work runs.**

- **Unchanged.** The busy check before every batch, one batch in a transaction, the 5-second statement limit and the 500 ms lock limit, the pool of two connections, and the lease that lets one Worker run retention.
- **Rows.** A batch reads at most `RetentionBatchSize` rows and 20 times as many instances. At the defaults that is at most 250 rows a second.
- **The pause.** After a batch the Worker waits `RetentionBatchDelayMilliseconds`, or three times as long as the batch's database work took, whichever is longer. Retention then uses at most a quarter of one database session, and it slows down when the database does. That covers API load, which the busy check does not see. `RetentionTickResult` reports the batch's work time.
- **No new option.** `RetentionBatchSize` and `RetentionBatchDelayMilliseconds` keep their defaults and ranges. Step 9 confirms the defaults or changes them.

**6. The preview.**

- **Instance tables.** The preview reads the rows of the oldest instances after the table's position and before the proposed cutoff, in finish order, 500 instances at a time. It stops at 10,000 rows, at the last instance, or after 3 seconds. Stopping at the row limit or the time sets `isLowerBound`. It counts what the next runs would meet: rows behind the position are not counted, because what stayed there is protected.
- **Jobs and incidents.** The sample reads in age order through `IX_workflow_jobs_CompletedAt_Id` and `IX_workflow_incidents_ResolvedAt_Id`, not in id order. The other tables keep their statements.
- **Never a `500` for time.** Every statement gets what is left of the 3 seconds as its limit, below the pool's 5-second client timeout. A cancelled statement ends the preview with the counts so far and `isLowerBound`.
- **The contract stays.** Request, response, and the 10,000-row sample are as today.

**7. What an administrator sees.**

- **A position.** `RetentionPolicyDto` gains `processedThrough`: for an instance history category, the earliest finish time among its tables' positions; null before its first scan and for the other categories. The policy's card on the Retention page shows it as **History removed for instances finished before** and the time.
- **A run at its budget.** The category's message becomes "This category used its turn. The next run continues at once."
- **Kept forever.** While `workflowHistory`, `variableHistory`, `nodeActivity`, `administrativeAudits`, and `sharedVariableHistory` all keep forever, the Retention page shows a notice above the policies: history is kept forever, the database grows with every finished instance, and a period can be set here. The Worker logs the same once at startup, at information level, after it has initialized the policies. [Getting started](../getting-started.md) says it where it explains the Worker.

#### Migration

One, `AddRetentionScanPositions`, in a transaction. It changes no column that a running host's prepared statement returns: retention names its columns.

| Object | Definition |
| --- | --- |
| `retention_coordinator."ScanPositionsJson"` | `jsonb`, nullable. Null means every table starts at the oldest finished instance. |
| `retention_revisits` | `"TableName"` (`varchar(63)`) and `"InstanceId"` (`bigint`), which together are the primary key. No foreign key: queuing a locked instance must not wait for that instance's lock. |

- **Order.** Stop every Worker, apply the migration, then start the new Workers. An old Worker beside a new one would scan by id and never use the queue; mixed retention Workers are already unsupported.
- **Down** drops both. An older Worker then starts its scans at the lowest id, as before. The existing rule stays: a downgrade below the retention migration is refused once history was pruned.
- **`copy-history.sql`** learns that `retention_revisits` belongs to retention and is not copied.

#### API and Flowbit.Ui

- **API.** `GET /api/retention` adds `processedThrough` to each policy. `POST /api/retention/preview` keeps its contract, counts from the position, and no longer answers `500` when it runs out of time. Nothing else in a request or response changes. A status of `budgetReached` now comes with a next run that is due at once.
- **Flowbit.Ui.** The Retention page gets the notice, the position line, and the new budget message. It needs [real-browser verification](../../AGENTS.md#mandatory-real-browser-ui-verification).

#### Tests

- **Comparison with the rules** (new, against PostgreSQL in a database of its own). For generated data, one SQL statement for each table computes the rows the rules allow to go, repeated until nothing changes, because a deleted row can release another. Retention then runs to its end with batch sizes 1, 7, and 250, and the remaining ids and the markers must match: `HistoryPrunedAt` exactly where a row went, `NodeActivityPrunedAt` exactly where a node visit went. Its cases:
  - **Order:** instances whose finish order is the reverse of their ids, and shuffled; equal finish times.
  - **State:** running; finished before and after the cutoff; completed, cancelled, and faulted; reactivated and finished again after the position passed its first finish time.
  - **Size:** an instance with no rows in a table, with one, and with more than a batch reads.
  - **History:** rows with and without a message receipt; settled and unsettled call snapshots; settled automatic-body payloads.
  - **Variables:** current values, superseded values, and a superseded value that an audit row produced.
  - **Node visits:** a terminal visit, an open one, a token's current visit, a visit pinned by a current value, by a superseded value, and by a shared revision.
  - **Audits:** with an idempotency key, with a batch, referenced by a variable row, and plain; version changes with and without a batch.
  - **Two tables:** both tables of `workflowHistory` and of `administrativeAudits`.
- **Positions** (new). A second run reads no instance behind the position. A longer period, a shorter one, and keep forever followed by a period each continue correctly. A lease taken over by another Worker continues from the saved position and deletes nothing twice.
- **Locked instances** (new, and the existing lock test). A locked instance is skipped and queued, the other instances of its batch are pruned, and a later run prunes it. An instance reactivated while retention waits keeps its history.
- **Released rows** (new). Variable history that runs after node activity queues the instance, and node activity's next turn removes the visit; the same for an audit row and for a shared revision. With node activity kept forever nothing is queued or removed.
- **Atomic batches** (the two existing rollback tests, over several instances). A failure in a batch leaves every instance of it with its rows, its markers, the position, and the queue as they were.
- **Budget** (new, and the three existing budget tests). A turn ends after its time; a run at its budget makes the next one due at once, and a run without one in an hour; a backlog in `workflowHistory` does not keep `completedJobs` from its turn; two tables take turns; a changed policy stops its category. The two tests about protected rows and a kept cutoff are rewritten for positions; the test of the snapshot frontier is unchanged.
- **Preview** (new). Counts from the position; a lower bound at the row limit and at the time limit, shown by holding a lock on a table; jobs and incidents in age order; every category; keep forever.
- **Worker** (existing class). The pause is the longer of the delay and three times the batch's work; idle and paused delays are unchanged; the startup message appears only while all five categories keep forever.
- **API and page** (existing classes). `processedThrough` in the response and in OpenAPI; the notice, the position line, and the budget message; an identity change still clears the page.
- **Migration** (new). The column and the table after `Up`, neither after `Down`.
- **Existing suites.** The full suite and both browser suites.

#### Documentation

- [Deployment](../deployment.md): in [retention and backup](../deployment.md#retention-and-backup), finish order and positions, turns and runs that continue, the pause rule, what retention keeps, free space and autovacuum, and how to size a period from the measured rate; the migration in the upgrade notes; the new figures in capacity planning, where two places still say that retention clears about 480 instances a day.
- [Runtime reference](../../Flowbit/README.md#history-and-audit-retention): the budget paragraph, which describes laps and bookmarks, and what `RetentionBatchSize` now bounds.
- `AGENTS.md`: positions, the revisit queue, the lock order of a batch, and the rule that a new protection which can end later must queue a revisit.
- [API reference](../api-guide.md): `processedThrough`, and what the preview counts.
- [Database schema reference](../database-schema.md): the column and the table.
- [Flowbit.Ui guide](../ui-guide.md): the notice, the position line, runs that continue, and that a pruned instance moves in the instance list.
- [Getting started](../getting-started.md): history is kept forever until a period is set.
- The load test's [README](../../Flowbit/tools/LifecycleLoadTest/README.md): how to run retention beside the purchase load.
- This page: the results, and each criterion checked or explained.

#### Steps

1. **Settle the test database, then measure the baselines.** The user chooses the kept combined database or a copy. At the current commit, record three 8-user purchase runs without retention, what one hour of today's retention removes with the 240-day policy, and the preview's answers.
2. **Write the comparison test first.** It passes against today's scan, given enough runs, which shows that the generated data reaches every case.
3. **Add the migration**, with its test.
4. **Change the scan of the six tables** to finish order, positions, and batches of several instances. Run the comparison test, then record what a batch reads and takes on the test database.
5. **Add the revisit queue**, for locked instances and released rows.
6. **Change the budget and the pause.**
7. **Change the preview.**
8. **Add the status field, the page's texts, the Worker's message, and the getting-started note.**
9. **Measure every criterion.**
   - Retention alone with the 240-day policy for the four categories: instances an hour for each category, until the backlog is cleared or for 4 hours.
   - Three 30-minute purchase runs at 8 users with retention working and three without, in alternation, with the autovacuum runs of `node_executions`, the lock waits, and retention's paused ticks.
   - Once the backlog is cleared, the database time of a scheduled run, from `pg_stat_statements`.
   - The preview for every category at 240 days, 1 day, and a period older than all data, before and after the backlog is cleared.
   - The completed-jobs scan at its tail on this database and on the open-task database's 150,000 queued jobs.
   - The full suite and both browser suites. In a real browser, the Retention page at the desktop size and at 375×812: the notice shown and hidden, a preview of each category, and the position line after a run.
10. **Update the documentation** listed above, and record the results on this page and in [capacity planning](../deployment.md#capacity-planning).

Steps 5 and 6 build on step 4. Steps 7 and 8 depend on nothing but the migration and can land on their own.

#### Risks of this design

- **A position passes rows that could go.** Nothing is wrongly deleted, but those rows stay forever and nobody is told. The comparison test with shuffled finish order, the rule that only fully read instances move the position, and the queue contain it. A later protection that can end must queue a revisit; `AGENTS.md` will say so.
- **Several instance locks in a batch.** A reactivation of one of about 20 instances waits one batch, about 50 ms. A batch that fails rolls back all its instances and is tried again whole.
- **More dead rows.** Autovacuum of `node_executions` reads its 22 indexes, 15 GB on the test database. Step 9's purchase runs include it; if they lose more than 10%, the pause grows before the phase ships.
- **Hours of work after a first policy.** The test backlog takes about 12 hours. The pause rule and the busy check bound its load, and an administrator can lengthen `RetentionBatchDelayMilliseconds`.
- **The instance list.** While a backlog clears, the default list leads with pruned instances; see the decision under [open questions](#open-questions).
- **The preview's meaning.** After a backlog is cleared the preview shows what the next runs would meet, not the protected rows that earlier runs left.
- **A turn of ten minutes.** With several categories behind, each waits for the others' turns. The turn's length is a constant today; step 9 shortens it if completed jobs fall behind.

### Phase 4: the Worker's job picking (effort M, no migration)

Planned on 2026-12-18 from the [phase 4 evidence](#phase-4-evidence-2026-12-18), which replaces the outline's first step. Agreed by the user on 2026-12-18, with both decisions under [open questions](#open-questions) as proposed. No step may change what a lease is (its token, generation, and attempt row), the rule of one job for each fairness key in a round, `MaxPerInstance`, the share cap of [EVENT-04G](event-04g-parallel-signal-delivery.md), or anything a job does once it runs.

#### Scope and decisions

- **In scope.**
  - How a round reads and leases jobs: `LeaseRunnableAsync` and its statements in `WorkflowJobRepository.cs`.
  - The order of the two queue classes in a round, with one new Worker option.
  - What the dispatcher asks of a round (`JobDispatcher.cs`, `WorkflowJobLeaseRequest`), and what the Worker reports (`WorkerTelemetry.cs`).
  - The load test, which gains the queue sample and the round figures of the evidence.
  - The slot defaults, and how the deployment guide tells an operator to size them.
- **Decided by the user** on 2026-12-18, each as proposed; see [open questions](#open-questions):
  - The round of four round trips (design part 1) belongs to this phase. The outline did not have it.
  - The share is the option of design part 3, with its default of half the activity slots.
- **Not in scope.**
  - What a job does and how many statements it runs: phase 5.
  - The fairness key, `MaxPerInstance`, lease length, heartbeats, retries, incidents, and the order of recovery inside a class.
  - Rounds for jobs that are not due. A notification for a later job still starts a round; the evidence shows that it costs statements at light load only. A later item can carry the due time in the notification.
  - More than one round at a time, and leasing more jobs than there are free slots.
  - The order among activity jobs. A signal delivery still waits behind the script jobs that were due before it.
  - Two Workers reaching for the same jobs. It belongs to the two-Worker run under [remaining evidence](#remaining-evidence).
  - Any table, index, API route, or page.

#### Design

**1. A round in four round trips.** A round sends today's statements together and decides in memory.

1. **Read.** One batch holds the check for exhausted leases and the three candidate statements of each class that has a free slot. Each locks its candidates with `FOR UPDATE SKIP LOCKED`, as today.
2. **Choose,** in memory, by today's rules: inside a class recovered results first, then expired leases, then queued jobs; one job for each fairness key over both classes; share jobs inside their allowance; control jobs before activity jobs, except where design part 3 says otherwise.
3. **Lease.** One batch holds the advisory locks of the chosen activity jobs' instances, in ascending id, and then each job's lease update and attempt row. The count against `MaxPerInstance` becomes a condition of the lease update, under the same advisory lock. An attempt row is written only for a job that its update took: the statement names the round's new lease token.
4. **Commit, then read the leased jobs,** as today.

- **Round trips.** Four for any number of jobs, and three for a round that leases nothing. Today a round needs nine, two more for each control job, and four more for each activity job with an instance.
- **Enough candidates.** A statement is asked for the slots its class may fill plus the keys the other class may take first. This is what `candidate_limit` adds today for keys that are already taken.
- **Locks.** A candidate that the round does not choose stays locked until the commit, a few milliseconds later. Only another Worker's overlapping round notices, and it skips that job as it skips the chosen ones today.
- **A lease that fails,** because its instance reached `MaxPerInstance` in the meantime, leaves its slot to the next round. Today's loop does not replace such a candidate either.
- **A statement that fails** fails its batch and rolls the round back, as a failed statement does today.
- **The same choice.** With no guaranteed share the round chooses the jobs that today's round chooses, in the same order. A test compares the two.
- **Expected.** At the measured cost of a round trip, a round should take 12 to 15 ms where it took 30 to 40, and about 7 of the 8 slots should then run a job with 600 users. This is an estimate; step 4 measures it.

**2. The ranking statement reads a frontier.** Only the statement for queued jobs changes. The two statements for expired leases rank few rows and stay.

- **The frontier** is the first due jobs of the class in queue order: priority from high to low, then due time, then id. Its size is 64, or eight times the candidates asked for when that is more.
- **Its scan** goes through `IX_workflow_jobs_runnable_class_priority_due`, one priority at a time, and ends at the first job that is not due. A probe of the same index finds each priority that queued jobs have; Flowbit creates every job with priority 0.
- **Ranking** by fairness key is today's, over the frontier.
- **All due jobs** are ranked, as today and in the same statement, only when the frontier is full and holds fewer keys than the candidates asked for.
- **Filters.** Attempts left, share jobs, and the per-instance cap apply in both parts. The clock is read once for the statement, as today.
- **The same result,** for the reason the [evidence](#phase-4-evidence-2026-12-18) gives, and by the comparison test.
- **No index and no migration.**

**3. A guaranteed share for activity jobs.**

- **The option.** `FlowbitWorker:GuaranteedActivityConcurrency`, a whole number from 0 to `ActivityConcurrency`. Unset, it is half of `ActivityConcurrency`, rounded up: 3 at the defaults. 0 keeps today's order, in which control jobs always come first.
- **The rule.** While fewer activity jobs run on this Worker than the option says, a round takes due activity jobs first, up to the missing number. Then it takes control jobs, and then activity jobs again for the slots that are left, inside `ActivityConcurrency`.
- **No slot waits.** The option reserves nothing. With no activity job due, control jobs take every free slot, and the other way round.
- **Under a backlog of both classes** the Worker runs that many activity jobs and gives the other slots to control jobs: 3 and 5 at the defaults, where today it runs 0 and 8.
- **Control's own slots stay.** The `MaxConcurrency` minus `ActivityConcurrency` slots, 2 at the defaults, never run an activity job.
- **The request.** `WorkflowJobLeaseRequest` gains a last parameter, `ActivityFirstCount`, 0 by default, so every existing caller and test leases as before. The dispatcher passes the option minus its running activity jobs, and never more than its free activity slots.
- **One key, one job.** An instance with a due control job and a due activity job gets the activity job in a round that takes activity jobs first, and the control job otherwise. The next round takes the other.
- **Share jobs count as activity jobs,** when the dispatcher counts its running jobs and when a round takes activity jobs first. `MaxSignalShareCount` stays a separate bound inside the activity slots. A split broadcast can therefore hold `SignalShareConcurrency` of the guaranteed slots while it delivers, 2 of 3 at the defaults. The guide will say to raise the option together with the share slots where scripts must start promptly beside large broadcasts.
- **Each Worker applies its own option.** A Worker with `ActivityConcurrency` 0 guarantees nothing.
- **Validation** refuses a value below 0 or above `ActivityConcurrency`. The Worker's start line reports the value in use.

**4. What the Worker reports.** An operator who sizes these options needs the wait of each class.

- **Lag by class.** Beside `flowbit_worker_queue_lag_seconds`, `/metrics` gets `flowbit_worker_control_queue_lag_seconds` and `flowbit_worker_activity_queue_lag_seconds`, each a count and a sum. The histogram `flowbit.worker.queue.lag` gets a `queue` tag. Share jobs stay out, as today.
- **Depth by class.** `flowbit_worker_queue_runnable_control_depth` and `flowbit_worker_queue_runnable_activity_depth`, from the queue statistics the Worker already reads.
- **Empty rounds.** `flowbit_worker_acquisition_empty_total` counts the rounds that leased nothing.
- **Existing series** keep their names and meanings.

**5. The load test.**

- **The queue sample.** With `--database` the report adds, from one sample a second: the due and the running jobs of each class, mean and most; the share of samples in which every slot ran a job (`--worker-slots`, 8 by default); and the share in which an activity job was due while none ran.
- **Rounds.** With `--worker-metrics`, also outside webhook runs: rounds per second, the mean round, jobs leased in a round, the share of the time spent inside a round, and empty rounds.
- **The ranking check.** `sql/lease-ranking.sql` times the ranking statement over generated due jobs in a transaction that it rolls back.
- **The README** describes all three, with PowerShell and Bash commands.

**6. Slot defaults and sizing.** `MaxConcurrency` 8 and `ActivityConcurrency` 6 stay unless step 7 shows a clear gain from more slots on this machine; a change of a default is then the user's decision. The deployment guide gets the rule of design part 3, what each of the three slot options bounds, and which series to read before raising one, including the calls a Worker makes at once for [REST service tasks](../deployment.md#rest-service-tasks).

#### Migration

None. No table, column, or index changes.

- **Upgrade.** Workers of both builds can run side by side: each leases from the same queue with its own statements, and a lease means the same in both. An older Worker still takes control jobs first.
- **What an operator notices.** An overloaded Worker at its defaults starts timers later than before, because activity jobs now get their share. `GuaranteedActivityConcurrency` 0 restores the old order.

#### API and Flowbit.Ui

- **API.** No route, request, or response changes. The Worker's `/metrics` gains the series of design part 4.
- **Flowbit.Ui.** No page changes, so the phase needs no real-browser verification of its own.

#### Tests

- **Comparison of rounds** (new, against PostgreSQL). The test project keeps today's round as a reference and runs both over generated queues without a guaranteed share; the chosen job ids and their order must match. The test also asserts that the queues reach every case below. The reference is retired with the next change of a lease rule.
  - **Classes and states:** both classes; queued and retrying jobs; an expired lease with attempts left; an expired result-ready lease; an exhausted lease; a job that is not due.
  - **Keys:** several jobs of one instance; a control job and an activity job of one instance; jobs without an instance, which share their workflow key, such as timer starts and signal deliveries.
  - **Bounds:** an instance at `MaxPerInstance`; share jobs with an allowance of 0, 1, and many; `MaxCount` 1, 3, 8, and 32; `MaxActivityCount` 0, below, and equal to `MaxCount`.
  - **The frontier:** more keys than it holds; one instance with more due jobs at the head than it holds, which makes the statement rank everything; several priorities; jobs due later between due ones.
- **Guaranteed share** (new, repository). With a backlog of both classes a round of `n` leases with `ActivityFirstCount` `k` takes `k` activity jobs and `n − k` control jobs. With no activity job due it takes only control jobs, and with no control job due only activity jobs. Share jobs count and keep their allowance. `MaxPerInstance` and the fairness key hold. An expired activity lease still comes before the queued activity jobs.
- **Leases and attempts** (new and existing). Each leased job has exactly one new attempt row. A job whose update did not take it has none. A recovered running lease marks its old attempt as lost, and a recovered result keeps its attempt. The existing test of the per-instance cap across two replicas passes unchanged.
- **Dispatcher** (`WorkerDispatcherTests`). The request carries the option minus the running activity jobs, never more than the free activity slots, and 0 when the option is 0. With a backlog of control leases held, an activity job starts. The default is half of `ActivityConcurrency` rounded up, for 0, 1, 2, 3, 6, and 8 activity slots. Validation refuses −1 and a value above `ActivityConcurrency`.
- **Telemetry** (existing class). Lag by class, with share jobs left out; depth by class; the count of empty rounds; the text of `/metrics`.
- **Existing lease tests** stay as they are: the three fairness tests, expired leases, the leases returned after a cancelled commit, the five share-job tests, and the reconciliation of exhausted leases.
- **Idle polling,** by phase 2's method: an idle Worker for five minutes on the open-task database, with no statement that averages over 5 ms.
- **Two Workers** under the timer and signal load, checked with `sql/replica-checks.sql`: no job completed twice, and every case completes.
- **Existing suites.** The full suite, and both browser suites, because the acceptance suite runs Workers.

#### Documentation

- [Deployment](../deployment.md): in [Worker operation](../deployment.md#worker-operation), the new option, what `ActivityConcurrency` now bounds, how a round picks jobs, and how to size the three slot options; the new series under monitoring; the new figures in [capacity planning](../deployment.md#capacity-planning), whose Worker table still shows runs from before phase 1; in the upgrade notes, that Workers of both builds can run together and that an overloaded Worker now starts timers later.
- [Runtime reference](../../Flowbit/README.md): the paragraph on Worker defaults under durable async work, and the lease request under signal events.
- `AGENTS.md`: the lease request's two bounds, the rules of a round's choice, the rule that the frontier must give what ranking everything gives, and that a request without `ActivityFirstCount` keeps control jobs first, which the tests that process one job rely on.
- [EVENT-04G](event-04g-parallel-signal-delivery.md): what changed in the leasing code it shares, and that share jobs count toward the guaranteed share.
- [Database schema reference](../database-schema.md): which index the lease of due queued jobs reads.
- The load test's [README](../../Flowbit/tools/LifecycleLoadTest/README.md): the queue sample, the round figures, and the ranking check.
- [Engine settings](../engine-settings.md) only where its text on Worker slots changes. The [API reference](../api-guide.md) and the [Flowbit.Ui guide](../ui-guide.md) do not change.
- This page: the results, and each criterion checked or explained.

#### Steps

1. **Make the measurement repeatable.** Add the queue sample, the round figures, and the ranking check to the load test (design part 5). Repeat one run with 300 and one with 600 timer users at the current commit, and compare the tool's report with the evidence.
2. **Write the comparison test first,** with today's round as its reference, and show that its queues reach every case.
3. **Change the ranking statement** (design part 2). Run the comparison test, the ranking check from 100 to 30,000 due jobs, and the idle polling on the open-task database.
4. **Change the round to two batches** (design part 1), with control jobs still first. Run the comparison test and the existing lease tests, then two runs each with 300 and 600 timer users. Record the round's time, the slots that run a job, and the delays.
5. **Add the guaranteed share** (design part 3) with its tests. Measure 300 and 600 timer users with the option at 0, 2, 3, and 4. If the measurements favour another default than the proposed one, the user decides.
6. **Add the Worker's series** (design part 4).
7. **Measure the neighbours,** each beside the timer and signal load:
   - 300 timer users with 12 slots of which 9 are for activity jobs, and with 16 and 12;
   - REST job cases with the stub answering after 100 ms and after 1 second;
   - one 10,000-claim broadcast with 600 timer users, on a database of its own, because its claims leave tasks without roles in every inbox;
   - two Workers, with `sql/replica-checks.sql`;
   - three runs of 8 purchase-request users alone, in alternation with three runs of the build before this phase.
8. **Measure every criterion,** two runs each, and run the full suite and both browser suites.
9. **Update the documentation** listed above, record the results on this page and in [capacity planning](../deployment.md#capacity-planning), and tell [EVENT-04G](event-04g-parallel-signal-delivery.md) what changed.

Steps 3 and 4 can each land on their own. Step 5 builds on step 4, and step 6 on nothing.

#### Risks of this design

- **Timers start later under overload.** This is intended, and it is new for a deployment at its defaults. The share bounds it: control jobs keep every slot outside the guaranteed ones, and `GuaranteedActivityConcurrency` 0 returns to today's order.
- **The timer target with 300 users.** The criterion asks for timer jobs within 0.3 seconds at p95, and today's runs gave 0.28 to 0.67. With the share, a timer in a wave can wait behind up to three activity jobs. If the cheaper rounds do not pay for that, the user chooses between a smaller default share and a target of 0.5 seconds.
- **The signal target with 600 users.** Activity jobs are leased in the order they came due, so a signal delivery waits behind earlier script jobs. With 600 users scripts and signals need about 16 jobs a second. If three guaranteed slots cannot carry them, the criterion fails because of scripts, not timers; the page then records it so, and the user decides whether the default rises.
- **The test machine is nearly full.** It was 92% busy with 600 users. Cheaper rounds free part of the Worker's 0.65 processors and of the network backend's 0.42, but the jobs themselves use most of the machine, and fuller slots put more work on PostgreSQL at once. The targets are measured, not derived.
- **One statement, two plans.** The ranking statement is prepared, so PostgreSQL may keep one plan for it. In psql it stayed under 2 ms with a generic plan and with a custom one; step 3 measures it through the Worker.
- **A fallback that costs what today costs.** An instance with more due jobs at the head of the queue than the frontier holds makes every round rank all due jobs, as now. A multi-instance body with a wide window can do that while its items are queued.
- **Many priorities.** The frontier costs one index probe for each priority that queued jobs have. Flowbit creates one; a later feature that adds priorities keeps them few.
- **Locks on candidates that are not chosen.** With several Workers more rounds meet a locked candidate. Step 7's two-Worker run checks that nothing is lost or done twice, not that two Workers are faster.
- **A reference round in the tests.** It is a copy of today's code, kept to compare with. A later change of a lease rule must retire it and not maintain it.
- **A deployment that tuned `ActivityConcurrency`** gets a share it did not choose. The default follows its value, and 0 turns the share off.

### Phase 5: fewer statements for each transition (effort L, no migration)

Planned on 2026-12-20 from the [phase 5 evidence](#phase-5-evidence-2026-12-20), which was its measuring step. Agreed by the user on 2026-12-20, with all three decisions under [open questions](#open-questions) as proposed. No step may change the lock order, an activation fence, what the commit-time triggers capture, the rows a transition writes or their order within a table, or any API response.

#### Scope and decisions

- **In scope.**
  - How a request of the API takes database connections, and a Worker job if step 5 measures a gain.
  - EF's automatic savepoint around every save inside a transaction.
  - Statements that have nothing to do for the definition, node, or task at hand: the bulk cancellations when a token leaves a node, the reads after routing, and the inbox-visibility check of a task without a condition.
  - Reads that one request repeats: a task with its visit, an instance's position, and the full detail that a task action builds for a short acknowledgement.
  - The measures: a test that pins the connections and round trips of each request of the showcase, and the load test's statement profile.
- **Decided by the user** on 2026-12-20, each as proposed; see [open questions](#open-questions):
  - The phase stops at these four parts. Merging the saves of several routing steps, the outline's step 5, is left out.
  - Savepoints are off for every `AppDbContext`, and the three saves that go on after a duplicate ask for one.
  - A cancellation is skipped by the node a token leaves, not only by the definition, once the checked run of step 6 passes.
- **Not in scope.**
  - Merging the saves of several routing steps into one. The evidence puts its gain at 15 to 20 of 541 round trips, and it is the change that could alter what the capture triggers see: two updates of one row would become one.
  - Writing `workflow_instances."UpdatedAt"` once in a transaction, the outline's step 3. It needs the same merging, and its 13.6 updates take 3 ms of a purchase request.
  - Another way to allocate ids, which would let EF send a token and its new visit in one batch. Ids must stay in the order an instance wrote them: history is listed by id, and the current-value projection keeps the row with the greatest id.
  - The save and the second read of the variables that precede the check of conditional events, also where a definition has none. Skipping the save would move the insert of submitted variables into the next batch, the one write the phase would move, for about six round trips.
  - Settings. Workflow settings are read once in each scope by contract, and an engine setting when a request needs it.
  - The six lock statements of `GetInstanceForUpdateAsync`. Skipping the one for complex-gateway states where a definition has no complex gateway would save six round trips of a plain purchase request, and sending all six together about thirty. A missed lock is a fault of another kind than a missed cancellation, and sending them together needs hand-written loading of tracked rows, so both stay out.
  - The search limit's `SET LOCAL`, the inbox statement, lease rounds, and retention: phases 2 to 4.
  - What a Worker job does between its transactions, the Worker's periodic services, and the statements of a signal delivery.
  - Any table, index, route, response, or page.

#### Design

**1. Three measures, and a test that pins them.**

- **Connections taken:** rents from the pool. Npgsql sends seven reset statements with the first command after each.
- **Round trips:** EF commands, plus two for each savepoint, plus one for each commit. A command may carry several statements.
- **Statements:** PostgreSQL's count from `pg_stat_statements`, plus savepoint statements, which that count misses once Npgsql has prepared them.
- **The budget test** (`PurchaseRequestBudgetTests`, against PostgreSQL through the real API host). It runs the plain path and the board-vote path of the showcase with the load test's actors and requests. For each request it counts the connections opened, the commands, the savepoints, the commits, and the rollbacks, through three EF interceptors (`DatabaseRoundTripCounter`) on a host of its own over the collection's database. It asserts a budget for each kind of request on each path and for the whole purchase request. Each step lowers the budgets to what it reached, so a later change that adds a round trip fails a test.
- **The load test.** `sql/top-statements.sql` lists every kind of statement, not only the twelve that took most time, so resets show. With `--database` and only purchase users, the report adds the statements for each purchase request and says that prepared savepoint statements are not among them.

**2. One connection for a request.**

- **The mechanism.** A scoped `ScopeConnection` in `Flowbit.Infrastructure` opens the connection of the scope's `AppDbContext` once (`Database.OpenConnectionAsync`) and closes it once. While it is open, EF does not close and reopen the connection around a command or a transaction, so the request's statements, its transaction, and its snapshot read use one rent from the pool. The service layer sees a port, `IScopeConnection`, with `HoldAsync` and `ReleaseAsync`.
- **Where.** An endpoint filter on the route groups that `MapFlowbitApiEndpoints` maps. It holds before the handler runs and releases in a `finally` when the handler returns, which is before the response body is written. In a host without the port, such as the contract tests' route surface, the filter passes the request through.
- **Not held.** The AI authoring routes inside the workflows group, which stream for up to 30 minutes and use the database for moments of that.
- **Session state.** With one connection, a session setting would reach the request's later statements. Flowbit sets none: every setting is `SET LOCAL` and every advisory lock is transaction-scoped, as `AGENTS.md` already requires.
- **The pool.** Today a request holds a connection only while a statement or a transaction runs, and a request that finds the pool empty waits at that statement. Held, a request takes its connection at its start and waits there. `Maximum Pool Size` then bounds the requests that use the database at once. Step 4 repeats phase 1's burst of 132 users and compares the waits.
- **What it saves.** 110 of the 133 rents of a plain purchase request, which is 770 of its 1,582 statements, and no round trip.
- **A Worker job.** Not decided by this plan. The evidence's rough count is nine rents a job, most of them in signal-delivery jobs, which open a scope for each delivery. Step 5 counts the rents of each kind of job. A job is given a held connection only if a run with 300 timer users and 8 signal users then shows a gain. It would release before an external call and before it opens a child scope, so that no pooled connection waits on HTTP and no job holds two. *Decided in step 5: not held. The count fell for script, REST, call, and signal-delivery jobs, but the run showed no gain; see [phase 5 step 5](#phase-5-step-5-a-worker-jobs-connections-2026-12-22).*

**3. No automatic savepoint.**

- **The change.** `AppDbContext` sets `Database.AutoSavepointsEnabled` to false when it is created, in every host. A save inside a transaction then sends its batches and nothing else.
- **Three saves keep one.** `WorkflowJobRepository.EnqueueAsync` for a job that names a timer or conditional-boundary occurrence, `TimerSubscriptionRepository.CreateAsync`, and `ConditionalBoundarySubscriptionRepository.CreateManyAsync` catch a unique violation and read the existing row in the same transaction. They save through one helper, `SaveWithSavepointAsync`, which turns the setting on for that save. What they do does not change.
- **Every other failing save ends its transaction today.** The engine catches `WorkflowDomainException`, never a database error, and the six repository saves that report a taken name or key throw a conflict out of their transaction. Without a savepoint PostgreSQL marks the transaction as failed at the statement, and the same rollback follows.
- **A missed path is loud.** Code that went on after a failed save would get `25P02` from its next statement. The full suite runs with the change in step 3, and the tests of the three duplicate paths stay as they are.
- **Phase 4's helper goes.** `SaveInLockingTransactionAsync` saved five changes of a job's state without a savepoint. They become plain saves, and its test stays.
- **What it saves.** 56 of the 60 savepoint round trips of a plain purchase request.
- **Dead index entries.** A row that a transaction locked and then updated inside a savepoint gets a multixact, and no scan marks the index entry of such a version dead; phase 4 found this on `workflow_jobs`. The evidence shows the same on the rows every transition locks: 192 of the 193 replaced versions of task, token, and instance rows carried one. Without a savepoint the update runs under the transaction's own id, as phase 4's test shows for jobs. Step 3 checks that for these rows and measures what the inbox and the instance list read between vacuums with and without savepoints.

**4. Statements with nothing to do.** A new cache of facts for each definition, `DefinitionRuntimeFacts`, sits beside `GatewayTopologyCache` and is keyed by the immutable definition id as it is. A skip is one of two kinds.

*Decided by the definition or the row alone.* The code behind each read acts only on nodes of the current definition that have a property. When no node has it, the read cannot lead to work:

| Skipped | When |
| --- | --- |
| The read of the whole history and of the active tasks for claim inheritance | No user task has a `claimMode` of `previous` or `fromNode`. |
| The read of the active tasks for assignment inheritance | No user task has `requiresAssignment` with an `assignmentMode` other than `fresh`. |
| The read of the active tokens for multi-instance tasks to initialize | No user task has `multiInstance`. |
| The read of the active tokens for inclusive merges to release | No inclusive gateway has one outgoing flow. |
| The inbox-visibility statement | The task row that the request holds has no `InboxVisibilityConditionId`. The statement answers true for such a task. |

*Relying on what is stored.* These skip a statement because no row of that kind can exist for the token or instance:

| Skipped | When | What keeps it true |
| --- | --- | --- |
| The bulk cancellation of conditional-boundary subscriptions | The definition has no conditional boundary. | A version change is blocked while an open subscription's boundary is missing or changed (`open_conditional_boundary_node_missing`, `attached_conditional_boundary_contract_changed`). |
| The bulk cancellation of timer subscriptions and of timer jobs | The node the token leaves is not a timer catch and has no timer boundary. | The same rules for timers (`open_timer_node_missing`, `attached_timer_contract_changed`). |

- **Checked skips.** An option for test hosts, `WorkflowDiagnostics:VerifySkips`, makes every skip of the second kind run its statement after all and throw when it changes a row. For the first kind it runs the read and throws when the result would have led to work. The full suite and both browser suites run once with it on. No production host sets it. *Built in step 6, where the mode also verifies the signal skip; see [phase 5 step 6](#phase-5-step-6-statements-with-nothing-to-do-2026-12-22).*
- **Signal subscriptions** are already skipped by definition (`SignalEventRules.HasSignalWaits`). The new facts follow that rule and move it into the cache.
- **What it saves on the showcase.** 31 of 35 cancellation statements, 9 visibility checks, and the token read for inclusive merges. The showcase has claim and assignment inheritance and a multi-instance task, so those three reads after routing stay for it.

**5. Reads once in a request.**

- **A task with its visit.** `GetUserTaskAsync` loads the task's node execution in the same statement. Today a second statement fetches the visit's id, 20 times in a plain purchase request, and a third loads the visit before the task completes.
- **A task action reads its task once before its lock.** `TakeUserTaskFlowAsync` passes the task it read to `TakeFlowCoreAsync`, which reads it again today. The read under the lock stays.
- **The position passed, not read again.** `LoadVariablesAsync(instanceId, …)` reads the instance, its tokens, and its tasks only to learn the definition and the current node, which every caller already holds. Callers pass them. The same goes for the other places the trace shows the three statements twice with no write between them.
- **A short read for a short answer.** The task-addressed action (`POST /api/user-tasks/{taskId}/flows/{flowId}`) builds the full instance detail, 15 statements, and returns the instance's status, current node, update time, and fault with the positions and the completion. It reads those through a new projection method inside the same snapshot read, in about 7 statements. The values are the same, including the positions of finished tokens. The instance-addressed route returns the full detail and keeps its read.
- **The rule, which answers the open question.** A row read before its lock is read again after it. After the lock, the tracked row is the row. A list that was read without tracking may be used again only while the transaction has saved nothing since.
- **Outside a transaction** a read-only request then answers from one read of the position where today it reads the position twice, moments apart.

#### Migration

None. No table, column, or index changes.

- **Upgrade.** APIs and Workers of both builds can run side by side: no stored shape and no statement's meaning changes.
- **What an operator notices.** A request holds one pooled connection for as long as its handler runs, so the pool bounds concurrent requests; the [deployment guide](../deployment.md#database-connections) will say how to size it. Fewer statements and transactions show in PostgreSQL's own statistics.

#### API and Flowbit.Ui

- **API.** No route, request, or response changes.
- **Flowbit.Ui.** No page changes, so the phase needs no real-browser verification of its own. Both browser suites still run, because every page's requests take the new paths.

#### Tests

- **Characterization of transitions** (`TransitionCharacterizationTests`, against PostgreSQL, written before step 3). Each scenario runs in a database of its own, cloned from a migrated template with lifecycle capture on and a subscription to every event type, through an API host whose Worker jobs the test leases and processes one at a time (`CharacterizationRun`). It records every response body and every row of every table that differs from the template, the captured lifecycle events included, each table in key order. In a database of its own each table's ids follow the order of its inserts, so ids are kept as they are; times become `<time>`, uuids their order of first appearance, and a definition document a short hash of it. The record is taken at the commit before step 3 and committed with the test. Each later step must reproduce it exactly. The record is retired with the next intended change of what a transition writes. Its scenarios:
  - **The showcase:** the plain path, the board vote with its early quorum, a rejection, the reminder's timer boundary firing, and the terminate end.
  - **Starts:** by request, by message, by signal, and by timer, with a business key and with an idempotency key.
  - **Tasks:** claim, unclaim, assign, unassign, claim and assignment inheritance, a visibility condition true and false, an action refused by a flow condition, and a delegated action.
  - **Gateways:** exclusive, parallel fork and join, inclusive split and merge, a complex gateway through a reset, a cancelling join, and a scoped interrupt.
  - **Events:** message catch with a receipt, timer catch, conditional catch in both delivery modes, conditional, timer, and signal boundaries of both kinds, link events, a signal throw and a signal end event.
  - **Activities:** a script and a REST task inline and as jobs, each failing into an error boundary and failing without one; a call activity that completes and one that fails; a multi-instance user task and an automatic multi-instance body.
  - **Administration:** cancel, terminal reactivation, a version change, an administrative action, and a variable update.
- **Budgets** (new; design part 1). The plain and the board-vote purchase request, each kind of request with its own budget.
- **Checked skips.** The full suite and both browser suites with `WorkflowDiagnostics:VerifySkips` on. New tests hold each skip's boundary case: a version change refused while a subscription's boundary is missing, a token that leaves a node with a timer boundary beside one that leaves a node without, and a task with a visibility condition beside one without.
- **Savepoints** (new and existing). After a task action, the new versions of its task, token, and instance rows have the transaction's own id as `xmin`, the check phase 4 uses for jobs. The duplicate enqueue and the two duplicate subscription saves still return the existing row. A save that PostgreSQL refuses, such as a null character in a value, still answers its mapped `400` and leaves nothing behind.
- **The scope's connection** (new). One connection for each request, from the budget test. The connection is back in the pool before the response body is written and after a handler that throws. With a pool of 2 and 8 requests at once, every request completes. A contract-test host without a database maps and serves its routes.
- **Reads** (existing). The statement counts in `InboxVisibilityPostgresApiTests`, `UserDelegationTaskAccessApiTests`, and `UserTaskApiTests` change to the new counts. `SnapshotReadCoverageTests` gains the acknowledgement read: its statements run in one repeatable-read transaction.
- **Existing suites.** The lock-order and capture tests, the full suite, and both browser suites, because the acceptance suite runs Workers.

#### Documentation

- [Deployment](../deployment.md): under [database connections](../deployment.md#database-connections), that a request holds one connection and what the pool size now bounds; the new figures in [capacity planning](../deployment.md#capacity-planning); in the upgrade notes, that both builds can run together.
- [Runtime reference](../../Flowbit/README.md): the scope's connection, saves without savepoints, and the facts that skip statements.
- `AGENTS.md`: a save that goes on after a database error must ask for its savepoint; a new kind of row that a token or an instance can own needs its cancellation or lock, and a fact with a checked skip if it is to be skipped; the connection is released before an external call; the budget test and how to lower a budget.
- The load test's [README](../../Flowbit/tools/LifecycleLoadTest/README.md): the statement profile, and what `pg_stat_statements` does not count.
- This page: the results, and each criterion checked or explained. The [API reference](../api-guide.md), the [Flowbit.Ui guide](../ui-guide.md), and the [database schema reference](../database-schema.md) do not change.

#### Steps

1. **Make the measurement repeatable.** Add the budget test with today's counts as its budgets, and the load test's changes (design part 1). Repeat the profile and one traced purchase request at the current commit, and compare with the evidence.
2. **Record the characterization** at the current commit, and show that its scenarios reach every case in the list.
3. **Turn automatic savepoints off** (design part 3). Run the full suite. Measure the budgets, three purchase runs in alternation with the build before, and what the inbox and the instance list read after 30 minutes of purchase runs without a vacuum, for both builds.
4. **Hold one connection for a request** (design part 2). Measure the budgets, three purchase runs in alternation, the burst of 132 users with the pool at 60, and 8 users with the pool at 8.
5. **Count a Worker job's rents,** with the periodic services subtracted, for timer, script, REST, and signal-delivery jobs. Hold a connection for a job only if the count and a run with 300 timer users and 8 signal users both show a gain.
6. **Add the facts and the skips** (design part 4), first those decided by the definition alone, then those that rely on what is stored. Run the full suite and both browser suites with checked skips on.
7. **Change the reads** (design part 5), one at a time, each with its budget.
8. **Measure every criterion,** and the neighbours:
   - three runs of 8 purchase users in alternation with the build before the phase, and the 300-request profile;
   - 300 timer users with 8 signal users, two runs of each build, for the Worker's jobs a second and its waits;
   - the read probes on the open-task and the combined database, and three purchase runs on the combined database;
   - two APIs and two Workers with `sql/replica-checks.sql`, and the deadlocks and rollbacks of every run;
   - the full suite and both browser suites.
9. **Update the documentation** listed above, and record the results on this page and in [capacity planning](../deployment.md#capacity-planning).

Steps 3 and 4 depend on nothing but steps 1 and 2 and can land in either order. Step 6 and step 7 can each land on their own. A step that the characterization or a checked skip refuses is dropped and recorded here.

#### Risks of this design

- **A transition writes something else.** It is the phase's main risk, and it would be silent. The characterization, the capture tests, and the rule that no save is moved across a statement that reads contain it. Nothing in the plan changes the order of two writes.
- **A skip misses a row.** A subscription that is not cancelled stays open on a token that has moved. Its timer job then fires against an activation that has ended, where the fence refuses it, or a conditional boundary is evaluated for a host that is gone. That is wasted work and a wrong row in the instance's waits, not a wrong transition, which is why the plan skips cancellations and no lock. The version-change rules, the checked run, and the boundary tests contain it; a later feature that lets a token own a new kind of row must add its fact, and `AGENTS.md` will say so.
- **A save that should have continued.** A fourth save that catches a database error and goes on would fail its transaction with `25P02`. That is loud; the suite and the audit of every `catch` in the evidence are the checks.
- **The pool bounds requests.** A handler that waits on something other than the database holds a connection meanwhile. The longest such wait is a synchronous REST service task, which holds a transaction and so a connection today. A pool that was large enough for statements may be too small for requests under a burst; step 4 measures it, and the guide will say to size the pool for concurrent requests.
- **A connection held across a long response.** The filter releases before the body is written. A route that streams from the database after its handler returns would open a connection again, as today.
- **One read where there were two.** A read-only request that reads the position once can no longer notice a change between its own reads. It answers from a state that existed, as a request that arrived a moment earlier would.
- **The machine decides the rate.** The test machine is 94–97% busy with 8 users, and the load test with Docker's virtual machine uses about one of its four processors. The rate criterion is an estimate from processor time per request; it is measured, not derived.
- **A record in the tests.** The characterization is a stored record of today's writes. A later change that means to alter them must replace it and not edit it line by line.
- **Budgets that only fall.** A change that needs one more statement must raise a budget in the same commit, which is the point: the reason is then reviewed.

### Phase 6: smaller rows (effort M)

1. Measure what fills a `node_executions` row, and store its role and node snapshots once for each task or policy if they repeat.
2. Decide from the history database whether any table needs partitioning. Record the decision either way.

### Webhook capture lookup (effort S, one migration)

Not a phase; it can ship with phase 1 or on its own, as the open question decides. No step may change which subscriptions an event reaches, the order of their ids, or the capture rules of [INT-01](int-01-outbound-lifecycle-webhooks.md).

1. Make the problem repeatable. Give the load test an option that leaves out `--mi-commit`'s analysis. Keep INT-02's psql check as a script under `Flowbit/tools/LifecycleLoadTest/sql/`. The check takes the statistics while the subscriptions are paused, resumes them, and times 1,001 calls, once in a table of 100 subscriptions and once with 100 archived ones beside them. Add a setting with fewer active subscriptions, which INT-02 did not measure.
2. Write the fix the open question chooses, in a migration that replaces `flowbit.lifecycle_event_targets` and keeps its signature, its `STABLE` and `SECURITY INVOKER` markings, and its `search_path`.
3. Add a test that compares the old and the new function over generated subscriptions: every state, a family filter or none, every event type, and several revisions for one subscription. Run the capture test classes and the whole-suite producer sweep with `FLOWBIT_TEST_LIFECYCLE_CAPTURE=all`.
4. Measure the psql check and `--mi-commit` with 100 subscriptions, with the analysis and without it, two runs each. Record them here and in [capacity planning](../deployment.md#webhooks).
5. If the targets hold without the analysis, remove the `ANALYZE` advice from the deployment guide and the analysis from the load test, or keep both and say why.
6. Update the [database schema reference](../database-schema.md) for the replaced function, and INT-02's finding.

### Remaining evidence

Not a phase; each can run when its condition is met.

1. Run two API replicas and two Workers with PostgreSQL on its own server, and record how throughput and job waits scale. On one machine they were correct but no faster.
2. Add a rate limit to the load test, run one hour at half the saturation rate, and record the slowest requests, the database's growth, and any incident.
3. Find the cause of the stalls, and document a PostgreSQL setting if one fixes them.
4. Build a large database from more varied work: several workflows, open tasks at every step, and timer and signal cases.

### Documentation and tests

- **Documentation:** [deployment](../deployment.md) for configuration, Worker options, capacity planning, retention, and upgrade rules; [getting started](../getting-started.md) for changed commands; the [database schema reference](../database-schema.md) for each new index; the [API reference](../api-guide.md) if totals or search limits change; the [Flowbit.Ui guide](../ui-guide.md) for the Retention page; [engine settings](../engine-settings.md) only if a phase adds a setting; the [runtime reference](../../Flowbit/README.md) and `AGENTS.md` for any changed Worker, retention, or persistence invariant.
- **Tests:** the existing suite for every phase; the comparison of old and new inbox statements in phase 2; the retention tests in phase 3; lease, fairness, and starvation tests in phase 4; the lock-order and capture tests around each step of phase 5. Phase 3 changes text on the Retention page, which needs [real-browser verification](../../AGENTS.md#mandatory-real-browser-ui-verification); no other phase changes Flowbit.Ui.
