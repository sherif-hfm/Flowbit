# PERF-01: Throughput and Worker capacity

[Enhancement backlog](README.md) · [Capacity planning](../deployment.md#capacity-planning) · [Documentation home](../index.md)

| Field | Value |
| --- | --- |
| Status | In progress since 2026-12-07: phases 1, 2, and 3 are implemented and measured, see [phase 1 results](#phase-1-results-2026-12-07), [phase 2 results](#phase-2-results-2026-12-09), and [phase 3 results](#phase-3-results-2026-12-12). Phase 3's measurements found that inboxes slow down between vacuums of `user_tasks`; a migration now has autovacuum vacuum the table sooner, see [vacuuming `user_tasks`](#vacuuming-user_tasks-2026-12-12). Phases 4 to 6 are planned later: see [status by part](#status-by-part). The phase order and the first release were agreed on 2026-11-26, after the wider load tests. |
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

The first release is phases 1 to 3, and all three are implemented, as [status by part](#status-by-part) says. Each later phase is planned and released on its own. A smaller item found by [INT-02](int-02-webhook-verification-follow-ups.md) is planned beside the phases: the [webhook capture lookup](#webhook-capture-lookup-effort-s-one-migration), which can cost 18 times as much while the subscription statistics are stale.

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

- **A share of Worker slots for activity jobs** (phase 4). Targets: with 300 timer users and 8 signal users at the default slots, activity jobs begin within 0.5 seconds of their due time at the median and 2 seconds at p95, and timer jobs within 0.3 seconds at p95. With 600 timer users, a signal delivery begins within 5 seconds at p95 while timer jobs are queued.
- **Fewer statements for each transition** (phase 5). Target: at most 550 statements for one purchase request, 40% fewer than 908, with every change measured by the statement profile.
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

Later phases:

- **Stalls.** What caused the 6-to-8-second stalls in two runs without preparation: checkpoints on the Docker disk, or something in Flowbit?
- **The Worker's idle slots.** Is the wait in the ranking query, in running one acquisition round at a time, or in picking control jobs first? Measure with the acquisition telemetry before choosing a design.
- **A share for activity jobs.** Reserve slots with a new option, or alternate which class is picked first? What happens to deployments that tuned `ActivityConcurrency`?
- **Repeated reads.** Which reads may be reused inside one transaction? A row read before its `FOR UPDATE` lock must be read again after it.
- **Fewer saves.** Does combining `SaveChanges` calls change the lock order, the order the commit-time triggers see, or what an error boundary keeps when a script fails?
- **Savepoints.** Does any path depend on EF's automatic savepoint to continue a transaction after a failed save?
- **Synchronous REST calls.** Should saving warn about a service task without `asyncBefore` whose timeout is long?
- **How far to go.** What throughput is enough? Phase 5 is the costly one, and its target should come from a real deployment's needs.
- **The capture lookup.** Which fix should it get?
  - Rewrite `lifecycle_event_targets` so that no row estimate can multiply its work, for example by reading each active subscription's current revision through its primary key.
  - Or refresh the statistics when subscriptions change state.
  - Or both.

  Should it ship with phase 1, or on its own?

  Proposed on 2026-12-07 and not yet agreed: the rewrite, because refreshed statistics can go stale again, shipped on its own after phase 1, because the function runs inside every captured commit.

## Plan

Each phase ends with its figures recorded on this page and in [Capacity planning](../deployment.md#capacity-planning).

### Status by part

Set on 2026-12-07, updated on 2026-12-09 when phase 2 was planned and then implemented, and on 2026-12-11 and 12 when phase 3 was planned, implemented, and measured. Phases 1 to 3 are implemented. The steps under phases 4 to 6 are an outline, and each of those phases needs the parts of a [written plan](README.md#writing-a-plan) that apply to it before its work starts.

| Part | Status | Before work starts |
| --- | --- | --- |
| Phase 1: quick fixes | Implemented | Implemented and measured on 2026-12-07 and 08; see its [results](#phase-1-results-2026-12-07). Two of its criteria are not met and pass to phase 2: inboxes on 250,000 open tasks take up to 1.35 s, not 1.2 s, and with prepared statements the inbox keeps generic plans, by the user's decision. |
| Phase 2: reads at scale | Implemented | Planned and implemented on 2026-12-09, and measured the same day; see its [results](#phase-2-results-2026-12-09). The user chose to move the test databases' timer jobs one year later. Three changes went beyond the plan, each because a measurement asked for it: task distribution's statements, the multi-instance condition of task management, and the Worker's lease statement for queued jobs. |
| Phase 3: retention | Implemented | Planned on 2026-12-11 from the [phase 3 evidence](#phase-3-evidence-2026-12-11), agreed by the user with all three decisions as proposed, implemented the same day, and measured on 2026-12-11 and 12; see its [results](#phase-3-results-2026-12-12). One addition went beyond the plan because a measurement asked for it: the preview answers at once for an empty table. |
| Vacuuming `user_tasks` | Implemented | Found by phase 3's measurements, decided by the user on 2026-12-12 as proposed in [open questions](#open-questions), implemented and measured the same day; see [vacuuming `user_tasks`](#vacuuming-user_tasks-2026-12-12). |
| Phases 4 to 6 | Not planned | Each is planned on its own after the first release, starting from its own measuring step. |
| Webhook capture lookup | Needs a decision | The choice of fix and of when it ships. Its steps are otherwise complete. |

### Risk to current features

No phase is meant to change what a workflow does, what an API returns, or what a page shows, except where an open question above decides otherwise. That is an intention, not a guarantee, and the risk differs by phase:

| Phase | Risk | What could go wrong | What contains it |
| --- | --- | --- | --- |
| 1. Quick fixes | Low | Building an index on a large table can hold its writes. Without JIT, a rare heavy statement over many rows may run slower. A host that keeps running through a schema change can fail on a prepared statement until it reconnects. A deployment behind a transaction-mode connection pooler cannot use prepared statements. PostgreSQL may reuse one plan where a fresh plan was faster, which matters most on a large database. A pool that is too small makes requests wait for a connection. | The index is measured by hand first. The settings are connection-string or database values, so a deployment can turn them off without a new build. The test suites and the probes on the large databases run with them on before they become defaults. |
| 2. Reads at scale | High | The inbox statement carries the rules for who sees a task: roles, assignment, claims, delegation, one item per actor, and visibility conditions. A rewrite could show or hide a task wrongly, or change a count, an order, or a page. A wrong wake-up time could start Worker jobs late. | The existing inbox and search tests, a test that compares the old and the new statements over generated data, and the probes. The Worker still polls on its interval if a wake-up is missed. |
| 3. Retention | Medium | Removing more in a run holds locks longer and writes more, which can slow running work. A mistake could remove a protected row, or history without its pruned marker. A saved position that passes an instance too early leaves its rows forever. | The existing retention tests and protections, the busy-queue check, a test that compares what retention leaves with what the rules allow, and a purchase run beside retention. |
| 4. Worker job picking | Medium | A mistake could starve timer jobs in place of activity jobs, or break the one-job-for-each-instance rule. Under overload, timers start later than today because activity jobs take a share. | The change stays inside job leasing. The existing lease and fairness tests keep running, and a new test holds a backlog of each class. |
| 5. Fewer statements | High | This phase edits the transaction code of the engine. A reused row can be stale, a combined save can change the order that webhook capture or an error boundary sees, and such faults may show only under concurrency. | One step at a time, each behind the existing engine tests, the lock-order and capture tests, and a rerun of the load test. A step that cannot be shown safe is dropped. |
| 6. Smaller rows | Medium | Moving the snapshots out of `node_executions` needs a migration and changes what the node-activity pages read. | A migration with a backfill, the node-execution API tests, and a browser check of the Activity pages. |
| Capture lookup | Medium | The function runs inside the commit of every captured transition. A mistake could record an event for the wrong subscriptions, miss one, or fail the commit. | The capture tests, a test that compares the old and the new function over generated subscriptions, and the whole-suite producer sweep. |

What is verified so far: phases 1 and 2 are implemented and measured; see [phase 1 results](#phase-1-results-2026-12-07) and [phase 2 results](#phase-2-results-2026-12-09). One phase 1 risk showed: with preparation on, a host that runs through a migration that changes a returned column fails some requests once, so the deployment guide asks for a restart around such migrations. Phase 2's inbox, task-management, and task-distribution statements return what the replaced ones returned over generated data, and its node-execution page what the index walk returned, in tests that compare them. Two phase 2 risks showed in measurement and were handled: the new job index made the Worker's unchanged lease statement read every queued entry, so that statement now reads the clock once, and a business-key inbox read the business key once per candidate selection, so it now reads it once. A third stays: a search that passes the limit only because the cache is cold is refused where it used to finish slowly. Phase 3 is implemented and measured; see [phase 3 results](#phase-3-results-2026-12-12). What it leaves matches a fixpoint of the rules over generated data with batch sizes 1, 7, and 250, and beside the purchase load it cost at most 2.8%, also during an autovacuum of `node_executions`. Its measurements showed a phase 2 risk that phase 2's short runs could not: inboxes slow down between vacuums of `user_tasks`. A migration now has autovacuum vacuum that table once 1% of it is dead, and in 3 hours of purchase runs the inbox no longer slowed; see [vacuuming `user_tasks`](#vacuuming-user_tasks-2026-12-12). No change of a later phase has been tried.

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

### Phase 4: the Worker's job picking (effort M)

1. Measure first, at 300 and 600 timer users with phase 1 in place: how long an acquisition round takes, how many rounds run each second, how many slots are busy, and how many jobs of each class are due.
2. Give activity jobs a guaranteed share when both classes have due jobs, and keep timers first otherwise. Keep the fairness key and `MaxPerInstance`.
3. If step 1 shows the ranking query slows as the due queue grows, bound the rows it ranks.
4. Add a test that holds a backlog of due control jobs and shows an activity job starts, beside the existing lease and fairness tests.
5. Review the defaults of `MaxConcurrency` and `ActivityConcurrency` against the new figures, including the calls a Worker makes at once for [REST service tasks](../deployment.md#rest-service-tasks), and document how to size them.
6. Record the runs. Tell [EVENT-04G](event-04g-parallel-signal-delivery.md) what changed, because it also divides activity slots.

EVENT-04G landed first and changed the same leasing code; rebase this phase on it. `WorkflowJobLeaseRequest` has a last parameter, `MaxSignalShareCount`, which the dispatcher fills with `FlowbitWorker:SignalShareConcurrency` minus its running share jobs. Each of the three acquisition queries in `SelectAndLeaseClassAsync` has the condition `@signal_shares_allowed OR j."Kind" <> 'signalBroadcastDeliver' OR j."Phase" <> 'deliverShare'` before its fairness ranking, and returns `is_signal_share`; the selection loop counts share jobs against the bound. `GetQueueStatisticsAsync`, retention's overload check (`IsRuntimeBusyAsync`), the `flowbit.worker.queue.lag` histogram, and `GetNextWakeAtAsync(includeSignalShares)` leave share jobs out. A guaranteed activity share should count share jobs as activity jobs and keep the share cap as a separate bound inside the activity slots.

### Phase 5: fewer statements for each transition (effort L)

Run the statement profile before and after each step, and land each step on its own. No step may change the lock order, an activation fence, what the commit-time triggers capture, or any API response.

1. Hold one connection for a request or job scope, so a request resets its connection once, not ten times.
2. Skip the cancellation statements for conditional-boundary subscriptions, timer subscriptions, and jobs when the definition has no element that could own one.
3. Write `workflow_instances."UpdatedAt"` once in a transaction.
4. Reuse the instance, token, and task rows a transaction has already locked and read.
5. Combine the saves of one transition so inserts and updates are sent in batches, and turn off automatic savepoints where nothing depends on them.
6. Record throughput, the statement count, and the lock and deadlock checks after each step.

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
