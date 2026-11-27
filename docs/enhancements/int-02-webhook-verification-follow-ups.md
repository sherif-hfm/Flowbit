# INT-02: Webhook verification follow-ups

[Enhancement backlog](README.md) · [Documentation home](../index.md)

| Field | Value |
| --- | --- |
| Status | Done |
| Category | Integration verification |
| Effort | M–L, revised from M by the plan review for its volume: ten acceptance scenarios, twenty producer cases, load-tool changes, and three rehearsals. No product code changed. |
| Priority | Not ranked |
| Depends on | [INT-01](int-01-outbound-lifecycle-webhooks.md) |
| Related | [EVENT-04D](event-04d-webhook-events-for-signal-broadcasts.md), [PERF-01](perf-01-throughput-and-worker-capacity.md), [INT-03](int-03-signing-with-an-unreadable-previous-key.md) |

## Summary

Complete the remaining performance, acceptance, producer-coverage, and recovery verification for outbound lifecycle webhooks. On 2026-11-10, the user approved deferring this work and marking INT-01 Done for its revised first-release scope. This item kept the deferred checks. Its [plan](#plan) says how each check is made and what counts as its evidence, and the checks were carried out on 2026-11-27; [Current state](#current-state) records each result and what was not done.

## Why it adds value

- Measures capture overhead and delivery capacity under representative load.
- Adds repeatable evidence for process crashes, receiver deduplication, producer paths, and key recovery.

## First release acceptance criteria

The plan of 2026-11-27 revised these criteria, and the user agreed the revisions with the plan. Each criterion now names where its evidence comes from. The first says when an unmet target counts as investigated, and the fifth says what stands in for another host. Nothing is removed. The [plan review](#plan-review-of-2026-11-27) of the same day added the repeated runs and the concurrent starts to the first criterion and the producer sweep to the fourth.

- [x] **Performance.** Record capture cost with 0, 1, and 100 subscriptions, from at least two runs each, for the purchase-request load, for concurrent starts, and for a 1,000-child multi-instance commit. Measure delivery throughput against the INT-01 targets: at least 25 deliveries per second for one subscription and 100 across subscriptions for one Worker, using defaults and a receiver whose measured answer time is 100 ms. Record database transactions per delivery. For each unmet target, record its cause and the measurement that shows it; a change to the dispatcher is a separate decision ([section 3](#3-performance)). *Met on 2026-11-27: [performance](#performance-package-a-2026-11-27). Both targets are met on a quiet machine, and the misses of 2026-11-25 came from that measurement. A finding about stale subscription statistics went to [PERF-01](perf-01-throughput-and-worker-capacity.md#webhook-capture-lookup-effort-s-one-migration).*
- [x] **Browser lifecycle.** The Worker-enabled acceptance suite covers the full subscription and delivery lifecycle in Chromium: create, test, activate, edit, pause and resume, signing-key rotation and revocation, failures, single and bulk retry and discard, automatic pause, archive, and a `signalBroadcast.*` delivery. The management pages are checked at 1440×900, 1024×768, and 390×844 ([section 5](#5-browser-lifecycle-scenarios)). *Met on 2026-11-27: [W1 to W7](#browser-lifecycle-and-several-workers-packages-b-and-c-2026-11-27).*
- [x] **Several Workers.** The same suite runs at least two Worker processes against a fixture-owned receiver: delivery shared within each subscription's concurrency, a hard stop after the receiver accepted a request, lease recovery by the other Worker, redelivery with the same `webhook-id` and bytes, and a receiver that deduplicates ([section 6](#6-scenarios-with-several-workers)). *Met on 2026-11-27: [W8 to W10](#browser-lifecycle-and-several-workers-packages-b-and-c-2026-11-27), three passes in a row.*
- [x] **Producers.** PostgreSQL tests assert captured event types, identities, and payloads for message-start and administrative-action paths. Duplicate and unchanged requests and rolled-back mutations record nothing. The whole-suite producer sweep passes again at the current commit ([section 7](#7-producer-assertions)). *Met on 2026-11-27: [P1 to P20 and the sweep](#producer-assertions-package-d-2026-11-27).*
- [x] **Recovery.** Rehearse restoring the key ring on a separate stack and the certificate-loss procedure in the [deployment guide](../deployment.md#signing-keys-and-the-key-ring), recording prerequisites, steps, and outcomes, and correct the guide where the rehearsal shows a gap. No second machine is available, so a second stack and a Linux container stand in for another host ([section 8](#8-recovery-rehearsals)). *Met on 2026-11-27: [three rehearsals](#recovery-rehearsals-package-e-2026-11-27); the guide was corrected.*

## Later releases

None for this item. New webhook capabilities remain outside it. The work left two findings, which [Current state](#current-state) names: a capture lookup that depends on subscription statistics, now planned in [PERF-01](perf-01-throughput-and-worker-capacity.md#webhook-capture-lookup-effort-s-one-migration), and a proposal about signing after a certificate loss, recorded as [INT-03](int-03-signing-with-an-unreadable-previous-key.md).

## Current state

Done on 2026-11-27. The user agreed the [plan](#plan) after its [review](#plan-review-of-2026-11-27), and the work was carried out the same day. A verification pass then corrected the records, the guide, and the kept evidence, and the user set the status. Each package's record follows, and every criterion above is ticked with its evidence.

Not done, each recorded where it applies:

- **Bash commands.** The load tool's Bash commands were not run; only PowerShell was.
- **Two certificates in one key ring.** The loss of one of them cannot be rehearsed in a bounded run.
- **Pages in the three rehearsals.** They ran without a UI; the pages were read only in the run of the corrected loss steps.
- **Fewer than 100 active subscriptions.** The cost of stale subscription statistics was measured only at 100.
- **One acceptance failure outside this item.** It was seen once in the full acceptance run, passed alone, and was not investigated.

Two findings came out of the work:

- **Stale subscription statistics** can make the capture triggers' lookup 18 times as costly ([performance](#the-1000-child-commit-measured)). On 2026-11-27 the user placed the fix in [PERF-01](perf-01-throughput-and-worker-capacity.md#webhook-capture-lookup-effort-s-one-migration).
- **Signing after a certificate loss.** Signing with the current key when a previous key cannot be unprotected would remove a trap in the recovery steps ([rehearsal 3](#rehearsal-3-the-certificate-is-lost)). On 2026-11-27 the user recorded it as [INT-03](int-03-signing-with-an-unreadable-previous-key.md).

The subsections after the records keep the evidence as it stood before the plan.

### Performance (package A), 2026-11-27

Carried out at commit `e1ffd38` with the load-tool changes in the working tree. No product code changed. The machine is the reference machine of [Open questions](#open-questions), with 4 logical processors and 32 GB:

- **Database.** PostgreSQL 17 in a Docker Desktop container of its own, with `--shm-size=1g` and `pg_stat_statements`. The C1 and C2 runs shared one database and the delivery runs another, so each grew from run to run; the settings were taken in turn to spread that. Each multi-instance run had a database of its own.
- **Hosts.** The API and one Worker were published in Release to one disk and run in Development with DevelopmentToken and warning-level logs. They used a key-ring certificate made for the runs and the default webhook settings.
- **Beside the runs.** The idle Compose stack and two idle PostgreSQL containers ran throughout, as on 2026-11-25. No build, test suite, or other stack ran.
- **Round trip.** One `SELECT 1` from the host took 0.73 ms at p50 and 0.98 ms at p95.

Every figure below comes from two runs or more. The figures describe one development machine.

- **The tool.** Every change of [section 3](#load-tool-changes) is in the load test's [README](../../Flowbit/tools/LifecycleLoadTest/README.md), with PowerShell and Bash commands. Every option was exercised in PowerShell through these runs; the Bash commands were not run. The runs led to two corrections in the tool:
  - `--mi-commit` now analyzes the subscription tables after each change of the active subscriptions, for the reason in the [1,000-child commit](#the-1000-child-commit-measured) below.
  - Its cleanup read a subscription's revision from the wrong member and stopped after the report. It now archives its subscriptions.
- **What the tool does not report.** It prints processor use only for runs with webhooks, so the C1 and C2 runs without subscriptions have no processor line.
- **Commands.** Each run was `dotnet LifecycleLoadTest.dll --api http://127.0.0.1:25017 --database <connection string>` with the options below. The webhook runs added `--pg-container`, `--worker-pid` or `--worker-pid-file`, `--other-pid` with Docker Desktop's backend processes, and, for D, `--worker-metrics http://127.0.0.1:28081`:

  | Run | Options |
  | --- | --- |
  | Round trip | `--ping 2000` |
  | C1 | `--users 8 --duration 180`, and with subscriptions `--webhooks <1 or 100> --stub 5099 --webhook-wait 0` |
  | C2 | `--starts-only --users <16 or 32> --duration 60`, and with subscriptions the same three options |
  | D1 to D4 | `--users 16 --cases 1700 --park-at manager --no-browse --webhooks <1 or 10> --webhook-backlog --webhook-wait 1800 --webhook-concurrency 4 --stub 5099 --stub-delay-ms <100, 0, or 91>` |
  | D5 | The same with `--webhooks 8 --webhook-concurrency 2 --stub-delay-ms 100`; the second pair's Worker ran with `--Webhooks:MaxConcurrentSends 32 --Webhooks:ConnectionPoolSize 36` |
  | Commits | `--stub 5099 --mi-commit <1000 or 100>` |
  | Fanout | `--stub 5099 --mi-commit 1000 --mi-subscriptions 100 --mi-warmups 0 --mi-repeats 1 --mi-fanout` |

  For each D run the Worker ran with delivery off while the backlog was built, and was restarted with `--Webhooks:DeliveryEnabled true` when the tool reported the backlog ready. After the window, `sql/webhook-delivery-phases.sql` and `sql/top-statements.sql` read the same database. `pg_stat_statements` was reset before the backlog was built in D1 to D3, and at the restart in D4 and D5, so only D4 and D5 give statements for the delivery window alone. The transactions and statements of one delivery do not depend on that reset: the tool reads its own counters at the window's ends.

#### Capture cost under load, measured

The Worker's delivery was off, and every subscription took every event type.

C1, 8 purchase-request users for 3 minutes:

| Subscriptions | Purchase requests per second | Change | **Approve**, p50 | Database growth per request | Processors busy: machine / PostgreSQL |
| ---: | --- | ---: | --- | --- | --- |
| 0 | 3.64, 3.76 | — | 347–350 ms | 52–59 KB | not reported |
| 1 | 3.48, 3.44 | −6% | 373–377 ms | 63–69 KB | 3.90 / 1.97–2.00 of 4 |
| 100 | 3.23, 3.34 | −11% | 385–392 ms | 765–795 KB | 3.89–3.92 / 2.24–2.27 of 4 |

The two runs of each setting differ by 1% to 3%, and the changes are close to those of 2026-11-25, −7% and −11%. No session waited on a lock for long: the average was 0.1 or less in every run.

C2, `--starts-only` for 1 minute. The change is from the median at 16 users and the mean at 32:

| Users | Subscriptions | Starts per second | Change | Start request, p50 | Sessions waiting on a lock, average / most | Growth per start |
| ---: | ---: | --- | ---: | --- | --- | --- |
| 16 | 0 | 35.90, 41.35, 42.58 | — | 348–401 ms | 0.1–0.2 / 4 | 10–12 KB |
| 16 | 1 | 37.32, 37.66, 39.08 | −9% | 378–400 ms | 0.4–0.6 / 3 | 11–13 KB |
| 16 | 100 | 33.61, 37.44, 38.14 | −9% | 388–417 ms | 0.4 / 5 | 53–63 KB |
| 32 | 0 | 43.36, 45.12 | — | 664–689 ms | 0.5–0.9 / 6 | 11–13 KB |
| 32 | 1 | 41.26, 42.01 | −6% | 708–716 ms | 2.0–2.1 / 9 | 13–14 KB |
| 32 | 100 | 38.21, 41.04 | −10% | 724–768 ms | 1.5–1.6 / 9 | 37–42 KB |

- **A third run at 16 users.** Two runs at 16 users differed by more than 10%, with 0 and with 100 subscriptions, so all three settings got a third run. The first run without subscriptions was the first after the API started; the third round began with a warm-up run that is not counted.
- **The machine.** It was saturated in every run with subscriptions: 3.91–3.96 of 4 processors busy, 2.19–2.40 of them PostgreSQL.
- **Against 2026-11-25.** That day's 42.9 starts per second with 16 users and no subscription agrees with 41.35 and 42.58 here.
- **Lock waits.** Every start that stores an event also notifies, and PostgreSQL commits notifying transactions one at a time. At 32 users the sessions waiting on a lock rose from under 1 to about 2 with subscriptions, which fits that, although the sample does not name the lock. The cost of capture for starts, 6% to 10%, is about its cost for whole purchase requests.
- **Statistics in the first minute.** The 100-subscription runs of C1 and C2 created their subscriptions as each run began, so their first minute may include the [statistics effect](#the-1000-child-commit-measured) found below. It was not measured apart. At most it adds the difference between 1 and 100 subscriptions in these tables: 0 to 4 percentage points for C2, whose runs last one minute, and 5 for C1, whose runs last three.

#### The 1,000-child commit, measured

The tool's own family, as [planned](#the-1000-child-commit), with no Worker running. Each setting had two warm-up and ten measured repetitions, taken in turn, in two runs on new databases. Each figure is the median request time of one run. A request's time includes the API's work around its commit, which is the same in every setting.

| Children | Subscriptions | Start, ms | Stop, ms | Events per commit | Bodies, start / stop | `lifecycle_events` growth, start / stop | Write-ahead log, start / stop |
| ---: | ---: | --- | --- | ---: | --- | --- | --- |
| 1,000 | 0 | 294, 296 | 206, 214 | 0 | — | — | 3,547–3,832 / 3,991–4,139 KiB |
| 1,000 | 1 | 416, 412 | 315, 316 | 1,001 | 399 / 433 KiB | 578 / 800 KiB | 4,634–4,779 / 5,121–5,185 KiB |
| 1,000 | 100 | 458, 463 | 374, 406 | 1,001 | 399 / 433 KiB | 1,789–1,790 / 1,727 KiB | 5,404–5,566 / 5,889–5,938 KiB |
| 100 | 0 | 101, 102 | 85, 90 | 0 | — | — | 361–362 / 396–397 KiB |
| 100 | 1 | 115, 116 | 100, 101 | 101 | 40 / 44 KiB | 52 / 84 KiB | 472–473 / 507 KiB |
| 100 | 100 | 129, 128 | 119, 115 | 101 | 40 / 44 KiB | 178 / 181 KiB | 550–551 / 584–586 KiB |

- **Against the levels to raise.** With 1,000 children and 100 subscriptions, the start commit took 1.6 times as long as without subscriptions and the stop commit 1.8–1.9 times. The longest measured request took 651 ms. Both are well below 5 seconds and five times, but only with the subscription tables analyzed, as the next bullet explains.
- **Finding: statistics from while the subscriptions were paused.** The first run never analyzed the subscription tables, and the next two analyzed them only while every subscription was still paused. With 100 subscriptions their commits took 1.3–1.4 seconds for the start and 1.4–1.8 seconds for the stop for about the first minute of each run, and then fell to the figures above. In the first run's medians, the start took 4.3 times as long as without subscriptions and the stop 6.7 times, above the plan's level of five. The cause:
  - **Where the time went.** `pg_stat_user_functions` over three such repetitions charged 5.8 of the 6.7 seconds spent in `capture_user_task_lifecycle` to `lifecycle_event_targets`, 0.97 ms for each of its 6,006 calls.
  - **The plan.** The statistics were taken while every subscription was paused, so the planner expects one active subscription. It joins in a nested loop that reads every revision row once for each active subscription, which is 100 times about 100 rows, each with an array test.
  - **What ended it.** In the first run, autovacuum analyzed `webhook_subscription_revisions` at about the time the rounds turned fast; the rounds carry no timestamps, so the match is to within a few seconds. For the other runs only each table's last analysis time is known. The two later runs, whose tool analyzed after every change, had no slow round at all.
  - **Reproduced in one database.** In psql, with 100 subscriptions and 100 revisions and statistics taken while all were paused, 1,001 calls took 952–1,011 ms. After `ANALYZE` the planner joined by hash and the same calls took 51–56 ms, 18 times faster.
  - **It depends on the table's size.** With 200 subscriptions in the table, 100 of them archived, the same stale statistics gave an index lookup for each active subscription: 124–137 ms, against 81–84 ms after `ANALYZE`. The slow plan needs both the wrong estimate and a revisions table small enough that the planner scans it.
  - **When it happens in a deployment.** Autovacuum analyzes the table only after 50 rows plus a tenth of it have changed. A deployment with many active subscriptions and few rows beside them, whose tables were never analyzed or were analyzed while most subscriptions were paused, keeps the slow plan until that many changes accumulate. Every captured event then pays the cost, not only multi-instance commits. The cost with fewer than 100 active subscriptions was not measured.
  - **Raised with the user.** On 2026-11-27 the user placed the fix in [PERF-01](perf-01-throughput-and-worker-capacity.md#webhook-capture-lookup-effort-s-one-migration); this item changes no product code. The tool now analyzes the tables after each change so that it measures the steady state.
- **Fanout.** One more repetition with 100 subscriptions ran on its own database. A Worker whose delivery was off then created 200,200 deliveries within 21.5 and 21.9 seconds of the first event being recorded: 9,151 and 9,316 deliveries per second. `webhook_deliveries` grew 180.3–180.4 MB, 944–945 bytes per delivery with its indexes. These repetitions' commits ran before the analysis and are not counted above.

#### Delivery rate and transactions, measured

Each run delivered a backlog built beforehand with `--webhook-backlog --park-at manager --no-browse` from 1,700 parked purchase requests: 5,100 deliveries to each subscription. Nothing else ran during the delivery window. Each subscription had concurrency 4, except in D5. Transactions and statements are per delivery, less the idle rate measured for 30 seconds after the last delivery.

| Run | Setup | Deliveries per second | Receiver's answer, p50 | Worker sends in flight, mean | Transactions | Statements | Processors busy: machine / PostgreSQL |
| --- | --- | --- | --- | --- | --- | --- | --- |
| D1 | 1 subscription, stub delay 100 ms | 25.7, 26.1 | 108.7–109.0 ms | 2.48–2.56 of 4 | 9.14–9.22 | 25.6 | 0.99–1.27 / 0.18–0.22 of 4 |
| D2 | 10 subscriptions, stub delay 100 ms | 111.8, 110.8 | 107.1–107.2 ms | 11.09–11.22 of 16 | 7.33–7.42 | 24.9 | 2.76–2.77 / 0.75–0.77 |
| D3 | 1 subscription, no delay | 86.4, 89.3 | 0.0 ms | — | 9.21–9.23 | 25.5 | 2.53–2.56 / 0.67–0.77 |
| D3 | 10 subscriptions, no delay | 224.0, 220.1 | 0.0 ms | — | 6.32–6.43 | 21.4 | 3.62–3.66 / 1.50–1.51 |
| D4 | 1 subscription, stub delay 91 ms | 27.0, 27.9 | 99.5–99.7 ms | 2.41–2.45 of 4 | 9.11–9.21 | 25.4–25.6 | 1.03–1.04 / 0.21–0.27 |
| D4 | 10 subscriptions, stub delay 91 ms | 116.1, 113.9 | 97.8–97.9 ms | 10.47–10.70 of 16 | 7.35–7.36 | 24.5–24.6 | 2.83–2.84 / 0.81–0.85 |
| D5 | 8 subscriptions with concurrency 2; 16 sends | 103.4, 103.7 | 107.0–107.1 ms | 10.38–10.54 of 16 | 7.19–7.21 | 25.6 | 2.63–2.64 / 0.74–0.75 |
| D5 | The same; 32 sends and a pool of 36 | 98.5, 98.5 | 107.2–107.3 ms | 9.74–9.78 of 32 | 7.16–7.18 | 26.6 | 2.58–2.60 / 0.72 |

- **Correctness.** No delivery repeated or failed, every signature verified, and every queue drained as its window ended. The Worker's mean send time from `--worker-metrics` matched the stub's answer time in every run. In D3 the sends were too short for the once-a-second sample of sends in flight.
- **The phase report** (`sql/webhook-delivery-phases.sql`), per delivery:
  - From lease to send intent: 10–14 ms, and 17–22 ms in D3 with ten subscriptions and in D5.
  - The HTTP time: the receiver's answer time.
  - From send intent to finalize, less the HTTP time: 7–9 ms, and 12 ms in D3 with ten subscriptions.
  - How full the send slots were: one subscription used 0.82 of its 4 slots in D1 and D4. Ten used 0.85–0.88 of the Worker's 16 in D2 and D4, and each subscription 0.34–0.35 of its own 4. D5 used 0.86 of 16 and 0.42 of 32.
- **What a delivery's slot time is made of.** In D1 each slot finished one delivery every 154 ms: 11 ms to send intent, 109 ms of HTTP, and 8 ms to finalize; the remaining 26 ms is finalize's own time and the wait for the next acquisition. In D4 the cycle was 145 ms with 100 ms of HTTP. Without a receiver (D3), one subscription's 4 slots finished one delivery every 45 ms each.
- **Where the database time goes.** `sql/top-statements.sql` over the delivery windows of D4 and D5, whose counters were reset when the backlog was ready:
  - Finalize's `SELECT … FROM webhook_subscription_dispatch_state … FOR UPDATE` was 71–85% of the database time. Its mean was 9.3–10.0 ms with one subscription and 6.1–8.3 ms with eight or ten, most of it waiting for the row. That row is also locked by the acquisition and by the subscription's other finalizes.
  - In D4 with one subscription, 5,100 deliveries took 4,936–5,107 acquisition queries, and 3,048–3,522 of them found nothing.
  - There were about 3.1 `BEGIN`/`COMMIT` pairs per delivery: the acquisition's share, prepare-send, and finalize. There was one signing-key query per delivery.
  - There were 4.8 `DISCARD ALL` per delivery: Npgsql resets each pooled connection it reuses, and `pg_stat_database` counts every reset as a transaction. They are half of the 9.1–9.2 transactions per delivery.

The hypotheses of [section 3](#hypotheses), each with its result:

| | Result |
| --- | --- |
| H1 | Confirmed. The stub's `Task.Delay(100)` answered in 107–109 ms at p50 and 114–120 ms at p95. With a delay of 91 ms the answer took 97.8–99.7 ms, and D4 delivered 27.0–27.9 per second for one subscription and 113.9–116.1 across ten. |
| H2 | Confirmed. With no other load, D1 and D2 met both targets even with the slower receiver: 25.7–26.1 and 110.8–111.8 per second. The rates of 2026-11-25, 22.6 and 94.7, were measured while purchase requests still ran. |
| H3 | Partly. Slots stay empty between sends: a subscription used 0.82 of its slots, and about two of every three acquisitions with one subscription found nothing. It costs about 18% of a slot's time, which does not miss a target on a quiet machine. |
| H4 | Confirmed as the size of a delivery's own work: 17–22 ms of database work around each send, about 25 statements, and finalize's wait for its lock. It limits one subscription to 86–89 deliveries per second with no receiver time. |
| H5 | Not separately shown. Sessions waiting on a lock averaged 1.0–1.2 with ten subscriptions, and up to 15, but the samples do not tell an acquisition's lock from a finalize's. |
| H6 | Confirmed as the largest database cost: finalize's lock on the dispatch-state row, 6–10 ms at the mean. With 4 slots per subscription it still allows the targets. |
| H7 | Rejected. D5 with 32 sends delivered 98.5 per second, less than the 103.4–103.7 with 16. |

**Decision gate.** Both missed targets take outcome 1, [the measurement](#decision-gate). H2 explains the misses of 2026-11-25, and H1 adds 7–9 ms to every delivery. On a quiet machine D1 and D2 meet the targets at the nominal 100 ms. D4 meets them with a measured answer of 99.5–99.7 ms for one subscription, at 27.0–27.9 per second, and of 97.8–97.9 ms across ten, at 113.9–116.1. The second answer is 2 ms short of 100; D2, at 107 ms, brackets it and also meets the target. No dispatcher change is needed for the targets. Two observations are left for the user to place, for example in [PERF-01](perf-01-throughput-and-worker-capacity.md), and neither is proposed as a change here:

- finalize's lock on the dispatch-state row is most of a delivery's database time;
- two thirds of the acquisitions with one subscription find nothing.

With delivery beside a purchase-request load, the guide's measurement of 2026-11-25 stands: one subscription fell behind 42 events per second.

The tables of [section 3](#3-performance), case by case:

| Case | Done |
| --- | --- |
| The stub reports its answer time | Done: every webhook run prints it at p50 and p95. |
| `--stub-secret` | Done; the [rehearsals](#recovery-rehearsals-package-e-2026-11-27) used it. |
| `--webhook-backlog` | Done; D1 to D5. |
| Transactions and statements of one delivery | Done, each also without the idle rate. |
| `--webhook-concurrency` | Done; D5. |
| `--mi-commit` | Changed. It also analyzes the subscription tables after each change of the active subscriptions, because of the finding above, and its cleanup was fixed. |
| `sql/webhook-delivery-phases.sql` | Done. |
| `--worker-metrics` | Done. |
| Processor use for webhook runs | Done. The runs without webhooks print none. |
| C1 | Done, two runs of each setting. |
| C2 | Done, with a third run of each setting at 16 users. |
| The 1,000-child commit | Done for 100 and 1,000 children, two runs each. Changed: the figures are those with analyzed statistics, and the earlier state is recorded as a finding. |
| Fanout, once | Done twice. |
| D1 to D4 | Done, two runs each. |
| D5 | Done; it rejects H7. |
| Hypotheses | Done; the table above. |
| Decision gate | Done: outcome 1 for both targets. |
| Disposable databases | Done: the runs' databases and their container were removed afterwards. |

The tool's Bash commands in its README were not run; only PowerShell was exercised.

### Producer assertions (package D), 2026-11-27

Carried out at commit `e1ffd38` with the new tests in the working tree. No product code changed, and every case matched the [INT-01 catalog](int-01-outbound-lifecycle-webhooks.md#2-event-catalog-and-producer-coverage), so there is no finding to decide.

- **The new tests.** `LifecycleEventCaptureTests` became a partial class with `LifecycleEventCaptureTests.MessageStart.cs` (P1 to P9) and `LifecycleEventCaptureTests.AdministrativeActions.cs` (P10 to P18), and `SignalBroadcastLifecycleEventTests` gained `SignalBroadcastLifecycleEventTests.InstanceEvents.cs` (P19 and P20). The identity check of every case, `LifecycleEventIdentities.AssertAsync` in `WebhookTestSupport.cs`, matches each body to the catalog, compares the instance, family, definition, and version with the instance row and, for a task event, the task, token, node, node execution, multi-instance execution, and item index with the work item, and checks that no body holds the case's payload values, credentials, keys, actors, or reasons. Both classes pass, 74 of 74 cases, 22 of them new.
- **The producer sweep.** The whole `Flowbit.Tests` project ran with `FLOWBIT_TEST_LIFECYCLE_CAPTURE=all`: 6,643 of 6,643 passed in 22 minutes 17 seconds, so no comparison run without capture was needed. The main fixture recorded `instance.started` 3,614, `instance.completed` 697, `instance.faulted` 49, `instance.cancelled` 148, `instance.reactivated` 23, `task.created` 4,335, `task.assigned` 123, `task.completed` 585, `task.cancelled` 1,245, `delegation.granted` 16, `incident.opened` 173, `signalBroadcast.completed` 277, `signalBroadcast.completedWithIssues` 44, `signalBroadcast.cancelled` 23, `signalBroadcast.expired` 26, and `webhook.test` 13. The diagram-history benchmark, which has a fixture of its own, recorded `instance.started` 2, `task.created` 100,002, and `task.completed` 100,000. Tests that delete events make these lower bounds.

The table of [section 7](#7-producer-assertions), case by case:

| | Test | Done |
| --- | --- | --- |
| P1 | `MessageStartToAUserTask_RecordsStartedThenCreatedForTheAcknowledgedInstance` | Done. |
| P2 | `MessageStartWhoseMappedValueAssignsTheTask_RecordsCreatedThenAssignedWithAnInternalRecipient` | Done: both events name the assignee as their only recipient, and neither body holds it. |
| P3, P4 | `MessageStartStraightToAnEnd_RecordsStartedThenItsTerminalEvent`, one case for each end | Done. |
| P5 | `MessageStartBesideANewerPublishedVersion_NamesTheDefaultDefinitionAndVersion` | Done: both events name version 1, and the task event the default's node external id. |
| P6 | `RepeatedIdempotencyAndBusinessKeys_AreRefusedEachTimeAndRecordNothing` | Done: two repeats of each, every one `409` with its code, the owner, and `Location`. |
| P7 | `RefusedMessageStarts_RecordNothing` | Done, with a mapping of the wrong type beside the missing one. |
| P8 | `MessageStartRolledBackByAFailingScript_RecordsNothing` | Done: a JavaScript script task throws; no instance and no event remain. |
| P9 | `MessageDeliveryToACatch_RecordsTheNextTaskOnce_AndARepeatOrARefusedCallerNothing` | Changed. A wrong secret is refused with `401` while the instance waits, and with the used key after the delivery. A wrong secret with a new key after the catch has passed is answered `400`: no catch waits whose credentials could be checked, and the engine refuses an instance that is not waiting before it compares credentials. None of them records anything. |
| P10 | `ImmediateAdministrativeAction_RecordsTheSourceTaskCompletedThenTheContinuation` | Done. |
| P11 | `RefusedImmediateAdministrativeActions_RecordNothing` | Done. |
| P12 | `ForceParentOnAParallelVote_CancelsEachUnfinishedChildOnceAndContinuesOnce` | Done. |
| P13 | `CompleteAllChildrenOnASequentialVote_AnnouncesEachPendingChildBeforeItsCompletion` | Done. |
| P14 | `ForceParentOnASequentialVote_CancelsOnlyTheChildrenThatWereAnnounced`, one case for each source | Done. |
| P15 | `TimerBoundaryBatchOnANonInterruptingBoundary_CancelsTheHostThenCreatesTheContinuation` | Done. |
| P16 | `BatchOfThree_RecordsEventsForTheEligibleItemOnly_AndARepeatedExecutionJobNothing` | Done. The position moved through a person's action after confirmation, and the failing continuation is a JavaScript script that throws for its instance. |
| P17 | The repeated execution job in the P16 test; `BatchPreparationConfirmationCancellationAndItsExecutionJob_RecordNothing` | Done. The repeat returns the finished job to the queue, as a lost acknowledgement would. |
| P18 | `AdministrativeActionOnAnAsyncAfterTask_RecordsTheCompletionAtOnceAndTheContinuationWhenItsJobRuns` | Done. |
| P19 | `SignalStarts_RecordTheStartedInstanceAndItsTask_AndASkippedOrFailedStartNothing` | Done. |
| P20 | `SignalDeliveries_RecordTheCatchesNextTask_AndAnInterruptedHostThenItsContinuation` | Done: one throw to all workflows reaches both. |

### Browser lifecycle and several Workers (packages B and C), 2026-11-27

Carried out at commit `e1ffd38` with the new test infrastructure in the working tree, against API, UI, and Worker hosts published from it in Release, in Chromium 151, on the reference machine. No product code changed, and no scenario found a product defect. Every failure on the way was in the new test code: an ambiguous locator, a page read before a refresh, a Worker counter read before its last finalize committed, and an expected retry generation of 1 where the first generation is 1 and a manual retry starts generation 2.

- **The stack.** `HostedProcess.KillAsync`, `BrowserStackFixture.StartAdditionalWorkerAsync` with its `OwnedWorker` handle, `WebhookAcceptanceFixture` with the collection `webhook-worker-stack`, and `WebhookReceiverService`, as [section 4](#4-the-webhook-acceptance-stack) describes. The fixture HTTP client gained the webhook routes the scenarios read, and the hosted processes now also lose inherited `WEBHOOKS__` settings. The manifest redacts host settings whose names hold `Password` or `Secret`, because the webhook stack's certificate password would otherwise reach the artifacts. The harness passes 7 of 7: the three new cases, and the smoke-stack case, which now also refuses an additional Worker.
- **The scenarios.** `WebhookAcceptanceTests` and its `Workers` file: W1 at three viewports, W2 to W10 at 1440×900. All twelve cases pass alone. W8 to W10 then passed three times in a row, in 3 minutes 47, 3 minutes 39, and 3 minutes 36 seconds. Over its five runs W9 recorded two receipts and one side effect each time; W10 recorded 0, 9, 3, 6, and 3 repeated receipts of 300 or more, never above the bound of 12.
- **The full runs.** The whole acceptance suite ran once with the new collection: 192 of 193 passed in 57 minutes 52 seconds. The one failure, `AutomaticMultiInstanceAcceptanceTests.AnOversizedAnswerFailsOnlyItsItemAndIsNeverTruncated`, found the boundary's error variable empty; it passed alone in 14 seconds, and its path shares nothing with INT-02's changes, so it is recorded here as seen once and not investigated. The smoke suite passed 157 of 157 in 15 minutes 13 seconds, and the full solution 6,643 of 6,643 in 21 minutes 8 seconds.
- **The screenshots.** Each scenario keeps its screenshots under `artifacts/acceptance/runs/`. They were reviewed by eye at 1440×900 and 390×844: no page overflows, the one-time secret is masked in every capture, and the archived subscription and the permission message show as the scenarios assert. At 390×844 the subscription and delivery tables scroll inside their own frames, as they did before.
- **Retained evidence, corrected.** A verification pass the same day found that W8 kept only a summary of its metrics and receipts, and that W9 and W10 did not keep the metrics they read. Section 6 asks each to keep the receiver's record, every Worker's log, and the metrics. All three now write `<scenario>-receiver.tsv`, each Worker's log, and `<scenario>-metrics.txt`. They passed again with that change, 3 of 3 in 4 minutes 6 seconds, and W10 recorded 4 repeated receipts.

The tables of [section 5](#5-browser-lifecycle-scenarios) and [section 6](#6-scenarios-with-several-workers), case by case:

| | Done |
| --- | --- |
| W1 | Done at the three viewports. The subscription names the scenario's family, so other scenarios' events never reach its receiver. |
| W2 | Done. The backoff subscription has concurrency 1, so the five `503`s come in a row; the page shows **Retry scheduled** after a **Refresh** inside the retry's 10-second window. **Discard** on a row is confirmed in the browser's dialog. |
| W3 | Done, with the 390×844 capture. |
| W4 | Done. |
| W5 | Done. Seven deliveries in all: six from the instances before and after the edit, and the test event while paused. |
| W6 | Done, with the 390×844 capture. The events captured while the Worker was stopped had no delivery yet: fanout created theirs as **Discarded**, and the archive also discarded the earlier `410` failure. |
| W7 | Done. The identity change happens while a rotated secret is on screen; the permission message is checked at the three viewports, on **Webhooks** and at a delivery's address. |
| W8 | Done. The default Worker is stopped and two additional Workers share the queue. |
| W9 | Done. The repeated request is marked as a repeat by the receiver, and the surviving Worker's `flowbit_webhooks_leases_recovered_total` rises. |
| W10 | Done, three times in a row. Each repeat's delivery has an unknown outcome as its first attempt. |

The three behaviors a bounded run cannot reach stay with `WebhookDispatchTests`, as section 5 says; this item does not claim them for the browser.

### Recovery rehearsals (package E), 2026-11-27

Carried out at commit `e1ffd38` on the reference machine. No second machine was used: a second stack on the same machine and a Compose project's Linux containers stood in for another host. No product code changed. The rehearsals confirmed the [possible gap](#facts-the-plan-rests-on) in the certificate-loss steps and found two more differences from the guide, all corrected there in this change.

**Prerequisites, for all three.**

- **Stacks.** Release builds of the API and the Worker, from the folders the performance runs used, were copied to one folder for the source and one for the restored stack. Each stack had its own PostgreSQL 17 container: `int02-rh-src` on port 55460 and `int02-rh-dst` on 55461.
- **Certificates.** Every certificate was made with the guide's PowerShell commands, with a subject and password of its own; none was the developer's own.
- **Receiver.** The load test's stub ran alone with `--stub-only --stub 5199 --stub-secret …` as the verifying receiver.
- **Data.** Capture was turned on with `flowbit.set_lifecycle_event_capture`, and a workflow of a start, one user task, and an end raised two events for each instance.

The source stack held what [section 8](#8-recovery-rehearsals) asks for:

- **Subscription A** with one key, at `/hooks/0`.
- **Subscription B**, rotated with `overlapSeconds` 86,400, at `/hooks/1`. It had a current and a previous key.
- **Subscription C**, whose URL had no route on the stub, so every delivery was refused with `404` and failed with `receiver_rejected`.
- **Deliveries.** Five instances were delivered with delivery on: 10 to A and 10 to B succeeded, and 10 to C failed. The stub verified every one, and B's with both of its secrets. Five more instances with delivery off left 10 deliveries pending for each subscription.

#### Rehearsal 1: restore on a separate stack

Steps as performed:

1. Stopped the source's API and Worker. Took `pg_dump -Fc` of the database (528 KB), and copied the certificate file and a note of its password beside it.
2. Restored the dump with `pg_restore --no-owner` into the second container. Started an API and a Worker from the other folder, with the certificate under another name in another folder, and with delivery off.
3. With delivery off, recorded the restored state:
   - readiness was `Healthy`;
   - the subscriptions showed A `current`, B `current` and `previous`, and C `current`;
   - the queues held 10 pending deliveries each, and C's 10 failures;
   - for 30 seconds no attempt was added, and the stub received nothing.
4. Restarted the Worker with delivery on:
   - **Readiness and tests.** Readiness was `Healthy`. A test event to A and one to B were accepted with `202`. The stub verified A's with the secret the source had issued, and B's with both of B's secrets.
   - **The backup's pending deliveries.** All 10 for A and 10 for B arrived at the receivers the backup names, with their original event ids, and none was repeated. C's 10 were refused with `404` as on the source. The key ring kept its one row.
   - **A rotation of A.** It worked with the default overlap. The next requests carried both the new and the source signatures, and the stub verified both.
5. Ran the negative control: the API and the Worker were started with a certificate that had not wrapped the ring.
   - **Readiness.** The Worker reported `Degraded`, as HTTP 200 with the body `Degraded`. The cause appears only in its log, as the health check's warning: "The webhook key-protection certificates cannot unwrap 1 of the key ring's keys. Add the certificate that wrapped them to …PreviousCertificates…".
   - **Refusals.** Create and test returned `503` with the same text.
   - **Nothing changed.** An instance's 6 deliveries waited with no attempt, and the key ring gained no row.
   - **Recovery.** The right certificate file was then copied to the configured path. Within 15 seconds, without a restart, both hosts were `Healthy`, the 6 deliveries were sent, and a test returned `202`.
6. Restored the same dump into a Compose project of its own, `int02rh`. It had its own ports, its own volume, images built from the working tree, and the certificate in the folder Compose mounts.
   - **The hosts.** The Worker ran on Linux as user `app` and logged "Webhook key protection is ready with certificate 1A27…", the source certificate's thumbprint. With delivery on its readiness was `Healthy`.
   - **The test event.** A test event to A was accepted with `202`. Its one attempt ended `destination_denied` before any request, because the Compose hosts do not allow loopback receivers. The dispatcher unprotects a delivery's keys before it checks the destination, so the secret was readable.
   - **The backup's pending deliveries.** The Compose Worker took all 30 at once. They failed with `destination_denied` only because the containers cannot reach the host's loopback address.

Outcome: the restore works as the guide says. A restored copy keeps the subscriptions, their keys, and their pending work, and signs with the source's secrets on another stack and on Linux.

Differences from the guide:

- **A restored copy sends the backup's pending deliveries.** It sends them to the backup's receivers, signed with the production secrets, as soon as a Worker with delivery on starts. The guide did not say so; it now warns before a restore into a test or staging copy.
- **The reason for `Degraded`.** The guide said the Worker reports `Degraded` readiness with the reason, but the reason is only in the log. The guide now says so.
- **Recovery needs no restart.** Restoring the right certificate file at the configured path is enough. The runbook now says so.

#### Rehearsal 2: a planned certificate change

Steps as performed, on the restored host stack:

1. Made a second certificate. Configured it as `CertificatePath` and the first under `PreviousCertificates` on the API and the Worker, and restarted them. Readiness was `Healthy`.
2. Two instances were delivered to A and B, and the stub verified them with the existing secrets. A new subscription D was created with `201`, and its test event verified with its new secret.
3. Read the key ring. It still had its one row, and no row was added by the change, so D's secret is protected by the key the first certificate wrapped.
   - **What a row shows.** Each row's XML embeds the public certificate that wrapped it, in `<X509Certificate>`. The SHA-256 of that certificate matched the first certificate's (`551e8c9a…`), computed both in PowerShell and with OpenSSL 1.1.1.
   - **The ring key's lifetime.** The row's `expirationDate` is 90 days after its creation: 2027-02-25.
4. Removed the first certificate from `PreviousCertificates` and restarted. The Worker reported `Degraded`, a test returned `503` with the message of rehearsal 1, and an instance's deliveries waited with no attempt. With the first certificate put back, both hosts were `Healthy` and sent the waiting deliveries.

Outcome and answers:

- **When may the earlier certificate be retired?** Not while any ring row it wrapped remains, and a certificate change does not re-wrap a row. Data Protection adds a ring key only as the current one nears its expiry, so a change leaves every existing row on the earlier certificate. That point comes from the library's design, not from this rehearsal. Even after a newer key exists, the rows of the earlier certificate stay in the ring. Deleting them makes every secret those keys protect unreadable, which is the certificate-loss procedure. So the earlier certificate stays under `PreviousCertificates` for as long as its rows exist.
- **How to tell which rows a certificate wrapped.** Compare the SHA-256 of the certificate embedded in each row with the certificate's own. The guide now gives the SQL, PowerShell, and Bash commands.
- **Not rehearsed.** A ring with keys wrapped by two certificates cannot be made in a bounded run, so the loss of one of two such certificates stays unrehearsed.

#### Rehearsal 3: the certificate is lost

Steps as performed, on the same stack:

1. **The backlog.** Paused D, and started 550 instances with delivery off. That left 1,100 pending deliveries each for A, B, and C. A still had a previous key, in the one-hour overlap of its rotation in rehearsal 1, and B its 24-hour one.
2. **The loss.** Stopped the API and the Worker, made a new certificate, configured only that one, and started them with delivery on. The unavailable state:
   - readiness was `Degraded`;
   - create, rotate, test, resume, a single retry, and a bulk retry all returned `503` with the message above;
   - no attempt was added, and the 3,300 deliveries stayed pending.
3. **Pausing B.** B was paused, which works while key protection is unavailable, to see whether pausing holds a subscription's deliveries.
4. **The guide's step 1** was step 2 above.
5. **The guide's step 2.** Took `pg_dump` and ran `DELETE FROM flowbit.webhook_data_protection_keys;`.
   - **No restart needed.** Within 10 seconds, without a restart, the hosts created a new ring key, wrapped by the new certificate.
   - **The backlog failed.** Within about 20 seconds the Worker failed all 1,100 pending deliveries of A and all 1,100 of C with `signing_unavailable`, before any request. B's 1,100 stayed pending.
   - **Readiness.** It stayed `Degraded`, now because "a webhook fanout or delivery loop failed recently".
6. **The guide's step 3.** Restarted the API and the Worker, and readiness was `Healthy`. Then rotated each subscription:
   - **A.** Rotating with the default overlap returned `409`: "The previous signing key is still in its overlap window. Revoke it before rotating again." After revoking the previous key, the rotation with the default overlap succeeded. It left the unreadable key as `previous`, and A's test event and the next instance's two deliveries then failed with `signing_unavailable`. After that previous key was revoked too, the next deliveries succeeded.
   - **B.** Rotating with `overlapSeconds: 0` also returned `409`. After revoking the previous key, it succeeded with only a current key.
   - **C and D.** Rotated with `overlapSeconds: 0`, each with only a current key.
   - **The receivers.** The stub was restarted with only the new secrets.
   - **Resuming B.** Its 1,100 held deliveries were delivered and verified with B's new secret.
7. **The guide's step 4.** Retried `signing_unavailable` in bulk. It took two requests for A, of 1,000 and 103, with `hasMore` true and then false, and two for C, of 1,000 and 100.
8. **The finish.** All 1,103 of A's retried deliveries succeeded in a second retry generation with their original event ids. The stub verified A's 1,105 requests and B's 1,100 with the new secrets, with no repeats. C's were signed and refused by its `404`, as designed. The new ring row's certificate fingerprint matched the new certificate's.

Answers:

- **With delivery on, do the pending deliveries fail before any secret is rotated?** Yes, all of them, as soon as the ring rows are deleted and well before the restart of step 3.
- **Does turning delivery off, or pausing, avoid it?** Pausing a subscription held all of its deliveries. A Worker with delivery off sends nothing, as step 3 of rehearsal 1 showed. Pausing has a cost: a paused subscription captures nothing new, so delivery off is the better hold.
- **After a rotation with the default overlap, do deliveries still fail?** Yes. They fail until the old key is revoked or its overlap ends; the rehearsal did not wait for the end.
- **Is B's rotation refused until its previous key is revoked?** Yes, and so is A's, whose previous key came from a rotation 16 minutes earlier with the default one-hour overlap. Any subscription rotated within its overlap needs the revocation first.
- **How many bulk retry requests does the backlog need?** One for every 1,000 failed deliveries of each subscription, here two for each.

Differences from the guide:

- **Turn delivery off first.** The loss steps now start by turning delivery off on every Worker, before the ring rows are deleted.
- **Revoke, then rotate without an overlap.** The steps now revoke each previous key and then rotate with no overlap.
- **Retry once delivery is back.** The steps now turn delivery back on and then retry in bulk, repeating while `hasMore` is true.
- **A product proposal, not made here.** Signing with the current key when a previous key cannot be unprotected would remove the overlap trap. It was a separate decision for the user, as [section 8](#8-recovery-rehearsals) says, and is now [INT-03](int-03-signing-with-an-unreadable-previous-key.md).

#### The corrected loss steps, run as written

Added the same day by a verification pass. Rehearsal 3 followed the guide's old steps, so the corrected steps had not been run in their own order. The rehearsals also ran without a UI, although the plan asked what the pages show. This run did both on a new stack: a PostgreSQL container, the API, the Worker, and Flowbit.Ui from the hosts published for the acceptance suite, with the stub as the receiver.

Before the loss, subscription A had one key, and B a current key and a previous key in a 24-hour overlap. Three instances' 12 deliveries had succeeded. The first certificate's file was then deleted. The guide's steps, as performed:

1. **Delivery off, and 2. the new certificate.** The API and the Worker were started with only a new certificate, the Worker with delivery off.
   - **Readiness.** The Worker reported `Healthy`. Readiness reports a key-protection problem only while delivery is on.
   - **The API.** A test event returned `503` with the key-protection message.
   - **Capture.** Four instances started meanwhile, and their 16 deliveries waited as pending.
   - **The page.** **Webhooks** listed both subscriptions as **Active** and **Healthy**, with **8 pending** each, and showed no sign of the problem. **Send test event** showed the key-protection message in an error alert.
3. **Back up, then delete the ring rows.** For 30 seconds afterwards nothing changed: no attempt was added, the 16 deliveries stayed pending, and the ring stayed empty.
4. **Rotate with no overlap.** No host was restarted after the delete.
   - **B.** A rotation with `overlapSeconds: 0`, 45 seconds after the delete, returned `409` because of B's previous key. After the revocation it returned `200`, with only a current key, and the ring had one new row.
   - **A, through the page.** **Rotate secret** opened with the overlap field focused at 3600. With 0 entered, **Rotate and reveal secret** showed the new secret once, with the note that requests are already signed with this key alone.
   - **The receiver.** The stub was restarted with only the two new secrets.
5. **Delivery on.** The Worker was restarted with delivery on, and its readiness was `Healthy`.
   - **The held deliveries.** All 16 had been sent 12 seconds after the Worker answered. The stub verified 8 for each subscription with the new secrets, with no repeat.
   - **Nothing to retry.** No delivery had failed with `signing_unavailable`, and the bulk retry for that code matched 0 for both subscriptions.
   - **The page.** After a reload, **Webhooks** showed **0 pending** for both and 28 deliveries, and no secret anywhere. The browser console had no error.

Outcome: the corrected steps work in their order, and with delivery off no delivery is lost or failed. The run changed three details of the guide:

- **Readiness.** The loss steps now say that a Worker whose delivery is off reports `Healthy` while key protection is unavailable.
- **No restart.** They say that the rotations need no restart after the rows are deleted.
- **What step 5 does.** They say that the held deliveries are sent once delivery is back, and that the bulk retry is only for deliveries that failed because delivery was on.

The run used the built-in browser of the desktop app at 1024×768, against `http://127.0.0.1:27152`, with real clicks and typing.

The steps of [section 8](#8-recovery-rehearsals), case by case:

| Case | Done |
| --- | --- |
| The source stack | Done, with subscription C as the source of failed deliveries. |
| Rehearsal 1, steps 1 to 5 | Done. |
| Rehearsal 1, step 6 | Done, with the indirect evidence the plan names: `destination_denied`, not `signing_unavailable`. |
| A restored copy sends the backup's pending deliveries | Confirmed; the guide's warning was added. |
| Rehearsal 2, steps 1 to 5 | Done. The expectation that ring keys keep their certificate comes from the library's design; no new key could be created in a bounded run. |
| Two certificates in one ring | Not done, as the plan says it cannot be. |
| Rehearsal 3, steps 1 to 5 | Done. The possible gap is confirmed, and the guide's steps were changed as the plan describes. Changed: step 3 asked what the pages show after each step, and the rehearsal had no UI. The pages were read only in the run of the corrected steps. |
| The corrected steps | Done once, in their own order, [as written](#the-corrected-loss-steps-run-as-written). |
| Guide corrections | Done in [Signing keys and the key ring](../deployment.md#signing-keys-and-the-key-ring) and the [runbooks](../deployment.md#monitoring-and-runbooks). |
| A product change | Not made; recorded as [INT-03](int-03-signing-with-an-unreadable-previous-key.md). |
| Clean-up | Done: the rehearsal containers, folders, certificates, and secrets were removed afterwards. |

### Evidence before the plan

Recorded on 2026-11-10 following the user-approved deferral: this follow-up has not started. INT-01 has existing PostgreSQL integration tests and recorded manual browser evidence; its [current state](int-01-outbound-lifecycle-webhooks.md#current-state) distinguishes completed checks from the work deferred here.

Browser smoke tests now cover webhook time-zone labels, the capture-setting warning/navigation, and, since [EVENT-04D](event-04d-webhook-events-for-signal-broadcasts.md), the subscription form's signal broadcast types (R17, unsaved). They do not cover the full subscription and delivery lifecycle, which here now includes the `signalBroadcast.*` types as well. EVENT-04D brought the PostgreSQL producer assertions for its own types (`SignalBroadcastLifecycleEventTests`). Dispatch integration tests cover competing acquirers, lease loss, crashes, and stale finalizers, but the process-level multi-Worker acceptance run remains outstanding. Key-protection tests cover shared rings, previous certificates, and unavailable protection; they do not replace the recovery rehearsal.

Part of the first criterion was measured on 2026-11-25 with the [lifecycle load test](../../Flowbit/tools/LifecycleLoadTest/README.md#rest-service-tasks-and-webhooks), its stub as the receiver answering in 100 ms, default settings, and one Worker on a 4-processor development machine; the figures are in [capacity planning](../deployment.md#webhooks). Capture and fanout with delivery off cost 7% of purchase-request throughput with 1 subscription, 10% with 10, and 11% with 100. Delivery reached 22.6 per second for one subscription and 94.7 across ten, with the host 40–66% busy, so both targets were missed narrowly and the cause is not investigated. No delivery repeated or failed and every signature verified. Still open: the 1,000-child multi-instance commit, transactions per delivery, and the investigation of the missed targets.

### Facts the plan rests on

Read from the code and the recorded figures on 2026-11-27 at commit `e1ffd38`. None of these is a new measurement.

- **What the recorded rates mean.** At 22.6 deliveries per second with 4 sends in flight, each send slot finished one delivery every 177 ms. At 94.7 with 16 sends, it was every 169 ms. The targets need 160 ms or less. The receiver's nominal 100 ms is part of that time. The other 69 to 77 ms is not attributed to anything yet, and the targets were missed by 9 to 17 ms for each delivery.
- **The receiver's delay is nominal.** The load tool's [Stub.cs](../../Flowbit/tools/LifecycleLoadTest/Stub.cs) waits with `Task.Delay(100)` and does not report how long its answers took. A Windows timer can fire up to about 15 ms late, so the real answer time of the recorded runs is unknown.
- **A delivery's database work.** [WebhookDispatcher.cs](../../Flowbit/src/Flowbit.Worker/WebhookDispatcher.cs) and [WebhookDispatchRepository.cs](../../Flowbit/src/Flowbit.Infrastructure/Repositories/WebhookDispatchRepository.cs) run one acquisition transaction for each group of leases, then for each delivery one query for the signing keys, one prepare-send transaction, and one finalize transaction. A heartbeat runs only after 15 seconds. That is at least three transactions for a delivery, plus its share of an acquisition.
- **Timings that are already stored.** Each row of `webhook_delivery_attempts` keeps `AcquiredAt`, `SendIntentAt`, `CompletedAt`, and the HTTP time. Each of the three times is the start of its transaction. The time between the steps of a delivery can therefore be read after a run, with no change to the product.
- **How a send slot is refilled.** One loop acquires for the whole Worker, and a finished send wakes it. An acquisition locks the dispatch-state row of every subscription with due work and skips a row that is locked. Finalize locks the same row. An acquisition that finds nothing while work is due waits for the next finished send, or for the 5-second poll.
- **The recorded rate includes the load.** The load test's recipe creates the events while delivery runs, so the delivery window begins while the purchase requests still use the processors.
- **The browser stacks.** The smoke stack has no key ring and no Worker. The acceptance stack in [BrowserStackFixture.cs](../../Flowbit/tests/Flowbit.BrowserTests/Infrastructure/BrowserStackFixture.cs) owns one Worker at a time and gives its extra host settings to the API and the Worker alike. Hosts run in Development, so a loopback HTTP receiver is allowed. Stopping a host in [HostedProcess.cs](../../Flowbit/tests/Flowbit.BrowserTests/Infrastructure/HostedProcess.cs) kills it on Windows and sends `SIGTERM` elsewhere, which lets a Worker drain. `Webhooks:DeliveryEnabled` is read only by the Worker.
- **Producer tests.** No test in [LifecycleEventCaptureTests.cs](../../Flowbit/tests/Flowbit.Tests/LifecycleEventCaptureTests.cs) starts an instance by message or takes an administrative action.
- **Key recovery.** [WebhookKeyProtectionTests.cs](../../Flowbit/tests/Flowbit.Tests/WebhookKeyProtectionTests.cs) has four tests: no certificate, a certificate that cannot unwrap the ring, a previous certificate, and two hosts sharing the ring. None restores a database or follows the certificate-loss steps.
- **A possible gap in the certificate-loss steps.** A rotation keeps the old key as `previous` for its overlap, one hour by default. Before a send, the Worker unprotects every key it loads, and a key it cannot unprotect fails the delivery with `signing_unavailable`. After the key ring is deleted, the old key of a rotated subscription cannot be unprotected. A rotation with an overlap may therefore leave deliveries failing until the old key is revoked or its overlap ends, and the guide's steps do not say so. This is read from the code, not observed; the [rehearsal](#8-recovery-rehearsals) confirms or refutes it.

### Plan review of 2026-11-27

The plan was reviewed on the day it was written, against the code, the recorded runs, and INT-01's [test inventory](int-01-outbound-lifecycle-webhooks.md#12-tests-and-verification). The page was changed for every finding. No check of the plan has been run yet.

Corrected:

- **The order of W9.** It held a request, started a second Worker, and then killed the first. The setup log of the acceptance run of 2026-11-26 shows 13 to 16 seconds from stopping one Worker to the next being ready, and a held request times out after 15 seconds, so the first Worker would have recorded a timeout before it was killed. Both Workers now run before the request, and the one that reports the send is killed.
- **Capture cost.** The plan had accepted the figures of 2026-11-25 without a repeat. They are one run each, and two 8-user runs of one setup gave 3.87 and 3.63 requests per second that day. The plan now repeats them (C1).
- **The producer sweep.** The plan had left it out. The whole-suite sweep is from 2026-11-07, only the signal classes were swept since, and no test asserts an instance or task event for a signal start or a signal delivery. The plan now reruns the sweep and adds P19 and P20.

Added:

- **Performance.** Concurrent starts with capture on (C2), which INT-01's inventory lists as notification commit serialization. `--worker-metrics`, and the stated limit of the phase report, which cannot see finalize's own time. Hypothesis H7 with its diagnostic run D5: a finished send wakes the dispatcher at [WebhookDispatcher.cs:291](../../Flowbit/src/Flowbit.Worker/WebhookDispatcher.cs), before its task completes, and the loop removes only completed tasks.
- **Browser.** **Discard** on one row, which the criterion names and no scenario clicked. A rule for the shared capture switch. A statement of what a bounded browser run cannot reach.
- **Several Workers.** W8 runs longer, and W10's limit on repeats is 12, not 16.
- **Producers.** The active child in P14, and where `ProcessBatchJobAsync` comes from.
- **Recovery.** A check that a restored copy sends the backup's pending deliveries, and a rehearsal of a planned certificate change, with the question of when an earlier certificate may be retired.
- **Effort.** M became M–L.

Checked and kept:

- The test route answers `202` after checking only key protection, so the Compose step can expect an attempt.
- An administrative action on an ordinary task goes through the flow code a person's action uses, so `task.completed` is the expected event.
- The subscription list carries the queue counts that `--webhook-backlog` waits on.
- A parked purchase request's only timer is three days long, so it cannot fire inside a delivery window.
- The Webhooks page listens for identity changes, as W7 expects.

## Builds on

- [INT-01](int-01-outbound-lifecycle-webhooks.md), its existing capture, dispatch, signing, and key-protection tests, and its recorded verification.
- The [Chromium smoke suite](../../Flowbit/tests/Flowbit.BrowserTests/README.md) and [Worker-enabled acceptance suite](../../Flowbit/tests/Flowbit.BrowserAcceptanceTests/README.md), with the acceptance suite's fixture-owned Worker, its controlled service in [ExampleAcceptanceFixture.cs](../../Flowbit/tests/Flowbit.BrowserAcceptanceTests/ExampleAcceptanceFixture.cs), and its pattern of one stack for one collection.
- The [lifecycle load test](../../Flowbit/tools/LifecycleLoadTest/README.md): its stub receiver, `--webhooks`, `--database` report, and `sql/top-statements.sql`.
- The capture test helpers in [WebhookTestSupport.cs](../../Flowbit/tests/Flowbit.Tests/WebhookTestSupport.cs): `WithCaptureAsync`, `ReadEventsAsync`, and the catalog check of every body.
- The message-start and administrative-action API tests, which already drive every path the producer assertions need.
- The webhook operations and recovery procedures in the [deployment guide](../deployment.md#lifecycle-webhooks), and the [Compose stack](../deployment.md#local-docker-compose-stack), which mounts a key-ring certificate.

## Open questions

The plan answers each, and the user agreed the answers with the plan on 2026-11-27. The first was open before the plan; the others came up while it was written.

| Question | Decision |
| --- | --- |
| Which deployment resources and workload accompany the performance results? | The machine and workload of every figure in [capacity planning](../deployment.md#capacity-planning): one Windows machine with 4 logical processors and 32 GB, PostgreSQL 17 in Docker Desktop, the API and one Worker as Release builds, default settings, and the purchase-request showcase. No other environment is available, and one machine keeps the new figures comparable with the recorded ones. Each result states its processor use and says that it describes a development machine. |
| Does a cause found in the dispatcher get fixed in this item? | Not by default. The criterion is met when the cause is recorded. A fix is proposed to the user with its risk and expected gain, and is made here, in [PERF-01](perf-01-throughput-and-worker-capacity.md), or not at all, as the user decides ([decision gate](#decision-gate)). |
| Where does the browser lifecycle coverage run? | In the acceptance suite, on a stack of its own. Delivery needs a Worker and a key ring, and the smoke stack has neither. The smoke suite does not change. |
| Do the Worker-stop scenarios shorten the lease? | No. They keep the default 60-second lease and wait for observed states, as the existing acceptance scenarios do. A scenario that stops a Worker takes about a minute and a half. |
| What stands in for another host in the recovery rehearsal? | A second stack on the same machine with its own PostgreSQL server, binaries, and certificate path, which delivers to a verifying receiver; and the Compose stack's Linux containers, which show another operating system, machine name, and user. The record says that no second machine was used. |
| Does a 1,000-child commit have a limit to meet? | No. The criterion asks for a record. The plan names two levels at which the result is raised with the user ([the 1,000-child commit](#the-1000-child-commit)). |
| Do producer paths added after INT-01 get event assertions? | The whole-suite producer sweep covers all of them. Two cases cover signal starts and signal deliveries, because a signal start is a new way to create an instance ([section 7](#7-producer-assertions)). Other new paths get a case only if the sweep shows a problem. |
| Are the reworded criteria accepted? | Yes, with the plan on 2026-11-27. The first asks for the cause of an unmet target, not for the target to be met, as "investigate" already meant. The fifth accepts a separate stack in place of another host. The first and fourth also gained checks in the [plan review](#plan-review-of-2026-11-27). |

## Plan

Written and reviewed on 2026-11-27, and agreed by the user the same day. It follows [Writing a plan](README.md#writing-a-plan). The parts on workflow JSON, engine and migration changes, API contracts, and editor or Flowbit.Ui changes do not apply, because this item verifies what INT-01 shipped. All data is synthetic and local, and every receiver belongs to a fixture or to the load tool. No production endpoint or credential is used.

### 1. Scope, decisions, and non-goals

The work has five packages, one for each criterion:

| Package | Criterion | Produces |
| --- | --- | --- |
| A. Performance | Performance | Load-tool changes, recorded runs, and the cause of each unmet target ([section 3](#3-performance)). |
| B. Browser lifecycle | Browser lifecycle | Acceptance scenarios W1 to W7 ([sections 4](#4-the-webhook-acceptance-stack) and [5](#5-browser-lifecycle-scenarios)). |
| C. Several Workers | Several Workers | Acceptance scenarios W8 to W10 ([sections 4](#4-the-webhook-acceptance-stack) and [6](#6-scenarios-with-several-workers)). |
| D. Producers | Producers | PostgreSQL capture tests P1 to P20 and a whole-suite producer sweep ([section 7](#7-producer-assertions)). |
| E. Recovery | Recovery | Three recorded rehearsals and corrections to the guide ([section 8](#8-recovery-rehearsals)). |

The decisions are in [Open questions](#open-questions). The non-goals:

- No new webhook capability, event type, or setting.
- No change to the dispatcher, the capture triggers, an API route, or a page, unless a check finds a defect. A defect stops its package: record the finding and ask the user before changing product code.
- No change to the INT-01 targets or to a default without the user's decision.
- The browser smoke suite stays without a Worker and without a key ring. Both browser suites stay outside the solution files and CI.
- The performance figures describe one development machine. They are evidence for planning, not a guarantee.

### 2. What changes

| Area | Change |
| --- | --- |
| Product code under `Flowbit/src` | None planned. |
| Database | No migration. |
| Workflow JSON, API contracts, Flowbit.Ui, editor | None. |
| Load tool | New options, report lines, and one SQL script ([section 3](#3-performance)). |
| Browser test infrastructure | Several Workers, a hard stop, a webhook receiver, and a webhook collection ([section 4](#4-the-webhook-acceptance-stack)). |
| Tests | One new acceptance test class, new harness cases, two new files of the capture test class, and one new file of the signal broadcast event tests. |
| Documentation | [Section 9](#9-documentation). |

### 3. Performance

#### What is left

Five things remain:

1. A repeat of the purchase-request capture cost. The figures of 2026-11-25 for 0, 1, 10, and 100 subscriptions are one run each, and two 8-user runs of one setup differed by 6% that day, which is close to the 7% to 11% they report.
2. The capture cost of concurrent starts. PostgreSQL commits notifying transactions one at a time, and every transaction that stores an event notifies. INT-01's test inventory lists this check, and no run records it.
3. The cost of one 1,000-child multi-instance commit with 0, 1, and 100 subscriptions.
4. The database transactions of one delivery.
5. The cause of the two missed delivery targets.

#### Method for every run

- **Machine.** The reference machine named in [Open questions](#open-questions). PostgreSQL starts with `--shm-size=1g` and `pg_stat_statements`. The API and the Worker are Release builds published to one disk, run in Development with DevelopmentToken and warning-level logs, and keep the default webhook settings.
- **A quiet machine.** No test suite, build, or second stack runs beside a measurement. Each result states the host's processor use and the use of PostgreSQL, the Worker, and Docker Desktop's network backend.
- **Repeats.** Every figure comes from at least two runs. When two runs differ by more than 10%, a third is made and all three are recorded.
- **Record.** Each result is recorded with its date, commit, settings, and commands.

#### Load-tool changes

All of these are in `Flowbit/tools/LifecycleLoadTest`. Its [README](../../Flowbit/tools/LifecycleLoadTest/README.md) documents each with PowerShell and Bash commands. The tool keeps its eight catalog examples.

| Change | Purpose |
| --- | --- |
| The stub reports its answer time, from a request's arrival to its response, at p50 and p95. | Shows whether the receiver answered in 100 ms. |
| `--stub-secret <index>=<secret>`, repeatable, for `--stub-only`. | A stub started alone verifies signatures and counts repeats for `/hooks/<index>`. An index can have several secrets, and the report says which of them verified. The [rehearsals](#8-recovery-rehearsals) need it. |
| `--webhook-backlog`. | Builds the backlog before any delivery. The tool runs its cases, waits until fanout has created every delivery, says that the backlog is ready, and waits for the first delivery. The operator runs the cases against a Worker with delivery off, then restarts that Worker with delivery on. The report covers the first to the last delivery only. |
| With `--database`, the webhook report adds the transactions and the statements of one delivery over that window. | Transactions come from `pg_stat_database` and statements from `pg_stat_statements`. Both are also given after subtracting an idle baseline, sampled for 30 seconds after the last delivery, which removes the idle polling of the Worker and the API. |
| `--webhook-concurrency <n>`. | Sets the concurrency of the subscriptions the tool creates; the default stays 4. D5 needs it. |
| `--mi-commit <n>`. | Measures one large multi-instance commit, described below. |
| `sql/webhook-delivery-phases.sql`. | Reads `webhook_delivery_attempts` for a time window. For each subscription and overall it reports the time from lease to send intent, the HTTP time, the time from send intent to finalize less the HTTP time, and how full the send slots were: the leased time of all attempts, divided by the window and by the limit. It only reads. `CompletedAt` is the start of finalize, so the report does not hold finalize's own time and shows the slots emptier than they were. The mean time of the finalize statements comes from `sql/top-statements.sql`. |
| `--worker-metrics <url>`. | Samples the Worker's `/metrics` once a second during the delivery window. It reports the mean and the most of `flowbit_webhooks_sends_in_flight`, and the mean send time from `flowbit_webhooks_send_duration_seconds`. This is the Worker's own count of sends in flight, beside the phase report's estimate. |
| `--pg-container`, `--worker-pid`, and `--other-pid` report for webhook runs too. | Today they report only for `--broadcast`. |

#### Capture cost under load

Both runs use a Worker whose delivery is off and 0, 1, and 100 subscriptions that take every event type. The three settings are taken in turn, and each is run at least twice.

| Run | Setup | Answers |
| --- | --- | --- |
| C1 | 8 purchase-request users for 3 minutes, as on 2026-11-25. | Whether the recorded 7% to 11% holds, and how far two runs of one setting differ. |
| C2 | `--starts-only` for 1 minute, with 16 users as on 2026-11-25 and with 32. | Starts per second and the start request's latency for each setting, and whether the tool's session sample shows commits waiting on a lock. The run of 2026-11-25 gave 42.9 starts per second with 16 users and no subscription. |

#### The 1,000-child commit

- **Definition.** The tool creates and publishes a family of its own, so the measurement depends on no catalog example. It has a start event with a number `count`, a multi-instance user task (parallel, cardinality `count`, no roles) with a completing flow, a flow that stops the round (`cancelRemainingInstances`), and the engine-only default, and end events.
- **Two commits.** The start request commits the fan-out: `instance.started` and `count` `task.created` events. The stop request on the multi-instance execution's flow route commits `count` `task.cancelled` events and `instance.completed`.
- **Runs.** `count` 100 and 1,000, the default of `Workflow.MultiInstance.MaxInstances`, each with 0, 1, and 100 subscriptions that take every event type. No Worker runs, so only the commits are measured. Each setting gets two warm-up and ten measured repetitions, and the settings are taken in turn so that drift spreads over all of them.
- **Report.** For each setting and commit: the median and the longest request time, the events and bytes added to `lifecycle_events`, and the write-ahead log written.
- **Fanout, once.** One more run with 100 subscriptions and a Worker whose delivery is off records how long fanout takes to turn the 2,002 events of one repetition into 200,200 deliveries, and how much they add to the database.
- **Levels to raise.** The result is raised with the user when the fan-out commit with 100 subscriptions takes more than 5 seconds, or more than five times the commit without subscriptions. Either is a finding, not a failure of this item.
- **Cleanup.** The runs use a disposable database, which is dropped afterwards.

#### Delivery rate and transactions

Each run is made twice. Its backlog is built with `--webhook-backlog --park-at manager --no-browse`, with enough cases for at least 5,000 deliveries to each subscription, so that the delivery window lasts minutes.

| Run | Setup | Answers |
| --- | --- | --- |
| D1 | One subscription with concurrency 4; the stub at its nominal 100 ms. | The rate against 25 per second, the transactions and statements of one delivery, and the phase report. |
| D2 | Ten subscriptions; the stub at its nominal 100 ms. | The rate against 100 per second, and the same reports. |
| D3 | D1 and D2 with `--stub-delay-ms 0`. | What a delivery costs without the receiver. |
| D4 | D1 and D2 with the delay set so that the stub's measured median answer is 100 ms. | The rate under the criterion's own condition. |
| D5 | Eight subscriptions with concurrency 2, which allow 16 sends in all: once with the default `Webhooks:MaxConcurrentSends` of 16, once with 32 and a `Webhooks:ConnectionPoolSize` of 36 to match. | Whether a Worker whose slots are all busy refills them late (H7). A diagnostic, not a target run. |

To read a result: deliveries per second, multiplied by the time of one delivery, equals the average number of sends in flight. The phase report and `--worker-metrics` give both sides: what a delivery's time is made of, and how many of the 4 or 16 slots were in use.

#### Hypotheses

Each comes from reading the code, and none is measured. The runs above confirm or reject each one.

| | Hypothesis | Check |
| --- | --- | --- |
| H1 | The receiver answered later than 100 ms. | The stub's answer time, and the Worker's mean send time from `--worker-metrics`. D4 removes it. |
| H2 | The recorded window included the purchase-request load. | D1 and D2 deliver a backlog with no other load. |
| H3 | A slot stays empty between sends. An acquisition that runs while a finalize holds the subscription's dispatch-state row skips that subscription, finds nothing, and waits for the next finished send. | Slot use below the limit in the phase report. The next-due query runs only after an empty acquisition, so its calls for each delivery count these. |
| H4 | The database work of a delivery holds its slot too long: the key query, the prepare-send transaction, and the finalize transaction, each several round trips to PostgreSQL in Docker Desktop. | The phase report, the mean times in `sql/top-statements.sql`, and the time of one `SELECT 1` from the host. |
| H5 | One acquisition at a time serves the whole Worker and locks the dispatch-state rows of every subscription with due work, so finalizes wait for it. This matters with ten subscriptions, where a slot frees about every 10 ms. | Calls and total time of the acquisition statements, and the lock waits the tool samples with `--database`. |
| H6 | The finalizes of one subscription wait for each other on its dispatch-state row. | The same lock waits, and the mean time of the finalize statements. |
| H7 | A finished send wakes the dispatcher from inside its own task, before that task has completed. The loop removes only completed tasks, so it can still count the slot as busy, skip the acquisition, and wait for the next finished send. This can matter only when all 16 slots are in use, as in D2. | D5. Both of its runs allow the same 16 sends, and only the first can find every Worker slot busy, so a higher rate in the second points here. |

#### Decision gate

After the runs, this page records the measured breakdown and one of three outcomes for each missed target:

1. **The measurement.** H1 or H2 explains the miss. The record says whether D4 meets the target.
2. **A contained cause in the dispatcher.** The record describes the smallest change, the gain it should give, and what it could break: the lock order of subscription, dispatch state, signing key, delivery, and attempt; the lease fence; each subscription's concurrency across Workers; and at-least-once delivery. The user decides whether to make it in this item, in [PERF-01](perf-01-throughput-and-worker-capacity.md), or not at all. If it is made here, it is a commit of its own, with a test of the changed behavior, the existing `WebhookDispatchTests`, and D1 and D2 before and after.
3. **A limit of the design on this machine.** The cost is the round trips of one delivery. The measured rates are recorded as the capacity, and the user decides whether INT-01 and the deployment guide restate the targets.

In every outcome the criterion is met when the figures and the cause are recorded.

### 4. The webhook acceptance stack

The browser lifecycle scenarios and the scenarios with several Workers share one new stack in `Flowbit.BrowserAcceptanceTests`.

| Where | Change |
| --- | --- |
| [HostedProcess.cs](../../Flowbit/tests/Flowbit.BrowserTests/Infrastructure/HostedProcess.cs) | `KillAsync` ends the process tree at once on every operating system. `StopAsync` does not change. |
| [BrowserStackFixture.cs](../../Flowbit/tests/Flowbit.BrowserTests/Infrastructure/BrowserStackFixture.cs) | `StartAdditionalWorkerAsync` takes settings for that Worker and returns a handle with its name, its health address, `StopAsync`, and `KillAsync`. The fixture tracks every Worker it started: teardown stops them all, the manifest and the setup log name them, and `StopDatabaseForFailureAsync` refuses while any runs. `StartWorkerAsync` and `StopWorkerAsync` keep their meaning for the other collections. A Worker's settings cannot replace a value the fixture owns, as with `HostSettings`. A smoke stack still refuses every Worker. |
| New `WebhookAcceptanceFixture` and collection `webhook-worker-stack` | A stack of its own, as the automatic multi-instance scenarios have. It makes a self-signed PKCS#12 certificate with a random password in a temporary folder and deletes the folder when it is disposed. Its host settings are the certificate path and password, `Webhooks__Network__AllowLoopbackHttp`, and `Webhooks__DeliveryEnabled`. |
| New `WebhookReceiverService` | The receiver, described below. |
| `AcceptanceHarnessTests` | New cases: a smoke stack refuses an additional Worker; `KillAsync` leaves no child process; the receiver ignores ambient Kestrel settings and listens only on loopback; cleanup releases its gates. |

The receiver:

- It listens on an ephemeral loopback port, with one address for each named endpoint: `/hooks/{name}`.
- For every request it keeps the arrival time, `webhook-id`, `webhook-timestamp`, the signature header, the raw body and its SHA-256, and which registered secrets verify the signature.
- It does what the [developer guide](../developer-guide.md#verify-a-request) tells a receiver to do: verify the raw bytes, refuse a timestamp more than five minutes off, check that the body's `eventId` equals `webhook-id`, and deduplicate by `webhook-id` before its side effect. The side effect is a counter for each endpoint.
- A test can script an endpoint: a status for each call in turn, a `Retry-After` value, a delay, or a gate that holds responses until the test releases them. A held request counts as accepted before it is held.
- It records the most requests it had in flight for each endpoint.
- A gate only delays or chooses the receiver's own answers. It never changes Flowbit's requests, its responses, or a database row.

Rules for every scenario:

- Setup goes through authenticated HTTP or the pages. A scenario reads through the API, the pages, the receiver's record, and each Worker's `/metrics`, never from the database.
- Each scenario has its own workflow family and subscriptions, and archives its subscriptions in cleanup.
- The capture switch is one setting for the whole stack. Each scenario sets the state it needs through the API before it begins. W1 turns capture off first, because it expects the warning.
- A subscription lists only the event types whose deliveries the scenario counts, so the expected number is exact.
- A secret is read from the one-time panel on the page, or from the create response in a scenario that sets up over HTTP. Screenshots mask the secret.
- Waits follow observed states with a bound. No scenario depends on an exact time.

### 5. Browser lifecycle scenarios

Every scenario drives Chromium with real clicks, typing, and keyboard input, checks the console, and keeps screenshots.

| Scenario | Viewports | Required behavior |
| --- | --- | --- |
| W1 create, test, and activate | 1440×900, 1024×768, 390×844 | An administrator opens **Webhooks**, sees the capture warning, and adds a subscription to the receiver. It is created paused, and focus moves to the one-time secret, which the test reads from the panel and gives to the receiver. After the panel is dismissed, and after a reload, the secret is nowhere on the page. **Send test event** delivers `webhook.test` while the subscription is paused, and the receiver verifies it. The warning's link leads to **Engine settings**, where capture is turned on. After **Resume**, a started instance delivers `instance.started` and `task.created`. The delivery's page shows the body byte for byte as the receiver got it, and one succeeded attempt. No horizontal overflow. |
| W2 failures and retries | 1440×900 | The receiver answers `500` once: the delivery shows a scheduled retry and then succeeds without anyone acting, with two attempts and the same `webhook-id` and body. Five deliveries answered `503` start a backoff that the subscription's row shows; once the receiver recovers, a probe succeeds and the held deliveries follow. A `400` fails at once with its failure code, and **Retry** on its row delivers it after the receiver is fixed. A double click on **Retry** sends one request. A second failed delivery is settled with **Discard** on its row: it shows as discarded, offers no further action, and the receiver gets nothing more. |
| W3 bulk recovery | 1440×900, and a 390×844 capture | Twelve deliveries fail with `400`. With the failure-code filter set, bulk **Retry** opens a confirmation that states the count and takes focus. Confirming retries all twelve, and the receiver, fixed meanwhile, verifies each. A second group fails, and bulk **Discard** settles it: the receiver gets nothing more, and the API's list agrees with the page. |
| W4 rotation and revocation | 1440×900 | **Rotate** with an overlap shows a new one-time secret. The next delivery carries two signatures, and the receiver verifies it with the old secret and with the new one. A second rotation during the overlap is refused with the conflict message. After the previous secret is revoked, the next delivery carries one signature, which only the new secret verifies. |
| W5 edit, pause, and captured destinations | 1440×900 | With the Worker stopped, three instances start. The URL is changed to a second endpoint, and three more start. After the Worker starts, the first three events arrive at the old endpoint and the next three at the new one. While the subscription is paused, new instances raise no deliveries and a test event is still delivered. After **Resume**, nothing from the pause arrives. |
| W6 automatic pause and archive | 1440×900, and a 390×844 capture | A `410` fails its delivery, and the subscription shows that it paused itself because the receiver is gone; **Resume** works. With the Worker stopped and deliveries pending, **Archive** asks for confirmation. After the Worker starts, the pending deliveries are discarded and the receiver gets none of them. The archived subscription stays listed and offers no edit, test, rotation, or recovery action. **Retention** lists the webhook deliveries and lifecycle events categories. |
| W7 signal broadcast event and permissions | 1440×900; the permission message at all three | A subscription to `signalBroadcast.completed` without a family receives one event when a broadcast thrown from **Signals** to one waiting instance finishes, and its body matches the broadcast the page shows. A user without the settings role sees only the permission message on **Webhooks** and at a delivery's address. With the one-time secret open, an identity change in a second tab removes the secret and the subscriptions from the first tab. |

A bounded browser run cannot reach three behaviors: the automatic pause after 72 hours of failing probes, a delivery that uses up its twelve attempts or its 72-hour deadline, and retention's deletion, whose shortest period is one day. `WebhookDispatchTests` covers them on PostgreSQL. This item does not claim them for the browser.

### 6. Scenarios with several Workers

These run at 1440×900 and use the pages to read results. They keep the default 60-second lease, so W9 and W10 each wait about a minute and a half.

| Scenario | Required behavior |
| --- | --- |
| W8 two Workers share one queue | Two Workers run with delivery on. Nine subscriptions with concurrency 4, each with its own endpoint, take `instance.started`, and 100 instances start while each endpoint answers after 300 ms, so that the run lasts long enough for both Workers to send. Each of the 900 deliveries arrives once. No endpoint ever has more than four requests in flight. The count of successful sends rises in the `/metrics` of both Workers. **Webhooks** shows every delivery succeeded. |
| W9 a hard stop after the receiver accepted | Two Workers run. The endpoint records one request and holds its response. The test reads `flowbit_webhooks_sends_in_flight` from both Workers and kills the one that reports the send, then releases the gate. No Worker is started while the request is held: a start takes about 15 seconds on the reference machine, and the held request times out after 15. Once the lease has expired, the other Worker returns the delivery to the queue and sends it again. The second request has the same `webhook-id` and the same body hash, a later `webhook-timestamp`, and a valid signature. The receiver has two receipts and one side effect. The delivery's page shows a first attempt with an unknown outcome and a second that succeeded. The instance that raised the event is unchanged, and no workflow incident opened. |
| W10 a Worker lost during a run, then replaced | Two Workers run. Three subscriptions take `instance.started`, their endpoints answer after 200 ms, and 100 instances start, which makes 300 deliveries. Worker 1 is killed once the receiver has 60 receipts. Worker 2 finishes the rest: every delivery ends succeeded, and every event's side effect happened once. Repeated receipts number at most 12, because three subscriptions with four sends each bound what both Workers have in flight together, and each belongs to a delivery whose first attempt has an unknown outcome. A new Worker then starts, and the next 20 events are delivered once each. |

W9 stands for every stop between the receiver's acceptance and the Worker's record of it. Whether the Worker dies before it reads the `2xx` or just after, the database holds the same state: a send intent with no outcome.

Each scenario keeps the receiver's record, the logs of every Worker, the `/metrics` it read, and its screenshots under the run's artifact folder.

### 7. Producer assertions

`LifecycleEventCaptureTests` becomes a partial class with two new files, `LifecycleEventCaptureTests.MessageStart.cs` and `LifecycleEventCaptureTests.AdministrativeActions.cs`, as `SignalBroadcastLifecycleEventTests` is already split. The new tests reuse its helpers and take their request shapes from `MessageStartApiTests`, `InstanceAdministrativeActionApiTests`, `AdministrativeActionRuntimeModeApiTests`, `AdministrativeTimerBoundaryOverrideApiTests`, and `AdministrativeActionBatchLifecycleApiTests`. Those batch test classes each keep a private `ProcessBatchJobAsync`, which runs a batch job in the test process; the new file gets its own copy, as they do.

Every case runs inside `WithCaptureAsync` with a subscription to all types for the test's own family, and checks:

- the event types in order;
- every body against the catalog, with `LifecycleEventBodies.AssertMatchesCatalog`;
- the identities: instance, workflow key, definition id and version, and for task events the task, token, node id and external id, node execution, and the multi-instance execution and item index;
- that no body holds a payload value, a client id or secret, a header value, an idempotency or business key, an administrator's name, or a reason.

"Records nothing" means that no event exists for the test's subscription revision.

| | Path | Expected |
| --- | --- | --- |
| P1 | A message start that rests on a user task. | `instance.started`, then `task.created`. The instance is the one the acknowledgement names. |
| P2 | A message start whose mapped value assigns the task. | `task.created`, then `task.assigned`. The assignee is the internal recipient and is not in the body. |
| P3 | A message start that runs straight to an end event. | `instance.started` and `instance.completed`. |
| P4 | A message start that reaches an error end event. | `instance.started` and `instance.faulted`. |
| P5 | A message start while a newer published version is not the default. | The events carry the default's definition id and version. |
| P6 | A repeated idempotency key, and a repeated business key. | `409` each time. Records nothing. |
| P7 | A wrong client secret, a missing or wrong header, a failed mapping, and an unknown start selector. | `401` or `400`. Records nothing. |
| P8 | A script task that fails after the instance row was inserted. | `400`. The rollback removes `instance.started` with the instance. |
| P9 | A message delivered to an intermediate catch that leads to a user task, then the same delivery key again, then wrong credentials. | `task.created` once. The `409` and the `401` record nothing. This case goes beyond the criterion and uses the same fixture. |
| P10 | An immediate administrative action on an ordinary task. | `task.completed` for the source task, then the events of the continuation. |
| P11 | The same request with a stale fence, a position of another instance, an invalid input, and a caller without the role. | `409`, `404`, `400`, and `403`. Records nothing. |
| P12 | `forceParent` on a parallel multi-instance task with one child already completed. | `task.cancelled` with `previousTaskStatus` `active` for each unfinished child, nothing for the completed one, and the continuation once. |
| P13 | `completeAllChildren` on a sequential task with one active and two pending children. | `task.completed` for the active child. `task.created`, then `task.completed`, for each pending child. The continuation once. |
| P14 | `forceParent` on a sequential task: once with assigned pending children (collection), once with unassigned ones (cardinality). | In both runs, `task.cancelled` with `previousTaskStatus` `active` for the active child. `task.cancelled` with `pending` for each assigned pending child. Nothing for an unassigned pending child. |
| P15 | A timer-boundary action, through a batch, on a host whose boundary has `cancelActivity` `false`. | `task.cancelled` for the host, then the continuation's `task.created`. |
| P16 | A batch of three positions: one eligible, one that moved before execution, and one whose continuation fails. | Events for the eligible item only. The skipped and the failed item record nothing. |
| P17 | Preparing, confirming, and cancelling a batch; confirming again; running the execution job again. | Records nothing beyond P16's events. |
| P18 | An administrative action on a task with `asyncAfter`. | `task.completed` when the action commits. The continuation's events once, when its job runs. |
| P19 | A signal start, delivered by its job in the test process: one that rests on a user task, one skipped for a duplicate business key, and one whose payload fails a mapping. | `instance.started`, then `task.created`, for the first. The other two record no instance or task event. |
| P20 | A signal delivered to a catch that leads to a user task, and to an interrupting boundary on a user task. | `task.created` for the catch's task. `task.cancelled` for the boundary's host, then `task.created` for its continuation. |

P19 and P20 go beyond the criterion, as P9 does. Signal events shipped after INT-01 was accepted, a signal start is a new way to create an instance, and no test asserts an instance or task event for a signal start or a signal delivery. The two cases go in a new file of `SignalBroadcastLifecycleEventTests`, whose helpers already deliver a signal to a catch and to a start with capture on, and they subscribe to the instance and task types only.

**The producer sweep.** The whole test project is run once more with `FLOWBIT_TEST_LIFECYCLE_CAPTURE=all`, as the [runtime reference](../../Flowbit/README.md#verification) describes, at the commit that holds P1 to P20. The whole-suite sweep on record is from 2026-11-07; since then only the signal classes were swept, for EVENT-04D and EVENT-04E. The record gives the pass count, the events recorded for each type, and, for every failure, whether it also fails without capture. The sweep shows that capture breaks no producer path added since; it does not show that each path's events are right.

A case where the code differs from the [INT-01 catalog](int-01-outbound-lifecycle-webhooks.md#2-event-catalog-and-producer-coverage) is a finding: it is recorded, and the user decides whether the code or the catalog is right.

### 8. Recovery rehearsals

The three rehearsals are manual, with published Release builds, synthetic data, and the load tool's stub as the receiver (`--stub-only` with `--stub-secret`). Each is recorded on this page under four headings: prerequisites, steps as performed, outcome, and differences from the [guide](../deployment.md#signing-keys-and-the-key-ring). A step that the guide gets wrong or leaves out is corrected in the guide in the same change.

**The source stack.** PostgreSQL in a container, the API, and one Worker run as host processes with a certificate made for the rehearsal, not the developer's own. It holds:

- subscription A with one current key;
- subscription B, rotated once with a 24-hour overlap, so that it has a current and a previous key;
- deliveries that succeeded, at least one that failed, and some left pending by turning delivery off.

The stub holds A's secret and both of B's.

**Rehearsal 1: restore on a separate stack.**

1. Stop the source's API and Worker. Take a `pg_dump` of the database, and copy the certificate file and its password, as the guide's backup rule says.
2. Restore the dump into a second PostgreSQL container. Start an API and a Worker from another published folder, with the certificate at another path and with delivery off, which is the default.
3. With delivery off, record what the restored queue holds and that the stub receives nothing. Then turn delivery on.
4. Check the restored stack:
   - the Worker's `/health/ready` is healthy;
   - both subscriptions and their key states are listed;
   - a test event to A is accepted with `202`, and the stub verifies it with the secret that the source stack issued;
   - a test event to B carries two signatures, and the stub verifies both;
   - the pending deliveries of the source arrive with their original `webhook-id`s, at the receivers the backup names;
   - a rotation of A works.
5. The negative control: start the Worker with a certificate that did not wrap the ring. Readiness must be `Degraded` and name the cause, create and test must return `503`, nothing may be sent, and the key ring must gain no row. Then restore the right certificate and record how the host recovers.
6. Another operating system: restore the same dump into a Compose project of its own, with its own name, ports, and volume, and with the certificate in the folder Compose mounts. Its containers cannot reach a receiver on the host's loopback address, so the evidence is indirect: readiness is healthy with delivery on, a test event is accepted with `202`, and its attempt fails with a code other than `signing_unavailable`, which shows that the secret was unprotected before the send was refused.

Step 3 is there because a restored copy sends the backup's pending deliveries to the backup's receivers once a Worker with delivery on starts, and the guide does not say so. If the rehearsal shows it, the guide gains a warning for a restore into a test or staging copy: keep delivery off, or archive the subscriptions, before such a Worker starts.

**Rehearsal 2: a planned certificate change.** It goes beyond the criterion, takes a few minutes, and runs on the restored host-process stack before the loss is rehearsed.

1. Make a second certificate. Configure it as `CertificatePath` and the first under `PreviousCertificates` on the API and the Worker, and restart them.
2. Check that deliveries to A and B are still signed with their existing secrets, and that a new subscription's secret works.
3. Record what each row of the key ring shows, and whether a row tells which certificate wrapped it. Data Protection wraps a ring key when it creates the key and does not wrap it again, so the existing keys should still depend on the first certificate. That expectation comes from the library's design, not from an observation here.
4. Remove the first certificate from `PreviousCertificates`, restart, and record what the hosts report. Then put it back.
5. Answer two questions the guide leaves open: when, if ever, may the earlier certificate be retired, and how does an operator tell which ring rows a certificate wrapped? The loss steps ask the operator to delete exactly those rows.

A key ring with keys wrapped by two certificates cannot be made in a bounded run, because Data Protection adds a key only when the current one nears the end of its 90 days. The record says so, and the loss of one of two such certificates stays unrehearsed.

**Rehearsal 3: the certificate is lost.** It runs on the same stack, with pending deliveries for A and B.

1. Simulate the loss: stop the API and the Worker, make a new certificate, and configure only the new one.
2. Start them and record the unavailable state: `Degraded` readiness and its message, `503` on create, rotate, test, resume, and retry, nothing sent, and no attempt spent on the pending deliveries.
3. Follow the guide's four steps in order, and record after each one what the pages, the API, and the stub show.
4. Answer these questions, which the guide leaves open:
   - With delivery on, do the pending deliveries all fail with `signing_unavailable` before any secret is rotated? Does turning delivery off, or pausing the subscriptions, until the secrets are rotated avoid that?
   - After a rotation with the default overlap, do deliveries still fail until the old key is revoked? This is the [possible gap](#facts-the-plan-rests-on).
   - Subscription B has a previous key in its overlap. Is its rotation refused until that key is revoked?
   - How many bulk retry requests does the backlog need, at 1,000 deliveries a request?
5. Finish: give the stub the new secrets, retry in bulk, and check that every delivery arrives with its original `webhook-id` and a signature the new secret verifies.

If the rehearsal confirms the gap, the guide's steps change: pause or turn delivery off first, revoke previous keys, rotate without an overlap, then resume and retry. A change to the product, such as signing with the current key when a previous key cannot be unprotected, is a separate proposal to the user.

### 9. Documentation

| Page | Update |
| --- | --- |
| This page | **Current state** gains a dated record for each package: figures, test counts, rehearsal records, findings, and what was not done. The criteria are ticked only with that evidence. |
| [Deployment guide](../deployment.md) | [Webhooks](../deployment.md#webhooks) in capacity planning: the repeated capture cost, concurrent starts, the 1,000-child commit, the transactions of one delivery, the measured receiver time, and the cause of each missed target. [Signing keys and the key ring](../deployment.md#signing-keys-and-the-key-ring): corrections from the rehearsals, which may include the order of the loss steps, a warning about delivery from a restored copy, and when an earlier certificate may be retired. The [runbooks](../deployment.md#monitoring-and-runbooks) where a rehearsal changes an action. |
| [Load test README](../../Flowbit/tools/LifecycleLoadTest/README.md) | The new options, the phase script, and the backlog and multi-instance commit recipes, in PowerShell and Bash. |
| [Acceptance suite README](../../Flowbit/tests/Flowbit.BrowserAcceptanceTests/README.md) | The `--filter FullyQualifiedName~WebhookAcceptanceTests` command, the webhook stack and its receiver, several Workers and the hard stop, the rows W1 to W10, and the retained evidence. |
| [Smoke suite README](../../Flowbit/tests/Flowbit.BrowserTests/README.md) | One line under its fixture boundaries: a smoke stack refuses additional Workers too. |
| [Runtime reference](../../Flowbit/README.md#verification) | The producer paths that now have their own assertions. |
| [AGENTS.md](../../AGENTS.md) | The acceptance suite's paragraph: a stack may own several Workers, and the webhook collection owns a receiver. |
| [INT-01](int-01-outbound-lifecycle-webhooks.md) | Each line of its deferred verification gets the date and the place of its evidence. |
| [Backlog](README.md) and [PERF-01](perf-01-throughput-and-worker-capacity.md) | This item's status when it changes, and PERF-01's webhook figures if the new runs replace them. |

The API reference, the developer guide, and the UI guide change only if a scenario shows that they describe something the product does not do. The final report states **Documentation impact: none** for them otherwise.

### 10. Tests and verification

The commands are the same in PowerShell and Bash, from the repository root, after the publish and build steps of the [acceptance README](../../Flowbit/tests/Flowbit.BrowserAcceptanceTests/README.md#setup-and-commands):

```text
dotnet test Flowbit/Flowbit.slnx --nologo --verbosity quiet
dotnet test Flowbit/tests/Flowbit.BrowserAcceptanceTests/Flowbit.BrowserAcceptanceTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~WebhookAcceptanceTests
dotnet test Flowbit/tests/Flowbit.BrowserAcceptanceTests/Flowbit.BrowserAcceptanceTests.csproj -c Release --no-build --no-restore
dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore
git diff --check
```

| Package | Evidence |
| --- | --- |
| A | The load tool's output for every run, the phase and statement reports, and the decision-gate record. The tool's changed options are exercised in PowerShell; Bash commands that could not be run are named as unexercised. |
| B and C | The webhook acceptance tests pass, alone and in a full acceptance run. The harness cases pass. The screenshots at each viewport and the console diagnostics are reviewed by eye, because a passing headless run does not replace that review. |
| D | The three new files pass with the webhook-affected classes, and the full solution passes. The producer sweep's pass count and event counts are recorded, with each failure compared against a run without capture. |
| E | The three rehearsal records, and the guide's corrections read against them. |

Before any criterion is ticked, its table in this plan is walked case by case against the tests and records, and each case is marked done, changed, or not done with its reason. The heavy suites and the measurements take turns on the machine and never run together.

### 11. Delivery sequence and risks

| Step | Work | Done when |
| --- | --- | --- |
| 1 | Producer assertions P1 to P20, then the producer sweep. | The tests pass, the sweep is recorded, and every finding is recorded and decided. |
| 2 | Load-tool changes, then the runs of [section 3](#3-performance). | The figures and the decision-gate record are on this page and in capacity planning. |
| 3 | The acceptance stack of [section 4](#4-the-webhook-acceptance-stack). | The harness cases pass, and the other acceptance collections still pass. |
| 4 | W1 to W7. | They pass, and their screenshots are reviewed. |
| 5 | W8 to W10. | They pass three times in a row. |
| 6 | The three rehearsals. | Their records are on this page, and the guide is corrected. |
| 7 | Documentation, INT-01's page, and the audit of [section 10](#10-tests-and-verification). | Every criterion is ticked with its evidence, or its open part is named, and the user sets the status. |

Steps 1, 2, and 3 do not depend on each other. Step 6 needs the stub's `--stub-secret` from step 2.

| Risk | What contains it |
| --- | --- |
| A check finds a product defect, such as the possible gap in the certificate-loss steps or an event that differs from the catalog. | The package stops, the finding is recorded, and the user decides. No product code changes inside a verification commit. |
| The Worker-stop scenarios are slow or unsteady. | They wait for observed states with a bound, keep the default lease, and run in a collection of their own. Step 5 asks for three passes in a row. |
| The Docker clock runs behind the host's. | Leases are judged by the database clock, and scenarios wait for states, not times. The load tool already reports the clock difference. |
| Four processors carry two Workers, the API, the UI, Chromium, and PostgreSQL. | The webhook collection is serial, and nothing else runs beside it. |
| A measurement is spoiled by other work on the machine. | The quiet-machine rule, two runs for each figure, and processor use recorded for each process. |
| The shared fixture changes break other acceptance collections. | The single-Worker methods keep their meaning, the harness cases cover the new ones, and step 3 ends with a full acceptance run. |
| The capture switch is one setting for the whole test database. | The new tests use `WithCaptureAsync`, which restores it, and run in the existing serial collection. |
| The figures are read as a sizing guarantee. | Each result names the machine, its processor use, and that it is a development machine. |
