# Lifecycle load test

This console tool measures how much work a Flowbit stack can carry. It runs
workflows from the [example catalog](../../../examples/README.md) through the
HTTP API, in up to four kinds of case side by side, each with its own number of
virtual users:

- **Purchase requests** (`--users`) run the purchase-request showcase from
  submission to order, with a separate actor for each role.
- **Timer cases** (`--timer-users`) wait for intermediate timers, recurring
  reminders, and an interrupting deadline.
- **Signal cases** (`--signal-users`) throw signals through the API and from a
  workflow, to waiting instances and to a signal start event.
- **REST cases** (`--rest-users`) run service tasks that call a stub the tool
  starts, inside the API's request or as Worker jobs.

Beside them, `--broadcast` measures one [large broadcast](#large-broadcast):
many waiting instances, one throw, and how fast the Worker delivers it.
`--mi-commit` measures the [commits of one large multi-instance task](#multi-instance-commits),
and `--webhook-backlog` [webhook delivery from a backlog](#delivery-from-a-backlog).

It reports each kind's completed cases per second, the latency of every
operation, how late each timer and signal arrived, and, with `--database`, how
much the database grew, how long Worker jobs waited, and how many sessions
waited on locks. A virtual user starts its next case as soon as the last one
ends, so the result is the stack's maximum rate, not the response time people
see at ordinary usage.

It also sets up the conditions a small test database lacks:
[webhook receivers](#rest-service-tasks-and-webhooks),
[several API and Worker processes](#several-api-and-worker-processes),
[many open tasks](#many-open-tasks), and
[months of history](#months-of-history), with read probes that time inboxes and
searches on the result.

The results recorded for a development machine, and how to turn them into a
daily volume, are in [Capacity planning](../../../docs/deployment.md#capacity-planning).
Use `tools/InstanceLoadTest` instead to measure only instance starts.

## What each case does

### Purchase requests

Each case runs
[`01-purchase-request-approval.json`](../../../examples/showcases/01-purchase-request-approval.json):

| Step | Actor | HTTP requests |
| --- | --- | --- |
| Submit | `Requester` | `POST /api/instances` with a unique `requestNumber` and an amount. |
| Approve | `Manager` named as `managerUser` | Inbox page, inbox search by instance, available flows, **Approve**. |
| Board vote, for 20% of requests (amounts of 25,000 or more) | Two different `BoardMember` actors | The same four requests each, with **Approve**. |
| Confirm the budget | A `Finance` actor from the pool | The same requests plus a claim, then **Budget Confirmed**. |
| Assign supplier selection | `ProcurementLead` | Task-management search, then assign to a buyer. |
| Select the supplier and place the order | `Buyer` | The same four requests for **Supplier Selected**, then for **Order Placed**, which must complete the instance. |
| Check the result | `Requester` | `GET /api/instances/{id}`. |

That is about 7 writes and 15 reads per request. `--no-browse` leaves out the
inbox page before each action and the final detail read, which leaves the reads
needed to find each task. `--park-at` stops each request early to leave open
work behind; see [many open tasks](#many-open-tasks).

### Timer cases

| Share | Workflow | What happens | What the tool records |
| --- | --- | --- | --- |
| Half | [Intermediate timer delay](../../../examples/timers/02-intermediate-timer-delay.json) | The instance waits 30 seconds at a timer; the tool then completes **Timer Fired**. | How long after the due time the task existed. |
| A quarter | [User-task reminder and deadline](../../../examples/timers/05-user-task-reminder-and-deadline.json) | Three reminders 15 seconds apart each run a script; the tool approves the task at 52 seconds, before the one-minute deadline. | How many reminders had fired when the task closed. |
| A quarter | The same workflow, left alone | After its reminders, the one-minute deadline cancels the task and opens **Escalated Approval**, which the tool completes. | How long after the deadline the escalated task existed. |

### Signal cases

Each case runs three steps with
[signal boundaries](../../../examples/signals/02-signal-boundaries-recall.json),
a [signal end event](../../../examples/signals/04-signal-end-recall-decision.json),
and a [signal start event](../../../examples/signals/05-signal-start-recall-notice.json):

1. It starts an order with a unique order number and throws
   `warehouse.price-update` through the API to that order's business key. The
   non-interrupting boundary opens **Update the invoice**, which the tool
   completes.
2. It starts a recall decision for the same order and takes **Recall**. The
   decision's signal end event throws `warehouse.product-recall` to the order,
   whose interrupting boundary opens **Stop the shipment**; the tool completes it.
3. It throws `warehouse.recall-announced` to the recall-notice family, whose
   signal start event starts an instance; the tool completes
   **Write the customer notice**.

For each step the tool records how long after the throw the task existed. The
first step's throw time is the broadcast's; the second's is when the decision
completed, which is when its end event threw.

### REST cases

Half the cases run each of two examples, or only one with `--rest-mix sync` or
`--rest-mix job`:

| Workflow | What happens | What the tool records |
| --- | --- | --- |
| [REST templating and typed output](../../../examples/service-tasks/01-rest-templating-and-typed-output.json) | The service task has no `asyncBefore`, so the API calls the stub inside the start request, holding the instance's transaction open meanwhile, and maps ten typed fields from the answer. The tool completes **Inspect Typed Outputs**. | The start request's latency, which includes the call. |
| [Retries and incident recovery](../../../examples/durable-jobs/02-retries-and-incident-recovery.json) | The service task has `asyncBefore`, so a Worker job calls the stub between its own short transactions. The tool completes **Inspect Recovered Result**. | How long after the start the task existed. |

The stub answers after `--stub-delay-ms` (default 100 ms). For the second
example it counts calls by the job id the workflow sends: a `recover` job must
be called once, and with `--rest-fail-share` a share of jobs are `fail-once`,
whose first call gets `503`, so the job retries two seconds later and must be
called exactly twice. The summary reports any job called another number of
times. The stub's service is always recovered, so `recover` succeeds on its
first call.

Timer, signal, and REST job cases need a running Worker. While the tool waits for one, it
polls the inbox, starting at `--poll-ms` and backing off to 10 seconds, as a
person refreshing a page would; delays come from server timestamps, so the
polling interval does not change them. The tool finds every node and flow it
uses by its external id and stops with an error if one is missing.

### Large broadcast

`--broadcast <n>` publishes
[signal example 01](../../../examples/signals/01-signal-catch-policy-change.json)
under a family of its own (`lt-broadcast-<tag>`), in `--broadcast-versions`
versions, and starts `n` claims spread evenly over them, `--broadcast-users` at a
time. The starts happen before the measured window. As the window opens, the tool
throws `claims.policy-changed` once to the family and reads the broadcast every
second until it finishes, so purchase, timer, signal, and REST cases given in the
same run measure what the broadcast costs them.

The broadcast gets delivery jobs for each version, and a version with enough
claims is split into several jobs by
[`Signals.MaxDeliveryJobsPerDefinition`](../../../docs/engine-settings.md#signalsmaxdeliveryjobsperdefinition).
Versions are how to measure several jobs with a build that does not split; the
setting is how to measure the split itself. The throw is refused above
`Signals.MaxSubscriptionsPerBroadcast` (10,000 by default).

The tool reports the throw request's time, the delivery time from the throw to
the finish by the server's clock, the deliveries per second, and the final
counts. Over the same window it reports processor use: the whole machine's, the
PostgreSQL container's with `--pg-container`, the Worker's with `--worker-pid`,
and other processes' with `--other-pid`. On Docker Desktop, give `--other-pid`
the ids of `com.docker.backend`, which carries every statement between a Worker
on the host and PostgreSQL in a container. With `--database` it also lists the
broadcast's delivery jobs with how long each waited and ran, and, when the
database has `pg_stat_statements`, the statements per delivery, which include
other clients of that database. The Worker jobs table lists the share jobs of
split broadcasts on a line of their own, `signalBroadcastDeliver share`, because
they wait for a share slot on purpose. The delivery needs a running Worker, and
the tool exits with `1` if the broadcast does not end `completed` with every
claim delivered.

## Run it

You need the .NET 10 SDK and Docker. Run against a database you throw away: the
tool creates thousands of instances and deletes none. Run the commands from the
repository root, each host in its own terminal. Use `Release` builds and keep
host logging at warnings, or console output becomes part of what you measure.

The API command sets `Maximum Pool Size=60`. Without it Npgsql allows each API
process 100 connections, which is also PostgreSQL's default `max_connections`,
so a burst of users leaves none for the Worker and fails requests with
`53300: sorry, too many clients already`.

The API and Worker prepare statements automatically and turn PostgreSQL's JIT
compiler off unless the connection string sets them; see
[database connections](../../../docs/deployment.md#database-connections). To
measure without them, add `;Max Auto Prepare=0;Options=-c jit=on` to both
connection strings. The database container gets `--shm-size=1g`, because
Docker's default 64 MB of shared memory fails large parallel queries.

### PowerShell

Start a disposable PostgreSQL 17 database:

```powershell
docker run -d --name flowbit-load-pg --shm-size=1g -e POSTGRES_USER=flowbit -e POSTGRES_PASSWORD=load-test-only -e POSTGRES_DB=flowbit_load -p 127.0.0.1:55447:5432 postgres:17
```

Start the API in a second terminal. It applies migrations, then logs
`Application started`:

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
$apiRoot = (Resolve-Path ./Flowbit/src/Flowbit.Api).Path
dotnet run -c Release --no-launch-profile --project ./Flowbit/src/Flowbit.Api/Flowbit.Api.csproj -- --contentRoot $apiRoot --environment Development --Authentication:Mode DevelopmentToken --Serilog:MinimumLevel:Default Warning --urls http://127.0.0.1:5017 --ConnectionStrings:Flowbit "$db;Maximum Pool Size=60"
```

Start a Worker in a third terminal. Timer and signal cases need it, and purchase
requests should run beside one, as a deployment would:

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
$workerRoot = (Resolve-Path ./Flowbit/src/Flowbit.Worker).Path
dotnet run -c Release --no-launch-profile --project ./Flowbit/src/Flowbit.Worker/Flowbit.Worker.csproj -- --contentRoot $workerRoot --environment Development --Logging:LogLevel:Default Warning --FlowbitWorker:HealthListenUrl http://127.0.0.1:8081 --ConnectionStrings:Flowbit $db
```

Import and publish the eight example definitions, warm up, then measure purchase
requests alone and with timer and signal cases:

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --setup
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --cases 400
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --duration 180 --users 8 --database $db
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --duration 180 --users 8 --timer-users 120 --signal-users 4 --database $db
```

Stop the hosts with Ctrl+C, then remove the database:

```powershell
docker rm -f flowbit-load-pg
```

### Bash

Start a disposable PostgreSQL 17 database:

```bash
docker run -d --name flowbit-load-pg --shm-size=1g -e POSTGRES_USER=flowbit -e POSTGRES_PASSWORD=load-test-only -e POSTGRES_DB=flowbit_load -p 127.0.0.1:55447:5432 postgres:17
```

Start the API in a second terminal. It applies migrations, then logs
`Application started`:

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --no-launch-profile --project ./Flowbit/src/Flowbit.Api/Flowbit.Api.csproj -- --contentRoot "$PWD/Flowbit/src/Flowbit.Api" --environment Development --Authentication:Mode DevelopmentToken --Serilog:MinimumLevel:Default Warning --urls http://127.0.0.1:5017 --ConnectionStrings:Flowbit "$db;Maximum Pool Size=60"
```

Start a Worker in a third terminal. Timer and signal cases need it, and purchase
requests should run beside one, as a deployment would:

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --no-launch-profile --project ./Flowbit/src/Flowbit.Worker/Flowbit.Worker.csproj -- --contentRoot "$PWD/Flowbit/src/Flowbit.Worker" --environment Development --Logging:LogLevel:Default Warning --FlowbitWorker:HealthListenUrl http://127.0.0.1:8081 --ConnectionStrings:Flowbit "$db"
```

Import and publish the eight example definitions, warm up, then measure purchase
requests alone and with timer and signal cases:

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --setup
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --cases 400
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --duration 180 --users 8 --database "$db"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --duration 180 --users 8 --timer-users 120 --signal-users 4 --database "$db"
```

Stop the hosts with Ctrl+C, then remove the database:

```bash
docker rm -f flowbit-load-pg
```

### Reading the result

- **Throughput.** Run at several user counts. While throughput still rises, the
  stack has spare capacity; once it stays flat and latency grows with each step,
  the stack is saturated and extra users only wait longer. Check the host's CPU
  at the same time to see which process saturates. Timer cases last 30 to 60
  seconds by design, so their rate follows from the number of timer users; what
  they measure is how late timers fire.
- **Timer and signal delays.** The delay table shows, per kind of event, how long
  after its due time or throw the task it opens existed. On a stack with spare
  capacity this is well under a second. **Tasks closed with reminder work still
  queued** counts reminder cases whose instance was still running when its task
  closed, because a reminder's script was waiting for the Worker; the instance
  completes once it runs.
- **Worker jobs.** With `--database`, the tool lists the jobs the Worker
  finished during the run by kind and queue. Timer firings run on the `control`
  queue; script and service tasks run by the Worker and signal deliveries run on
  the `activity` queue. **start** is how long after its due time each job began:
  when it grows, the Worker is behind. The Worker's `MaxConcurrency`,
  `ActivityConcurrency`, and `GuaranteedActivityConcurrency` settings set how
  many jobs of each queue it runs at once; see
  [sizing the Worker's slots](../../../docs/deployment.md#sizing-the-workers-slots).
- **The Worker's queue.** With `--database`, the tool also samples the job queue
  once a second: the due and the running jobs of each queue, on average and at
  most; the share of samples in which every slot ran a job (`--worker-slots`
  gives the slots of all Workers together, 8 by default); and how often an
  activity job was due while none ran. A second line gives the same for the time
  in which new work started, the first `--duration` seconds. A Worker that leaves
  slots empty while jobs are due is slow to lease, not short of slots.
- **Lease rounds.** With `--worker-metrics <url>`, the tool reads the Workers'
  `/metrics` before and after the run and reports their lease rounds: how many
  ran, how long one took on average, the share of the run spent inside a round,
  the jobs leased in a round, and the rounds that leased nothing; then how long
  a job ran, the slots that were busy on average, and how long jobs of each
  queue waited after their due time. A Worker runs one round at a time, so the
  time of a round bounds how fast it can fill its slots.
- **Database.** The database line reports bytes and instances added during the
  run and PostgreSQL transactions per HTTP request; every statement that runs
  outside an explicit transaction counts as one. Its figures include any other
  client of that database.
- **Statements.** When the database has `pg_stat_statements`, a statements line
  gives the statements run during the run, for each HTTP request, and, when only
  purchase requests ran, for each purchase request. The count includes the seven
  statements Npgsql sends to reset a connection each time a request takes one from
  the pool, other clients, and the tool's own sampling, about two statements a
  second. It leaves out every `SAVEPOINT` and `RELEASE` that ran as a prepared
  statement, which Npgsql does from a connection's second use of one; the server's
  log shows them with `log_statement = 'all'`. The test
  `PurchaseRequestBudgetTests` counts the same purchase request's connections and
  round trips, savepoints included, request by request.

- **Sessions.** With `--database`, the tool samples PostgreSQL's sessions once a
  second and reports how many waited on a lock, how many sat idle inside an open
  transaction, and how many were connected. The database line adds deadlocks and
  rollbacks during the run, and a clock line gives the database's clock against
  the machine's, which matters only for webhook timings.
- **Several APIs.** With more than one `--api` URL, the summary adds each API's
  request count and latency.

To compare two builds, publish both to the same disk and alternate their runs:
a few percent can come from where the binaries live rather than from the code.

### The Worker under a backlog

To see how a Worker shares its slots, give it more timers than it can fire on
time and read the queue sample, the lease rounds, and the delays. On the
reference machine 300 timer users are near one Worker's limit and 600 are past
it:

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --timer-users 300 --signal-users 8 --duration 180 --database $db --worker-metrics http://127.0.0.1:8081
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --timer-users 600 --signal-users 8 --duration 180 --database $db --worker-metrics http://127.0.0.1:8081
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --timer-users 300 --signal-users 8 --duration 180 --database "$db" --worker-metrics http://127.0.0.1:8081
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --timer-users 600 --signal-users 8 --duration 180 --database "$db" --worker-metrics http://127.0.0.1:8081
```

Start the Worker with `--FlowbitWorker:GuaranteedActivityConcurrency 0` to
compare with timers always first. The timer cases start in waves, so wait
between runs until no job is due, or the next run begins inside the last one's
backlog.

[`sql/lease-ranking.sql`](sql/lease-ranking.sql) times the statement a lease
round ranks queued jobs with, over due jobs that it generates in a transaction
and rolls back. Run it with no Worker running, on a database that holds
instances, such as one a load run has used. `n` is the number of due jobs,
`keys` the instances they are spread over, `head` the due jobs of one instance
placed ahead of all others, and `class` the queue:

```powershell
Get-Content ./Flowbit/tools/LifecycleLoadTest/sql/lease-ranking.sql | docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load -v n=30000 -v keys=100000 -v head=0 -v class=control
```

```bash
docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load -v n=30000 -v keys=100000 -v head=0 -v class=control < Flowbit/tools/LifecycleLoadTest/sql/lease-ranking.sql
```

It prints three timings and the plan. The time should not grow with `n`, unless
`head` is larger than 64: one instance with more due jobs at the head of the
queue than a round's first read holds makes the statement rank every due job.
The script keeps one generic plan, as the Worker's prepared statement may, and
turns sorting off, as the Worker does for this statement. Run it on a database
that has had backlogs: the queue's indexes keep the pages a backlog filled, and
that is when PostgreSQL's choice of index matters.

## REST service tasks and webhooks

The tool's stub stands in for the service the REST examples call and for
webhook receivers. Give the API and Worker its address as the examples'
`exampleApiBaseUrl` (the stub ignores `exampleApiToken`, but the examples need a
value), and for webhooks a key-ring certificate made as the
[deployment guide](../../../docs/deployment.md#signing-keys-and-the-key-ring)
describes, permission to deliver to a loopback HTTP receiver, and delivery on the
Worker. `--webhooks <n>` then creates `n` subscriptions to every subscribable
event type, turns lifecycle capture on, checks every delivery's signature, and
afterwards waits for the queue to drain, archives the subscriptions, and turns
capture off again if it was off.

PowerShell, with the database from [Run it](#run-it):

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
$extra = @('--WorkflowContext:Config:exampleApiBaseUrl', 'http://127.0.0.1:5099', '--WorkflowContext:Config:exampleApiToken', 'load-test-stub',
    '--Webhooks:KeyProtection:CertificatePath', (Resolve-Path ./dev/webhooks/webhook-keys.pfx).Path, '--Webhooks:KeyProtection:CertificatePassword', 'flowbit-local-webhooks',
    '--Webhooks:Network:AllowLoopbackHttp', 'true')
$apiRoot = (Resolve-Path ./Flowbit/src/Flowbit.Api).Path
dotnet run -c Release --no-launch-profile --project ./Flowbit/src/Flowbit.Api/Flowbit.Api.csproj -- --contentRoot $apiRoot --environment Development --Authentication:Mode DevelopmentToken --Serilog:MinimumLevel:Default Warning --urls http://127.0.0.1:5017 --ConnectionStrings:Flowbit "$db;Maximum Pool Size=60" @extra
```

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
$extra = @('--WorkflowContext:Config:exampleApiBaseUrl', 'http://127.0.0.1:5099', '--WorkflowContext:Config:exampleApiToken', 'load-test-stub',
    '--Webhooks:KeyProtection:CertificatePath', (Resolve-Path ./dev/webhooks/webhook-keys.pfx).Path, '--Webhooks:KeyProtection:CertificatePassword', 'flowbit-local-webhooks',
    '--Webhooks:Network:AllowLoopbackHttp', 'true', '--Webhooks:DeliveryEnabled', 'true')
$workerRoot = (Resolve-Path ./Flowbit/src/Flowbit.Worker).Path
dotnet run -c Release --no-launch-profile --project ./Flowbit/src/Flowbit.Worker/Flowbit.Worker.csproj -- --contentRoot $workerRoot --environment Development --Logging:LogLevel:Default Warning --FlowbitWorker:HealthListenUrl http://127.0.0.1:8081 --ConnectionStrings:Flowbit $db @extra
```

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --setup
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --rest-users 16 --rest-mix sync --duration 120 --stub 5099 --database $db
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --rest-users 16 --rest-mix job --duration 120 --stub 5099 --database $db
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 8 --duration 180 --webhooks 10 --stub 5099 --database $db
```

Bash:

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
extra=(--WorkflowContext:Config:exampleApiBaseUrl http://127.0.0.1:5099 --WorkflowContext:Config:exampleApiToken load-test-stub
  --Webhooks:KeyProtection:CertificatePath "$PWD/dev/webhooks/webhook-keys.pfx" --Webhooks:KeyProtection:CertificatePassword flowbit-local-webhooks
  --Webhooks:Network:AllowLoopbackHttp true)
dotnet run -c Release --no-launch-profile --project ./Flowbit/src/Flowbit.Api/Flowbit.Api.csproj -- --contentRoot "$PWD/Flowbit/src/Flowbit.Api" --environment Development --Authentication:Mode DevelopmentToken --Serilog:MinimumLevel:Default Warning --urls http://127.0.0.1:5017 --ConnectionStrings:Flowbit "$db;Maximum Pool Size=60" "${extra[@]}"
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
extra=(--WorkflowContext:Config:exampleApiBaseUrl http://127.0.0.1:5099 --WorkflowContext:Config:exampleApiToken load-test-stub
  --Webhooks:KeyProtection:CertificatePath "$PWD/dev/webhooks/webhook-keys.pfx" --Webhooks:KeyProtection:CertificatePassword flowbit-local-webhooks
  --Webhooks:Network:AllowLoopbackHttp true --Webhooks:DeliveryEnabled true)
dotnet run -c Release --no-launch-profile --project ./Flowbit/src/Flowbit.Worker/Flowbit.Worker.csproj -- --contentRoot "$PWD/Flowbit/src/Flowbit.Worker" --environment Development --Logging:LogLevel:Default Warning --FlowbitWorker:HealthListenUrl http://127.0.0.1:8081 --ConnectionStrings:Flowbit "$db" "${extra[@]}"
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --setup
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --rest-users 16 --rest-mix sync --duration 120 --stub 5099 --database "$db"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --rest-users 16 --rest-mix job --duration 120 --stub 5099 --database "$db"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 8 --duration 180 --webhooks 10 --stub 5099 --database "$db"
```

To measure what capture costs without delivery, start the Worker with
`--Webhooks:DeliveryEnabled false` and pass `--webhook-wait 0`; deliveries then
queue and the archive at the end settles them. To measure the delivery rate,
create the events quickly and let the queue drain: `--park-at manager --users 16
--cases 3000 --webhooks 1 --stub 5099`. The `Stub` lines report deliveries per
second over the delivery window, how long after its event each delivery arrived,
how long the stub took to answer (from a request's arrival to its response, at
p50 and p95, beside the delay it was asked for), and any repeated delivery or bad
signature; the tool exits with `1` if any arrived, or if a REST job was called the
wrong number of times. `--webhook-concurrency <n>` sets the concurrency of the
subscriptions the tool creates (default: the server's 4).

### Delivery from a backlog

In that run the purchase requests still use the processors while the first
deliveries go out. `--webhook-backlog` measures delivery alone: the tool runs the
cases against a Worker whose delivery is off, waits until fanout has created every
delivery, prints `Backlog ready`, and waits for the first delivery. Restart that
Worker with `--Webhooks:DeliveryEnabled true` then. The report covers the window
from the first delivery to the last one the backlog held:

- deliveries per second;
- with `--database`, the transactions (from `pg_stat_database`) and statements
  (from `pg_stat_statements`) of one delivery, also after subtracting the idle rate
  that the tool samples for 30 seconds after the last delivery, which removes the
  Worker's and the API's polling;
- with `--pg-container`, `--worker-pid`, and `--other-pid`, the processor use over
  the window (without the backlog, over the run and its drain);
- with `--worker-metrics <url>`, the Worker's own count of sends in flight, read
  from its `/metrics` once a second, and its mean send time;
- the database sessions waiting on a lock, sampled once a second;
- the window's start and end in the database's clock, for the phase report.

PowerShell, with the API and Worker of the commands above, the Worker first
started with `--Webhooks:DeliveryEnabled false`:

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
(Get-NetTCPConnection -LocalPort 8081 -State Listen).OwningProcess | Set-Content worker.pid
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 16 --cases 1700 --park-at manager --no-browse --webhooks 1 --webhook-backlog --stub 5099 --database $db --pg-container flowbit-load-pg --worker-pid-file worker.pid --worker-metrics http://127.0.0.1:8081
```

Bash:

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
ss -ltnp 'sport = :8081' | grep -o 'pid=[0-9]*' | head -1 | cut -d= -f2 > worker.pid
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 16 --cases 1700 --park-at manager --no-browse --webhooks 1 --webhook-backlog --stub 5099 --database "$db" --pg-container flowbit-load-pg --worker-pid-file worker.pid --worker-metrics http://127.0.0.1:8081
```

When `Backlog ready` appears, stop the Worker and start it again with
`--Webhooks:DeliveryEnabled true`. The restarted Worker has a new process id, so
`--worker-pid` would name the old one: give `--worker-pid-file <path>` instead and
write the running Worker's id into that file before the first delivery, for
example `(Get-NetTCPConnection -LocalPort 8081 -State Listen).OwningProcess |
Set-Content worker.pid` in PowerShell or `ss -ltnp 'sport = :8081' | grep -o
'pid=[0-9]*' | cut -d= -f2 > worker.pid` in Bash; the tool reads the file at each
reading. A parked purchase request makes three events, so 1,700 cases give each
subscription about 5,000 deliveries.

`sql/webhook-delivery-phases.sql` then says where the time of a delivery went,
for each subscription and overall, from the attempts that began in the window:
the time from the lease to the send intent (the key query and the prepare-send
transaction), the HTTP time, the time from the send intent to finalize less the
HTTP time, and how full the send slots were. It only reads. `CompletedAt` is the
start of finalize, so the report holds none of finalize's own time and shows the
slots emptier than they were; the mean time of the finalize statements is in
`sql/top-statements.sql`, and `--ping <n> --database <conn>` times `n` round
trips of `SELECT 1` from the machine the tool runs on, which is what a statement
costs before PostgreSQL does any work. Pass the window from the backlog report and
the Worker's `Webhooks:MaxConcurrentSends`:

```powershell
Get-Content ./Flowbit/tools/LifecycleLoadTest/sql/webhook-delivery-phases.sql | docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load -v from=2026-11-28T10:00:00.000Z -v to=2026-11-28T10:05:00.000Z -v sends=16
```

```bash
docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load -v from=2026-11-28T10:00:00.000Z -v to=2026-11-28T10:05:00.000Z -v sends=16 < Flowbit/tools/LifecycleLoadTest/sql/webhook-delivery-phases.sql
```

## Multi-instance commits

`--mi-commit <n>` measures the two large commits of one multi-instance user task
with `n` children (at most 1,000, the default `Workflow.MultiInstance.MaxInstances`),
and exits. The tool creates and publishes a family of its own: a start with a
number `count`, a parallel multi-instance task with cardinality `count` and no
roles, a completing flow, a flow that stops the round (`cancelRemainingInstances`),
the engine-only default, and end events. The start request commits the fan-out:
`instance.started` and `n` `task.created` events. The stop request on the
multi-instance execution's flow route commits `n` `task.cancelled` events and
`instance.completed`.

Lifecycle capture is on, and the tool creates as many subscriptions as the largest
setting of `--mi-subscriptions` (default `0,1,100`), all paused, and resumes as many
as each setting needs. After each change it analyzes `webhook_subscriptions` and
`webhook_subscription_revisions`: until autovacuum does, the planner still sees the
earlier states, and with 100 subscriptions the capture triggers' subscription
lookup can then cost 18 times as much
([INT-02](../../../docs/enhancements/int-02-webhook-verification-follow-ups.md#performance-package-a-2026-11-27)).
The settings are taken in turn, `--mi-warmups` times
(default 2) and then `--mi-repeats` times (default 10), so drift spreads over all
of them. No Worker may run: only the commits are measured. For each setting and
commit the report gives the median and the longest request time, the events, the
bytes of their bodies, the growth of `lifecycle_events` with its indexes, and the
write-ahead log written in the commit's time. With `--mi-fanout` the tool adds one
repetition at the largest setting and waits, up to 30 minutes, for a Worker whose
delivery is off to fan out its events; start that Worker after the measured
repetitions. It needs `--database` and `--stub` (its subscriptions point at the
stub, which receives nothing). At the end it archives its subscriptions and turns
capture off again if it was off. Use a disposable database and drop it afterwards.

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_mi;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --mi-commit 1000 --stub 5099 --database $db
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --mi-commit 100 --stub 5099 --database $db
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --mi-commit 1000 --mi-subscriptions 100 --mi-warmups 0 --mi-repeats 1 --mi-fanout --stub 5099 --database $db
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_mi;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --mi-commit 1000 --stub 5099 --database "$db"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --mi-commit 100 --stub 5099 --database "$db"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --mi-commit 1000 --mi-subscriptions 100 --mi-warmups 0 --mi-repeats 1 --mi-fanout --stub 5099 --database "$db"
```

## A receiver for key-recovery rehearsals

`--stub-only` runs the stub alone until Ctrl+C. Each `--stub-secret
<index>=<secret>` gives the receiver `/hooks/<index>` a secret to verify with;
repeat it for one index to hold a rotated subscription's current and previous
secrets. Every minute the stub reports, for each receiver, its requests, distinct
`webhook-id`s, repeats, the requests none of its secrets verified, and how many
requests each secret verified. A request is valid when any of its receiver's
secrets verifies it.

```powershell
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --stub-only --stub 5099 --stub-secret 0=whsec_... --stub-secret 1=whsec_... --stub-secret 1=whsec_...
```

```bash
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --stub-only --stub 5099 --stub-secret 0=whsec_... --stub-secret 1=whsec_... --stub-secret 1=whsec_...
```

## Several API and Worker processes

Start a second API and a second Worker against the same database on other
ports, as the commands above do with `--urls http://127.0.0.1:5027` and
`--FlowbitWorker:HealthListenUrl http://127.0.0.1:8082`. Give each API
`Maximum Pool Size=30` so both fit beside the Workers in PostgreSQL's default
100 connections; two such APIs and two Workers used up to 80. Pass both API URLs
to the tool: each request goes to the next one, so every step of a case may run
on a different API than the step before.

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --api http://127.0.0.1:5017,http://127.0.0.1:5027 --duration 180 --users 8 --timer-users 120 --signal-users 4 --database $db
Get-Content ./Flowbit/tools/LifecycleLoadTest/sql/replica-checks.sql | docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --api http://127.0.0.1:5017,http://127.0.0.1:5027 --duration 180 --users 8 --timer-users 120 --signal-users 4 --database "$db"
docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load < Flowbit/tools/LifecycleLoadTest/sql/replica-checks.sql
```

[`sql/replica-checks.sql`](sql/replica-checks.sql) is read-only. It lists jobs
completed more than once (expect none), job attempts by Worker process, jobs
not finished, open incidents, instances by status, and the database's deadlock
count. To test a Worker failing, start both Workers with
`--FlowbitWorker:LeaseSeconds 15 --FlowbitWorker:HeartbeatSeconds 5`, stop one
during a run, and check that every case still completes. Attempts the stopped
Worker held show as `leaseLost`. With REST cases running, a call it had in flight
reaches the stub again with the same job id, because external calls are at least
once; the stub reports that job, and the tool exits with `1` for it.

## Many open tasks

`--park-at` starts purchase requests and leaves them open. `manager` stops at the
manager's review, a task assigned to one of 100 managers. `budget` also
approves, which leaves an unclaimed **Confirm Budget** task that every `Finance`
user sees, plus a hidden **Select Supplier** task waiting for assignment, so two
open tasks per request. `--probe` then times a fixed set of reads one request at
a time: inboxes, instance and task searches, node-execution searches, and the
detail and diagram history of the oldest and newest instance.

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --probe --database $db
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 16 --park-at manager --no-browse --cases 50000
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 16 --park-at budget --no-browse --cases 50000
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --probe --database $db
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --duration 180 --users 8 --database $db
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --probe --database "$db"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 16 --park-at manager --no-browse --cases 50000
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 16 --park-at budget --no-browse --cases 50000
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --probe --database "$db"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --duration 180 --users 8 --database "$db"
```

Each probe reports the rows it found (the total count where the API returns
one) and its median, p95, and slowest time over `--probe-repeat` requests.

The probes include an actor with no tasks, whose role no task has. Two options
fit the probes to a database. A copied history ends where its copied run
ended, so its last day can hold no visit: `--probe-window` names the
node-execution probe's window instead, for example
`--probe-window 2026-09-04,2026-10-01`. `--probe-only inbox,task` runs only the
probes whose names contain one of the texts. `--park-at budget-claimed` parks at
the budget check like `budget`, then has one of ten users named `lt-claimant-<n>`,
who hold the Finance role, claim each task, so the Finance probes meet pool
tasks claimed by someone else.

## Months of history

Run real purchase requests first, for as long as you can, then multiply them
with [`sql/copy-history.sql`](sql/copy-history.sql). The script copies every
completed instance of the purchase-request family `copies` times, moving each
copy's ids above every existing row and its times back by up to `days`, and
gives each copy its own business key. It checks before copying that every id
column of the tables it copies is accounted for, and afterwards that every
foreign key and reference of the copied rows points at a row of the same
instance; it stops with an error otherwise, and it refuses to run twice on one
database. Stop the API and Worker while it runs. The container needs the
`--shm-size=1g` of the commands above: Docker's default 64 MB of shared memory
makes large parallel queries fail with `53100`. `--check-copies` then reads
random originals and every copy of each through the API and compares their
detail, diagram history, and node executions, leaving out ids, times, and
business keys.

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 8 --cases 100000 --database $db
Get-Content ./Flowbit/tools/LifecycleLoadTest/sql/copy-history.sql | docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load -v copies=9 -v days=270
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --check-copies 20 --database $db
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --probe --database $db
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 8 --cases 100000 --database "$db"
docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load -v copies=9 -v days=270 < Flowbit/tools/LifecycleLoadTest/sql/copy-history.sql
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --check-copies 20 --database "$db"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --probe --database "$db"
```

Copies keep the original's JSON payloads, such as history details, so ids and
times inside them are the original's. Every copy is a completed request; add
open tasks afterwards with `--park-at`. For the statements behind a slow probe,
start PostgreSQL with `-c shared_preload_libraries=pg_stat_statements`, run
`CREATE EXTENSION pg_stat_statements` in the database, and read
[`sql/top-statements.sql`](sql/top-statements.sql) after a run. It lists the
total, every kind of statement with its calls and time, connection resets
included, and the costliest statements; prepared savepoint statements are not
among them.
`--print-token` prints an administrator's token for direct API calls, such as
starting a [retention](../../../docs/deployment.md#retention-and-backup) run.

## Retention beside the load

To measure how fast [retention](../../../docs/deployment.md#how-retention-keeps-up)
removes a backlog, and what it costs running work, set a period for the history
categories on a database with months of history, start a run, and read its
progress with [`sql/retention-progress.sql`](sql/retention-progress.sql): each
instance history table's position, how many finished instances lie behind it,
the revisit queue, and the current run's deleted rows and work time. Run the
purchase load beside it, alternating runs with the period set and with
**Keep forever**, and read the autovacuum runs of `node_executions` from
`pg_stat_user_tables`. Setting a policy through the API needs a settings
administrator; `--print-token` prints a token that holds `admin`.

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
$token = dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --print-token
foreach ($category in 'workflowHistory', 'variableHistory', 'nodeActivity', 'administrativeAudits') {
    $policy = (Invoke-RestMethod http://127.0.0.1:5017/api/retention -Headers @{ Authorization = "Bearer $token" }).policies | Where-Object category -eq $category
    Invoke-RestMethod -Method Put "http://127.0.0.1:5017/api/retention/policies/$category" -Headers @{ Authorization = "Bearer $token" } -ContentType 'application/json' -Body (@{ retentionDays = 240; expectedRevision = $policy.revision } | ConvertTo-Json)
}
Invoke-RestMethod -Method Post http://127.0.0.1:5017/api/retention/runs -Headers @{ Authorization = "Bearer $token" }
Get-Content ./Flowbit/tools/LifecycleLoadTest/sql/retention-progress.sql | docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 8 --duration 1800 --database $db
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
token=$(dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --print-token)
for category in workflowHistory variableHistory nodeActivity administrativeAudits; do
  revision=$(curl -s -H "Authorization: Bearer $token" http://127.0.0.1:5017/api/retention | jq ".policies[] | select(.category == \"$category\") | .revision")
  curl -s -X PUT -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
    -d "{\"retentionDays\":240,\"expectedRevision\":$revision}" "http://127.0.0.1:5017/api/retention/policies/$category"
done
curl -s -X POST -H "Authorization: Bearer $token" http://127.0.0.1:5017/api/retention/runs
docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load < Flowbit/tools/LifecycleLoadTest/sql/retention-progress.sql
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 8 --duration 1800 --database "$db"
```

A first period on months of history leaves hours of work: retention reads at
most `RetentionBatchSize` rows a batch and waits at least a second between
batches. Each run gives every category a turn of 30 seconds of database work and
starts the next run at once while a category has more to do.

## Large broadcasts

Start PostgreSQL with `-c shared_preload_libraries=pg_stat_statements` after the
image name in `docker run`, and run `CREATE EXTENSION pg_stat_statements` in the
database once, if you want the statements per delivery. The commands below throw
to 10,000 waits in one version, then in four versions, and then during purchase
requests. Between runs, change `Signals.MaxDeliveryJobsPerDefinition` on the
**Engine settings** page to compare one job with several: the throw reads it, so
a broadcast already delivering keeps its jobs. Each run starts 10,000 new claims
in a new family, which takes a few minutes before the throw.

```powershell
$db = 'Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
$worker = (Get-NetTCPConnection -LocalPort 8081 -State Listen).OwningProcess
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --broadcast 10000 --database $db --pg-container flowbit-load-pg --worker-pid $worker
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --broadcast 10000 --broadcast-versions 4 --database $db --pg-container flowbit-load-pg --worker-pid $worker
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 8 --duration 300 --broadcast 10000 --database $db --pg-container flowbit-load-pg --worker-pid $worker
```

```bash
db='Host=127.0.0.1;Port=55447;Database=flowbit_load;Username=flowbit;Password=load-test-only'
worker=$(ss -ltnp 'sport = :8081' | grep -o 'pid=[0-9]*' | head -1 | cut -d= -f2)
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --broadcast 10000 --database "$db" --pg-container flowbit-load-pg --worker-pid "$worker"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 0 --broadcast 10000 --broadcast-versions 4 --database "$db" --pg-container flowbit-load-pg --worker-pid "$worker"
dotnet run -c Release --project ./Flowbit/tools/LifecycleLoadTest -- --users 8 --duration 300 --broadcast 10000 --database "$db" --pg-container flowbit-load-pg --worker-pid "$worker"
```

On Docker Desktop for Windows, also pass `--other-pid` with the ids of
`(Get-Process com.docker.backend).Id -join ','`: the network backend that carries
every statement between the Worker and the container uses a processor share of
its own, which otherwise appears under "the rest". Read the result as
[Reading the result](#reading-the-result) describes: a gain from more jobs counts
only while the run with one job left a processor idle, because a machine that one
job already keeps busy cannot deliver faster with more.

## Options

```text
--setup                Import and publish the eight example definitions that are missing, then exit
--examples <dir>       Example catalog folder for --setup (default: examples)
--users <n>            Purchase-request virtual users (default: 16; 0 runs none)
--timer-users <n>      Timer-case virtual users (default: 0)
--signal-users <n>     Signal-case virtual users (default: 0)
--rest-users <n>       REST-case virtual users (default: 0); needs --stub
--broadcast <n>        Start n claims waiting for one signal, then throw it once (default: 0)
--broadcast-versions <k> Publish the claims' family in k versions, one delivery job set each (default: 1)
--broadcast-users <n>  Concurrent starts while the claims are set up (default: 16)
--pg-container <name>  PostgreSQL's Docker container, for its processor use during the broadcast or
                       the webhook delivery
--worker-pid <pid[,pid]> Worker process ids, for their processor use during the broadcast or delivery
--worker-pid-file <path> A file holding the Worker process ids, read at each reading, for a Worker
                       restarted during the run
--other-pid <pid[,pid]> Other processes to measure the same way, such as Docker Desktop's network backend
--cases <n>            Cases of each kind to run (default: 500 when no --duration)
--duration <seconds>   Stop starting new cases after this time; started cases finish
--poll-ms <n>          Inbox polling interval while waiting for the Worker (default: 1000)
--ramp <seconds>       Spread each kind's users' first case over this time (default: 10)
--board-share <0-1>    Share of purchase requests that go to the board vote (default: 0.2)
--no-browse            Skip the purchase inbox page before each action and the final detail read
--park-at <step>       Leave purchase requests open: 'manager' stops at the manager's review,
                       assigned to one of 100 managers; 'budget' also approves, leaving an
                       unclaimed task in the Finance pool; 'budget-claimed' then has one of
                       ten other Finance users claim it
--starts-only          The same as --park-at manager
--rest-mix <mix>       both (default), sync, or job
--rest-fail-share <0-1> Share of REST jobs whose first call gets a 503 and retries (default: 0)
--stub <port>          Answer the REST examples' calls and webhooks on http://127.0.0.1:<port>;
                       give the API and Worker WorkflowContext:Config:exampleApiBaseUrl with it
--stub-delay-ms <n>    How long the stub waits before it answers (default: 100)
--stub-only            Only run the stub, reporting each minute, until Ctrl+C
--stub-secret <i=s>    With --stub-only, a secret the receiver /hooks/<i> verifies with; repeat it,
                       also for one receiver, and the report says which secret verified each request
--webhooks <n>         Create n webhook subscriptions to the stub (at most 100), turn lifecycle
                       capture on, and afterwards archive them and restore capture
--webhook-events <a,b> Subscribe to these event types only (default: every subscribable type)
--webhook-concurrency <n> The subscriptions' concurrency, 1 to 16 (default: the server's, 4)
--webhook-wait <s>     After the run, wait up to this long for deliveries to drain (default: 600; 0 skips)
--webhook-backlog      Build the backlog first: run the cases against a Worker whose delivery is off,
                       wait until fanout has created every delivery, then wait while the Worker is
                       restarted with delivery on, and report the delivery window alone; needs --database
--worker-metrics <url[,url]> Worker /metrics addresses: read once a second while webhook deliveries
                       arrive, and before and after every run for the Workers' lease rounds
--worker-slots <n>     The slots of all Workers together (default: 8), for the share of queue
                       samples in which every slot ran a job; needs --database
--mi-commit <n>        Only measure the commits of an n-child multi-instance task (at most 1,000), with
                       no Worker running, and exit; needs --database and --stub
--mi-subscriptions <a,b> Active subscriptions for each setting of --mi-commit (default: 0,1,100)
--mi-repeats <n>       Measured repetitions of each setting (default: 10)
--mi-warmups <n>       Repetitions of each setting before those (default: 2)
--mi-fanout            After --mi-commit, one more repetition at the largest setting, timed until a
                       Worker whose delivery is off has fanned out its events
--ping <n>             Only time n round trips of SELECT 1 to --database on one connection, and exit
--probe                Only time a fixed set of reads, one at a time, and exit
--probe-repeat <n>     Timed repeats of each probe (default: 30)
--probe-window <a,b>   The completed-visit window of the node-execution probe, as two ISO 8601
                       times (default: the last day)
--probe-only <a,b>     Only the probes whose names contain one of these texts
--check-copies <n>     After sql/copy-history.sql, compare n random copies with their originals
                       through the API, and exit; needs --database
--print-token          Print an administrator's token for this API and exit
--database <conn>      Npgsql connection string; reports growth, transactions, deadlocks,
                       lock waits, and Worker jobs
--api <url[,url]>      API base URL, or several to rotate requests across (default: http://127.0.0.1:5017)
--jwt-key <key>        DevelopmentToken signing key (default: the API's Development key)
--issuer <issuer>      Token issuer (default: workflow-engine-dev)
--audience <audience>  Token audience (default: workflow-engine-api)
-h, --help             Show this help
```

Against the [Docker Compose stack](../../../docs/deployment.md#local-docker-compose-stack),
pass its API address and token settings: `--api http://127.0.0.1:15017
--issuer flowbit-local --audience flowbit-api --jwt-key <FLOWBIT_JWT_KEY>`. Its
database is your development data, so prefer the disposable database above.
