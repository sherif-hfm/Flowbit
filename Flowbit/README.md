# Flowbit

.NET 10 workflow runtime for definitions authored in the standalone editor or the shared editor mounted inline in Flowbit.Ui. The canonical template, scoped CSS, and `FlowbitEditor.mount` factory live in `src/Flowbit.Ui/wwwroot/editor/`; the repository-root `flowbit-editor.html` is a compatibility launcher. The standalone bootstrap and Blazor adapter each mount that implementation; the adapter's `createViewer` also mounts it read-only (`mode: "viewer"`) for the instance-detail diagram. The adapter disposes its event handlers and observers on navigation. Blazor owns API calls and saved-version metadata. See [visual authoring](../docs/ui-guide.md#design-workflows-in-the-ui) for version saves and permissions.

Start with the [developer documentation](../docs/index.md) for HTTP onboarding, the complete API reference, BPMN support, and deployment. This README retains the detailed runtime implementation reference.

## Automatic multi-instance activities

A `serviceTask`, `scriptTask`, or `callActivity` with `multiInstance` is an automatic
body: one parent token runs one durable item per element of a frozen collection and
publishes one index-ordered result. Authoring is in the
[node reference](../docs/node-reference.md#automatic-multi-instance-properties),
semantics in [BPMN support](../docs/bpmn-support.md#multi-instance-service-script-and-call-activities),
integration in the [developer guide](../docs/developer-guide.md#process-a-collection-with-automatic-multi-instance),
and rollout in [deployment](../docs/deployment.md#automatic-multi-instance-activities).
Every host publishes and runs bodies; publication is gated only by
`WorkflowDurableProcessing:PublicationEnabled`, like other durable definitions.
[TASK-05A](../docs/enhancements/task-05a-multi-instance-core.md) supplies common
body/item persistence and publication operations, and the REST service
([TASK-05B](../docs/enhancements/task-05b-multi-instance-service-activities.md)),
script ([TASK-05C](../docs/enhancements/task-05c-multi-instance-script-activities.md)),
and call ([TASK-05D](../docs/enhancements/task-05d-multi-instance-call-activities.md))
adapters run the items. A body never runs as one ordinary activity: service and script
bodies enter through their `asyncBefore` job and call bodies through a
`multiInstanceStart` job. The service and script adapters share one item protocol
(`WorkflowEngineService.AutomaticMultiInstanceItems.cs`): stage, run the activity
with no lock held, save the candidate, then publish it, each in its own transaction.
A REST item maps its response in memory and saves only the candidate, so a recovered
item never sends its request again once that candidate is saved.
Every automatic size limit counts `JsonbText.ByteCount`, the text PostgreSQL prints
for the stored `jsonb`, which is what the size check constraints measure.

`AutomaticMultiInstanceCoordinator` retains collection, instance inputs and
FlowInfo once per body. Items retain staged shared/environment inputs and output
versions, then rebuild local defaults for each execution attempt. Accepted
candidates commit before publication and survive retries and job retention.
Only explicit output-version-conflict recovery refreshes publication fences.

`AutomaticMultiInstanceItemFence` accepts either a service/script item lease or
a call invocation with its parent `callStart`/child `callResume` lease. Common
operations recheck parent activation, body, item, invocation, message ownership
and live lease; they never lock the child instance. Calls use the fixed
`callActivity` actor without caller claims or `sys.jobId`/`sys.jobAttempt`.

The call adapter (`WorkflowEngineService.AutomaticMultiInstanceCalls.cs`) enters a
body through a `multiInstanceStart` job, never inside the routing transaction. That
job locks the target family before the parent, checks the call depth, and resolves
and checks the family's published default once: a nonempty body keeps that pin for
every item and retry, an empty body completes with `[]` without one, and a nonempty
body without a usable target fails before any body row exists. The dispatch job
admits items within the body's window and the root's open-call limit, giving each a
reserved invocation and a `callStart`; a full root holds items pending, and the
dispatch keeps retrying with backoff while the root holds back any part of the window.
Only a body with nothing in flight at the longest backoff opens `call_capacity_exceeded`.
Each `callStart` stages the item in a parent-only transaction (shared inputs, output
fences, mapped inputs, and the context values its local-output defaults and validations
reference), then, under the family lock, starts the pinned version with those inputs.
Items never read their body's aggregate, so validation refuses it as an input source. The child's `callResume` saves the mapped result as the item's
candidate, then publishes it, settles the invocation, and acknowledges the message
together. Retrying a `callResume` output conflict refreshes its publication fences
without starting the child again or locking it.

Adapters hand a result that retrying cannot change, such as one over the body's
result limit, to `RefuseItemResultAsync`: siblings stop, nothing is published, and
the body takes its catch-all error boundary or faults with `multiInstanceFailed`.
A call child that faults or is cancelled on its own takes the catch-all at once, or
faults the parent the same way. An open incident on an item's own job, a call item's
`callStart`, or its `callResume`, pauses admission until it is retried. Settlement
clears staged inputs and candidates.

Item visits retain incoming-flow and completion audit evidence. Shared writes
reference the retained visit; audit pruning does not erase durable item state.
Progress correlates execution positions to the exact activation and batch-loads
current control incidents separately from item counts. See the
[schema reference](../docs/database-schema.md#automatic-multi-instance-storage)
and [recovery contract](../docs/deployment.md#automatic-multi-instance-activities).

## Projects

Authentication supports provider-managed OpenID Connect or [Local database-backed users](../docs/local-authentication.md). Local mode signs HS256 tokens with exact-case `Username` identity, accepts trusted external tokens without a directory lookup, and persists account/attribute/hashed-refresh state in the `flowbit` schema. `LocalIdentityService` owns account validation and session behavior behind `ILocalIdentityRepository`; the API owns signing and the UI owns per-browser protected session storage. Directory writes/refresh rotation use an independent transaction advisory lock; they do not change workflow actor storage or locking. Apply the additive migration before enabling Local mode. DevelopmentToken remains development-only.

- `src/Flowbit.Api` - ASP.NET Core Web API, endpoints and composition root.
- `src/Flowbit.Service` - engine logic, service interfaces, repository ports.
- `src/Flowbit.Infrastructure` - EF Core, PostgreSQL, migrations, repositories.
- `src/Flowbit.Shared` - DTOs and C# workflow definition model.
- `src/Flowbit.Ui` - Blazor Server UI that calls the API. Display sections
  live in shared child components so pages keep their own coordination: the
  instance detail sections under `Components/Shared/InstanceDetails/` (with
  the pure `InstanceDetailFormatting` helper) and the administrative batch
  audit/items/history sections under
  `Components/Shared/AdministrativeBatches/` (with
  `AdministrativeBatchFormatting`; the history child reports a clicked batch
  through a typed `EventCallback<long> OnOpenBatch`). These children are
  display-only and inject no API client, identity, timers, or request
  lifecycle; pages keep fetching, filters, pagination, mutations, identity
  checks, polling, and disposal. `Components/Shared/InstanceDiagram.razor`
  additionally owns the lifecycle of the editor's read-only viewer and
  injects only `IJSRuntime`; the pure `InstanceDiagramOverlay` derives its
  node markers from instance detail.
- `src/Flowbit.Worker` - durable PostgreSQL job/timer dispatcher, lease
  heartbeats, timer-start reconciliation, metrics, and retention cleanup.
- `tests/Flowbit.Tests` - xUnit definition/editor tests plus an in-process
  API host backed by an isolated PostgreSQL Testcontainer.
- `tests/Flowbit.BrowserTests` - standalone Chromium smoke suite (outside both
  solution files) that runs the real copied editor and the real published
  API/UI over localhost; see its [README](tests/Flowbit.BrowserTests/README.md).
- `tools/*` - the existing definition verifier, live API regression runner, and
  instance load runner.

### AI authoring ownership

The hosted editor's optional assistant calls authenticated, non-persisting authoring operations.
One model agent controls authoring, the approach measured in the Flowbit AI Lab v3 experiments:

- **`WorkflowAiAgent`** owns the three-line instructions, their fingerprint, and the Microsoft Agent Framework 1.23.0
  `ChatClientAgent`. Its pipeline, outermost first: Microsoft.Extensions.AI function invocation, the checkpoint layer,
  per-call history persistence, compact tool results, then the provider client.
- **`WorkflowAiWorkspace`** owns the six file tools over an in-memory workspace:
  - `WorkflowAiDocs`: the six guides and canonical examples, taken from the verified `IAuthoringKnowledge` package;
  - the agent's `workflow.json` and `open-questions.md`.
- **`WorkflowAiWorkflowCheck`** is the one check behind `validate_workflow`, `validate_item` and the end-of-turn gate:
  - every structural problem through `WorkflowAuthoringJson.Inspect`;
  - credential placeholders;
  - Flowbit's first definition error, located by `WorkflowAiDiagnostics`;
  - one error per newly unreachable node, following sequence flows, boundary attachments, and links.
- **`WorkflowAiConversation`** runs one turn, with the limits in `WorkflowAiOptions`:
  - message composition and the diagram-sync rule;
  - the agent run and at most `MaxNudges` validation follow-ups;
  - paused outcomes;
  - the proposal: restore credentials, lay out, and validate again through the service's authored/normalized/readiness check.
- **`WorkflowAiCheckpointingChatClient`** snapshots the stored session plus the not-yet-stored input at the start of every
  model call. **`WorkflowAiConversationState`** encodes that untrusted state and checks it when it returns. The state is
  bound to the configured model's id, provider model name, endpoint and reasoning effort, not to its key.
- **`AiModelSettingsService`** keeps the administrator-managed models as one JSON array in engine setting
  `AiAuthoring.Models` (`AiModelSettingRules` owns the field and endpoint rules). It serves the write-only `/api/ai-models`
  routes and, as `IAiModelStore`, resolves a turn's `modelId` to a server-only `AiModelConnection` with the key.
  `EngineSettingsService` hides that row and refuses generic writes to it.
- **Infrastructure** supplies `OpenAiCompatibleChatClientFactory`, which builds each run's client from the connection:
  - the OpenAI .NET SDK with no retries, no redirects, and a network timeout as long as the run;
  - compatible reasoning replay, such as GLM's;
  - `WorkflowAiCaptureHandler`, which refuses requests beyond the run's cap before sending them, records usage, and stops
    the run on provider errors or a truncated response.

`IAuthoringKnowledge` loads and verifies the exact portable package produced by `tools/AuthoringExport`. The download is the
same deterministic archive, and the agent reads its guides and examples on demand. PDF extraction is local and bounded
(PdfPig plus Poppler/Tesseract).

`WorkflowDefinitionReadinessChecker` shares catalog, service durability, lock-order, and publication checks with
`WorkflowDefinitionService`; existing lifecycle operations retain their check order. Read-only authoring never persists
definitions, warms definition caches, calls generated REST endpoints, or executes generated JavaScript. The UI owns
the selected model, proposals and the conversation state; it never receives provider keys. The editor owns atomic
application, undo, identity preservation, and snapshot guards.

The streamed HTTP adapter emits versioned NDJSON progress, a checkpoint with the conversation state at the start of every
model call, and one terminal outcome; the buffered route uses the same conversation. The state is untrusted and lives only
in the open Blazor Server circuit. It holds credential placeholders, never values, and never the provider key. API replicas
need no shared session store, and a lost UI circuit loses the conversation. No database migration is needed: the model
list reuses the engine-settings table. See [AI authoring](../docs/ai-authoring.md),
[HTTP contracts](../docs/api-guide.md#ai-authoring-and-read-only-validation), [AI models](../docs/api-guide.md#ai-models),
[OCR deployment](../docs/deployment.md#ai-authoring-and-local-ocr), and the [AI model catalog](../docs/deployment.md#ai-model-catalog).

The UI uses a dedicated authoring HTTP client whose deadline covers the maximum configurable one-hour server run; normal
API requests keep their existing timeout. `Flowbit.Ai.Authoring` spans and metrics contain only safe metadata. The
replaced command-loop engine (`current`/`optimized` variants, typed draft edits, requirements review and parallel
analysis) was removed when this engine was introduced. Historical results remain in the
[evaluation report](tools/AuthoringEval/RESULTS.md).

### Instance query ownership

Instance list and advanced-search orchestration lives in
`WorkflowInstanceQueryService` (`IWorkflowInstanceQueryService`), a focused
scoped read service over the narrow `IWorkflowInstanceQueryRepository` port.
It parses list/search input (sharing the internal `WorkflowQueryInputParser`
and `RuntimeProjectionMapper` helpers with the engine's inbox and response
paths), resolves the dynamic `WorkflowInstances.RequiredRole` authorization,
delegates membership/count/ordering/paging to the repository, and enriches the
selected page with job summaries, variables, and shared-binding metadata. The
`GET /api/instances` and `POST /api/instances/search` handlers inject it
directly. The engine has no instance list/search methods or query-service dependency.
The scoped `WorkflowRuntimeRepository` implements both the full runtime port and
the query port as one instance per scope, so the engine and the query service
share the same DbContext and per-scope bookkeeping.

### Instance projection ownership

Instance detail assembly and execution-position projection live in
`WorkflowInstanceProjectionService` (`IWorkflowInstanceProjectionService`), a
scoped read-only service over the full runtime and definition repository
ports. It owns detail loading, variable/history DTO assembly, execution
projection (`BuildExecutionAsync`), grouped multi-instance progress reads, and
version-change/variable-update audit loading. It returns the public
`InstanceExecutionProjection` model (execution positions, multi-instance
progress, gateway executions, complex gateway states, completion) and shares
the scoped `WorkflowRuntimeRepository` instance with the engine, so projection
reads see flushed state inside an ambient transaction and create no rows.
`GET /api/instances/{id}` injects the projection interface directly, retaining
actor validation before reads and the existing authenticated deployment-level
read scope. The engine keeps its projection dependency for full-detail command
responses, slim acknowledgements, and progress reads at their existing
save/commit positions. It retains routing, authorization, capability evaluation,
and settings caching.
Task capability assembly stays in the engine; the pure response mappings
(runtime workflow cloning/redaction, fault info, work summaries, multi-instance
progress, version-change audit/summary/direction) live in the shared
internal `RuntimeProjectionMapper`.

Stage 8 removes three C# compatibility members from `IWorkflowEngineService`
and `WorkflowEngineService` (40 → 37 methods). In-process callers must migrate:

| Former engine call | Focused service call |
| --- | --- |
| `ListInstancesAsync(...)` | `IWorkflowInstanceQueryService.ListInstancesAsync(...)` |
| `SearchInstancesAsync(actor, request, ct)` | `IWorkflowInstanceQueryService.SearchInstancesAsync(actor, request, ct)` |
| `GetInstanceAsync(id, ct)` | `IWorkflowInstanceProjectionService.GetDetailAsync(id, ct)` |

Direct constructor callers must remove the `instanceQueries` argument after
`logger`, keeping `projections` and all remaining arguments in place. Rebuild
in-process consumers together; there is no compatibility constructor or facade.
HTTP routes, DTOs, authorization, workflow JSON, and persisted data are unchanged.

### Waiting-task role-management ownership

Waiting-task role-policy reads and replacements live in
`UserTaskRoleManagementService` (`IUserTaskRoleManagementService`), a scoped
service over `IWorkflowDefinitionRepository`, `IWorkflowRuntimeRepository`, and
`IUnitOfWork`. It owns permission checking, waiting-scope loading, replacement
validation, policy comparison, DTO mapping, audit assembly, and the mutation
transaction. `GET`/`POST /api/user-tasks/{taskId}/roles` and
`GET`/`POST /api/multi-instance-executions/{executionId}/roles` inject it
directly. The engine has no role-management methods and does not depend on the
new service.

Reads remain unlocked lookups. Mutations keep the existing lock hierarchy
(instance → gateway state/branches → token → MI → tasks), call
`ReplaceUserTaskRolePolicyAsync` inside the still-uncommitted service
transaction (that repository method flushes to obtain the replacement ID),
append one `taskRolesChanged` history row, touch the instance, then
`SaveChangesAsync` and commit. An exception before commit rolls back the
internal flush; uncommitted disposal still clears EF tracking. Dynamic role
capture and management-list status parsing stay with their previous owners.

Stage 9 removes four C# members from `IWorkflowEngineService` and
`WorkflowEngineService` (37 → 33 methods). In-process callers must migrate:

| Former engine call | Focused service call |
| --- | --- |
| `GetUserTaskRolesAsync(taskId, actor, ct)` | `IUserTaskRoleManagementService.GetUserTaskRolesAsync(taskId, actor, ct)` |
| `GetMultiInstanceRolesAsync(executionId, actor, ct)` | `IUserTaskRoleManagementService.GetMultiInstanceRolesAsync(executionId, actor, ct)` |
| `ChangeUserTaskRolesAsync(taskId, request, actor, ct)` | `IUserTaskRoleManagementService.ChangeUserTaskRolesAsync(taskId, request, actor, ct)` |
| `ChangeMultiInstanceRolesAsync(executionId, request, actor, ct)` | `IUserTaskRoleManagementService.ChangeMultiInstanceRolesAsync(executionId, request, actor, ct)` |

Consumers of other engine methods can inject both interfaces. Direct engine
construction is unchanged. HTTP routes, DTOs, authorization, workflow JSON, and
persisted data are unchanged.


The repository's private SQL helpers live in partial class files beside the
main implementation. `WorkflowRuntimeRepository.QuerySql.cs` owns
`AppendTaskOwnershipFilter`, the shared management/distribution owner and
ownership predicates (bound trimmed case-insensitive owner match against
`COALESCE(Assignee, ClaimedBy)` plus the assigned/claimed/unassigned
definitions), and the `InboxVisibilityEvaluationCtes` constant, the identical
`evaluation_targets` / `visibility_results` text that both `ListInboxAsync`
and `ListUserTasksPageAsync` interpolate between their own `base_candidates`
and visible/eligible CTEs. `WorkflowRuntimeRepository.RolePolicies.cs` holds
the role-policy reads. Candidate projection (including each query's own
delegation and acting-for derivation), authorization, representative ranking,
count/page execution, ordering, and transaction ownership remain in each
calling method; the shared helpers bind no new parameters and add no database
round trips.

### Definition validation ownership

Authored and normalized definition validation lives in
`WorkflowDefinitionValidator` (`IWorkflowDefinitionValidator`), a scoped
validator over `IScriptEvaluator`, `ServiceTaskOptions`, and
`IConditionalEventDefinitionAnalyzer`. `ValidateAuthored` runs the request-time
metadata checks that reject data the tolerant migrator would otherwise
discard, before `WorkflowModelMigrator.Normalize`; `ValidateNormalized` runs
the full normalized rule set and ends with
`InboxVisibilityConditionCompiler.CompileAll` followed by conditional
analysis. The validator performs no database access, never normalizes, and
never persists or warms caches. `WorkflowDefinitionService` keeps the
lifecycle operations (create/new version/publish/unpublish/default/delete),
cache warming, logging, and DTO mapping. It delegates shared-catalog binding,
service-task durability, transaction lock-order proofs, and durable publication
gates to `WorkflowDefinitionReadinessChecker`, shared with read-only authoring.
Create and new-version calls run authored validation around
normalization in the validator, then their shared and publication checks.
Publication and set-default re-run conditional analysis plus the
shared/durability/lock-order/publication checks but deliberately not full
authored/normalized validation.

## Workflow examples

The categorized [workflow example catalog](../examples/README.md) contains
editor-loadable definitions for the JSON authoring contract, including gateways,
timers, scripts, service and message integrations, user-task ownership, start
keys, and multi-instance execution. Each entry documents its inputs, actor roles,
expected result, and any API, Worker, or trusted configuration prerequisites.

## Storage

Every pool built from `ConnectionStrings:Flowbit` (the runtime's, retention's, and
the webhook queue's) goes through `FlowbitConnectionDefaults.Apply` in
`AddInfrastructure`, which adds automatic statement preparation
(`Max Auto Prepare=200`, `Auto Prepare Min Usages=2`) and `-c jit=off` unless the
connection string sets them. Build a new pool from that same string so it gets them
too. The node-execution search runs through `CustomPlanScope`, which runs it in a
transaction with `SET LOCAL plan_cache_mode = force_custom_plan`, because its generic
plan was much slower on a large database. The inbox does not: every task action reads
it, and replanning it cost throughput. Keep any setting Flowbit makes transaction-scoped
like that one, so a transaction-mode connection pooler stays safe. See
[database connections](../docs/deployment.md#database-connections) for the
measurements, connection poolers, and migrations applied while a host runs.

`AppDbContext` turns Entity Framework's automatic savepoints off (PERF-01 phase 5),
so a save inside a transaction sends only its own statements, where it used to add a
`SAVEPOINT` before and a `RELEASE` after. A save that fails therefore fails its
transaction, which rolls back as it did before, because nothing went on after a failed
save. The three saves that read the existing row after a duplicate insert, in the same
transaction, keep a savepoint through `SaveWithSavepointAsync`: a job for a timer or
conditional-boundary occurrence, a timer subscription, and conditional-boundary
subscriptions. Without the savepoint, an update of a row that its transaction had
locked also runs under the transaction's own id; inside one, the replaced version kept
a multixact, whose index entries PostgreSQL never marks dead during a scan.

An API request holds one connection from the runtime pool while its handler runs
(`ScopeConnectionFilter`, `IScopeConnection`), from its first statement, so its later
statements, transactions, and snapshot reads share it, and gives it back before its
response is written; a request that never reaches the database takes none. A request
therefore never takes a second runtime connection while it holds one: code a request
reaches reads through the context's connection. The AI assistant's turns and document
extraction take connections only as they need them, and so does a Worker job: most
kinds of job take one as they are, and holding one for the others was measured and
gave no gain. See
[database connections](../docs/deployment.md#database-connections) for sizing the pool.

The engine leaves out a statement that has nothing to do. `DefinitionRuntimeFacts`,
cached for each immutable definition, records what the definition can never need:

| Left out | When |
| --- | --- |
| The reads after routing for claim inheritance: the instance's history, its active tasks, and each task's token | No user task inherits its claim. |
| The read of the active tasks, and of each task's token, for assignment inheritance | No user task inherits its assignee. |
| The read of the active tokens for multi-instance user tasks to initialize | No user task is multi-instance. |
| The read of the active tokens for inclusive merges to release | No inclusive gateway merges. |
| The inbox-visibility statement of a task action or read | The task row has no visibility condition, for which the statement answers true. |
| The cancellation of timer subscriptions and timer jobs when a token leaves a node | The node is no timer event and hosts no timer boundary. |
| The cancellation of conditional-boundary subscriptions when a token leaves a node | The definition has no conditional boundary. |
| The cancellation of signal subscriptions when a token leaves a node | The definition has no signal catch or boundary. |

The three cancellations rely on stored rows: a token owns a subscription only for the
node it rests on, and a version change is refused while the boundary of an open
subscription is missing or changed, so a definition's facts always cover the
subscriptions of its instances. Instance cancellation, a cancelled gateway scope,
terminate and error end events, and a boundary that interrupts its host still send
every cancellation. `WorkflowDiagnostics:VerifySkips` is for test hosts: it runs each
statement after all and fails the request or job when the statement would have had work.

### Reads at scale

PERF-01 phase 2 made the inbox, task management, and the node-execution search cost
what they return rather than all open work or all history:

- **The inbox** (`ListInboxAsync`) is one statement that returns the total and the
  page. Its first stage, `task_candidates`, selects through indexes every active task
  the actor could see: assigned to the actor (`IX_user_tasks_AssigneeLower_Status_UpdatedAt_Id`),
  unassigned with one of the actor's roles (`IX_user_tasks_open_pool_roles`, a GIN index on
  `flowbit.lower_text_array("Roles")`), unassigned with no role
  (`IX_user_tasks_open_pool_no_roles`), or owned by a user who delegated to the actor
  (`IX_user_tasks_Owner_Lower_Status_UpdatedAt_Id`, through the grants in `my_delegations`).
  `base_candidates` then applies the whole `WHERE` that `BuildInboxWhere` builds, unchanged,
  to those candidates, so the candidates may be wider than the result but never narrower.
  The selections are disjoint, so `UNION ALL` needs no de-duplication; the delegated one
  leaves out what the others hold. A filter on the instance or its business key narrows
  every selection too, so the lookup each task action makes starts from that instance. The
  delegation lookup joins each delegator's newest grant (`newest_grants`) and the
  claim-bypass test reads `bypass_nodes`, both built once per call. Only executions with
  one item per actor are ranked. Any new way to own a task must add a selection to
  `task_candidates`, or the inbox will not show it. `InboxStatementComparisonTests`
  compares the statement with the two it replaced (`ReferenceTaskStatements`) over
  generated data.
- **Vacuuming the pool index.** A GIN index scan cannot mark an entry dead, as a B-tree
  scan does, so `IX_user_tasks_open_pool_roles` keeps the entry of every task that left
  its pool until a vacuum of `user_tasks` removes it, and every pool inbox reads those
  entries. The model sets the table's `autovacuum_vacuum_scale_factor` to 0.01
  (`HasStorageParameter`; migration `LowerUserTaskVacuumThreshold`, which keeps a value the
  deployment set itself), because PostgreSQL's 20% let an empty pool's inbox reach 45 ms
  on 5 million tasks. A GIN index on another table that changes often needs the same check.
- **Task management** decides the manager-role check once for each definition version
  (`manageable_definitions`) instead of once for each task. It and task distribution test a
  multi-instance item with `ut."MultiInstanceExecutionId" IS NULL OR mie."Status" = ...`,
  never `mie."Id" IS NULL`: the foreign key makes the two equal, but PostgreSQL estimated
  the second from the execution table, as almost no row, and then joined every open task to
  its instance one at a time. `TaskManagementStatementComparisonTests` compares both with
  their replaced statements.
- **The node-execution search** takes a page of at most 2,000,000 matches from the sorted
  set of all matches (`NodeExecutionQueryRepository.DefaultSortedPageThreshold`); past
  that it walks the index of the order, as before.
- **The search limit.** `SearchReadScope` runs the count and page statements of the inbox,
  task management, task distribution, the instance list, and the node-execution search
  in a transaction with `SET LOCAL statement_timeout` from `WorkflowSearch:TimeoutSeconds`
  (15 by default), and reports a cancelled statement as `WorkflowSearchTooBroadException`,
  which the API answers `400` with the code `search_too_broad`. A caller's own cancellation
  stays a cancellation. Reads that follow the page, such as its variables, stay outside.
- **The Worker's polling.** `IX_workflow_jobs_queued_due` serves the wake-up and the queue
  statistics, and the lease statement for queued jobs reads the clock once
  (`(SELECT clock_timestamp())`), so an index can bound it.

### Snapshot reads

Instance detail is about twenty statements: the instance, its variables, history, audits,
tokens, tasks, multi-instance and gateway state, calls, and signal waits. At PostgreSQL's
default isolation each statement sees what was committed when it started, so a transition
committing in between produced a response that never existed: the token already at the next
node beside the variables from before the step that moved it. Acceptance scenarios that
polled detail until a token arrived then read stale variables.

`SnapshotReads.ReadInSnapshotAsync` runs such a read in one repeatable-read transaction
(`IUnitOfWork.BeginSnapshotReadAsync`). It covers instance detail, the instance list and
search, task management and task distribution with their searches, and the node-execution
search and detail. The inbox needs none: its tasks, their instances' values, and its total
come from one statement.

- **Cost.** Npgsql sends the `BEGIN` with the first statement, so the snapshot adds one
  round trip, its `COMMIT`. A list inside it adds one more, because `SearchReadScope` sets
  its limit back for the caller's transaction. It takes no lock and writes nothing. A
  detail read measured 16.4 ms with the snapshot and 16.6 ms without (2,400 reads each
  against a local container), because the read also keeps one connection instead of
  taking one from the pool for each statement.
- **Inside a transaction.** The read shares the caller's transaction. The engine reads
  detail there only while it holds the instance's lock, so nothing commits in between.
- **After a command.** A command that returns detail (start, take flow, claim,
  reactivation, version change, an administrative action) commits first and then reads
  its response in a snapshot. If other work on the instance commits in between, such as a
  Worker job the command queued, the response shows the instance after that work.
- **Tracked state.** Ending the snapshot never clears the change tracker, which may still
  hold the entities a caller just committed. The snapshot does not read them: inside a
  mutation the runtime reads lay tracked entities over the stored rows, and in a snapshot
  that overlay (`TrackedOverlay`) is empty, because a tracked row is only as new as the
  commit that wrote it. A repository that trusts tracked rows because a transaction is
  open tests `AppDbContext.InLockingTransaction`, which is false in a snapshot.

### Waiting-task roles

User tasks and selectable, non-default outgoing flows can use `rolesVariable`
instead of nonempty literal `roles`. It names a declared process `string[]`
variable, including a shared binding. Values are captured together when the
task or multi-instance approval is created and stored in an immutable role
policy. Later variable changes, reassignment, and sequential reviewer activation
do not reevaluate them. A new task visit captures new values. Missing, null,
wrongly typed, or blank-only values reject task creation. Variable-derived and
manually supplied lists accept at most 100 entries with 300 Unicode characters
per trimmed role, deduplicated case-insensitively. Literal `roles: []` and an
explicit empty management list mean unrestricted role access; ownership and
other action conditions still apply.

Set workflow `taskRoleManagementRoles` to enable a separate management
authority. Missing or empty disables it; assignment managers and distribution
clients do not inherit it. In Flowbit.Ui, **Task management** lists active and
pending persisted work and offers **Edit roles** to authorized managers. Roles
can change while assignees and claimants remain in place. Multi-instance edits
affect its parent interrupt actions and every active/pending reviewer together;
finished reviewer policies remain historical.

Use GET/POST `/api/user-tasks/{taskId}/roles` for normal tasks or GET/POST
`/api/multi-instance-executions/{executionId}/roles` for an approval. Read the
current policy before posting `expectedRolePolicyId`, replacement `roles`, the
complete selectable `flows: [{ flowId, roles }]` list, and optional `reason`.
Identical retries succeed unchanged; a different edit with a stale policy ID
returns 409. One `taskRolesChanged` history entry records each committed edit.
These management reads bypass personal inbox conditions without granting user
actions. Management search accepts `status=active|pending|open`, defaulting to
active for existing API callers.

Inbox membership continues to use `user_tasks.Roles` in PostgreSQL before
counting/paging; returned-page action checks batch-load captured policies.
There are no inbox role-variable evaluations or per-task policy queries.
Compatible version switches preserve saved policies and manual edits. Changes
to role sources or the captured outgoing action contract block a switch with
affected open work; adding only `taskRoleManagementRoles` remains compatible.

Deploy by applying the additive role-policy migration, then upgrading every
API and Worker replica before publishing variable-role definitions or exposing
role management. The migration captures existing open work from its stored
task roles and immutable definitions without inventing historical changes.
Mixed legacy and policy-aware replicas are unsupported. See the
[example](../examples/user-tasks/05-variable-roles-and-role-management.json).

### Tables

For every table's purpose, key columns, foreign keys, and relationship
diagrams, see the [database schema reference](../docs/database-schema.md).

- All Flowbit tables, owned sequences, indexes, constraints, and EF migration
  history live in the fixed PostgreSQL `flowbit` schema.
- Workflow definitions are versioned JSONB snapshots in
  `flowbit.workflow_definitions`.
- Runtime state is normalized in `flowbit.workflow_instances`,
  `flowbit.execution_tokens`, `flowbit.user_tasks`,
  `flowbit.gateway_executions`, `flowbit.gateway_branches`,
  `flowbit.complex_gateway_states`,
  `flowbit.multi_instance_executions`, `flowbit.multi_instance_flow_counts`,
  `flowbit.node_executions`, `flowbit.instance_variables`,
  `flowbit.instance_variable_current_values`,
  `flowbit.instance_history`,
  `flowbit.sequence_flow_occurrences`, and `flowbit.sequence_flow_summaries`.
- Call activities are stored in `flowbit.call_activity_executions`,
  `flowbit.call_activity_results`, and
  `flowbit.workflow_definition_call_targets`.
- Lifecycle capture is the protected `Webhooks.CaptureEnabled` row in
  `flowbit.engine_settings`. Webhook data is stored in
  `flowbit.lifecycle_events`, `flowbit.webhook_subscriptions`,
  `flowbit.webhook_subscription_revisions`,
  `flowbit.webhook_subscription_dispatch_state`,
  `flowbit.webhook_signing_keys`, `flowbit.webhook_deliveries`,
  `flowbit.webhook_delivery_attempts`, `flowbit.webhook_management_audit`,
  and `flowbit.webhook_data_protection_keys`.
- Durable work is stored in `flowbit.workflow_jobs`,
  `flowbit.workflow_job_attempts`, `flowbit.workflow_job_snapshots`,
  `flowbit.workflow_incidents`, and `flowbit.timer_subscriptions`.
- Signal waits are stored in `flowbit.signal_subscriptions`, and thrown signals
  in `flowbit.signal_broadcasts`, `flowbit.signal_deliveries`, and
  `flowbit.signal_broadcast_jobs`; see [Signal events](#signal-events).
- The deployment-wide shared-variable catalog, current values, immutable
  revisions, request ledger, and API clients and
  secrets are stored in the `flowbit.shared_variable_*` tables. Definition
  bindings are in `flowbit.workflow_definition_shared_variable_bindings`. The
  former dependency, wake, delivery, and wake-incident tables were removed by
  the guarded hard-cut migration described under
  [Shared variables](#shared-variables). Catalog rows use `Revision` for API
  compare-and-swap; `ValueRevision` changes only when the effective value
  changes and is the precise durable-job output fence.
- Runtime mutations use one lock order: instance, active gateway
  executions/states/branches, active tokens, active multi-instance executions,
  then active/pending user tasks; rows are ordered by ID within each group.
  Stale competing actions return 409 instead of advancing twice.
- Instance summary/detail projections include grouped active, pending, claimed,
  and assigned task counts. Claim ownership is exposed only by task DTOs; instance
  DTOs do not project a task claimant.
- Node and sequence-flow roles are enforced from the authenticated actor's JWT.
- Workflow-level `taskAssignmentRoles` authorize assignment managers to assign,
  reassign, and unassign active normal or multi-instance user-task work items
  owned by that immutable workflow version.
- Optional workflow-level `taskDistribution` credentials enable the external
  distributor API. It authenticates against the current published default and
  may manage tasks across every active version of the stable workflow key.
  Credential values may be literal or `${setting.*}` / `${config.*}` references;
  prefer references because literal secrets are visible in versioned definition
  JSON.
- A normal user task with `requiresAssignment=true` is stored as active but is
  omitted from regular inbox/task reads until it has an assignee. Assignment
  managers and, when configured, the external distributor can still see it.
  Such a definition must provide at least one `taskAssignmentRoles` entry after
  trimming, blank removal, and case-insensitive deduplication, or complete
  `taskDistribution` credentials. Whenever `taskDistribution` is present, both
  fields are required even when manager roles are also configured.
  `assignmentMode` supports `fresh`, `previous`, and `fromNode` ownership
  inheritance; this gate is intentionally separate from `requiresClaim` and
  cannot be combined with it.
- `flowbit.instance_variables` remains the append-only variable audit history.
  An `AFTER INSERT` trigger transactionally upserts the newest row per
  `(InstanceId, VariableName)` into `flowbit.instance_variable_current_values`.
  Search and latest-value enrichment read that bounded projection; execution
  detail and audit reads continue to use history.

## Shared variables

A top-level process-variable declaration can bind a workflow-local alias to one
deployment-wide catalog key:

```json
{
  "name": "approvalAmount",
  "scope": "shared",
  "sharedKey": "examples.approval.amount",
  "access": "read",
  "dataType": "number",
  "isArray": false,
  "nullable": false
}
```

`scope`, `sharedKey`, and `access` are accepted only on top-level variables.
Scope and access values are canonical lowercase `shared`, `read`, or
`readWrite`. Catalog/API key lookup is case-insensitive, but a saved definition
must use the catalog key's exact canonical casing; runtime locks canonical keys
in ordinal order. Aliases retain the engine's existing case-insensitive variable
semantics. A saved or published definition must match the catalog entry's type,
array, nullability, and validation contract exactly. Shared values are not copied
into instance variable history or returned by ordinary instance APIs.

Runtime locking is driven by an immutable access plan cached by workflow
definition ID. It derives exact shared reads and targets a node can produce
(mappings, assignments, submitted values, status and error variables).
JavaScript with dynamic `setVariable` conservatively includes that node's
`readWrite` bindings. An automatic JavaScript body's item stage locks wider: every
shared binding of the definition except the body's collection, read-only bindings
and its aggregate included. The engine locks only those exact shared keys, in ordinal
key order, after the instance/runtime locks. Conditional-event conditions are
instance-only and cannot reference a shared alias. REST service tasks that read
or write a shared binding must use
`asyncBefore: true`; the stage/commit/invoke/finalize protocol keeps shared and
instance locks out of the external HTTP interval.

Every committed catalog/audit mutation receives a globally unique `Revision`
through `flowbit.next_shared_variable_revision()`, which calls
`nextval('flowbit.shared_variable_revision_seq')`. Sequence values can contain
rollback gaps and revisions on different keys are not commit-order timestamps.
`ValueRevision` starts at zero
and advances only for an effective set or unset. Description/lifecycle changes
and identical-value writes leave it unchanged. New durable-job snapshots store
the shared-output value revisions and therefore conflict only with a real value
change; legacy snapshots without that field retain the conservative catalog-
revision comparison. The rollout dual-writes both snapshot shapes. A migration
compatibility trigger advances `CurrentRevision` and `ValueRevision` whenever an old writer advances
the authoritative current-value projection, preventing a new worker from
missing an effective legacy write during replacement.

An accepted JSON null for a `nullable: true` catalog contract skips custom
validation everywhere: API writes, synchronous and asynchronous scripts, and
repository writes. A script or REST output value-contract failure is a task
failure and can follow an attached error boundary without persisting a partial
batch: `WorkflowVariableStore.WriteAsync` checks every shared value against its
locked catalog row before it stages any write, because the boundary commits the
transaction. A durable script failure also checks its boundary's error variable
against the job snapshot before routing writes it, so a concurrent change opens
`output_version_conflict` instead of being overwritten, and a retry works from a
new snapshot. Lease loss, archived keys, database errors, broken invariants, and
concurrent value changes remain operational conflicts or incidents.

A validation must write NCalc's built-in functions in their own spelling, such
as `if` and `Max`: creating a shared variable
(`SharedVariableValueValidator.ValidateNewContract`) and saving a definition
binding reject another casing, which would reject every concrete value. The
contract check that every write repeats stays casing-tolerant, so shared
variables created earlier behave as before.

Shared aliases are rejected in conditional catches for both default `atomic`
and `durableAsync` delivery. Copy a required catalog value into an instance
variable when a workflow needs a state snapshot, or use a message event when an
occurrence must be delivered. Effective shared-value updates persist the catalog
revision and audit history but do not create conditional wake work.

The shared-variable HTTP API supports JWT administrators and scoped API clients
(`shared-variables.read` / `shared-variables.write`). Shared-variable revision
history is immutable operational/audit data and is not a secret store; never put
credentials or other secrets in shared values.

The hard-cut removal migration is guarded: it aborts before dropping the legacy
shared-conditional dependency, wake, delivery, and incident tables when any
legacy rows remain. Do not delete those rows manually or bypass the guard. Move
the deployment to a separate safe-drain release/runbook, replace the affected
definitions and finish or migrate their instances, then retry the guarded
migration. Stop every API and Worker replica before running it, deploy the API,
UI, and Worker as one coordinated version, and restart only after deployment is
complete. Mixed old/new replicas are unsupported for this cutover.

Production rollout is migration-first. Inventory published definitions for REST
tasks that use shared bindings without `asyncBefore`; republish them safely or
drain their instances before enabling the new validation. Run
[`tools/shared-variable-rest-inventory.sql`](tools/shared-variable-rest-inventory.sql)
against the target PostgreSQL database. Require its unsafe-REST result to be
empty. Its second result conservatively inventories every published definition
with multiple shared keys; each row must be saved/republished through the
monotonic validator or drained before rollout. The inventory conservatively
matches validation-expression references, so review reported false positives
rather than suppressing the check.

Steady-state locking is exact per node/selected flow. Every newly acquired
shared key across one synchronous transaction segment must be nondecreasing in
ordinal order. Validation models the full FIFO routing queue, forks, node/flow
producers, output fences, and error paths. A token that routing carries into a
scoped interrupt is queued at the interrupt's continuation in the same step, as
the engine does.
`asyncBefore` resets before a node; service/script `asyncAfter` has the same
implicit pre-node stage, while async-after and true resting/durable waits reset
downstream continuation. Unsafe new definitions are rejected. An immutable-ID
cached runtime proof makes an already-published unsafe definition fail with 409
before any shared row lock, so it must be drained and republished.

Shared-variable allocation uses the PostgreSQL sequence permanently. There is no
allocator mode or definition-wide compatibility prelock. Same-key writes retain
their catalog-row lock for the transaction, and supplied expected catalog/value
revisions retain their conflict checks. Nonempty shared locking calls require an
ambient transaction; exact node/flow locks remain in ordinal order.

`RemoveSharedVariableRevisionState` removes the old allocator table and its
guard/cutover helpers. The migration preserves catalog, current-value, history,
and request data and advances the sequence above the existing counter, persisted
revisions, and allocated sequence high-water mark. Fresh installations use the
sequence after the full migration chain without a separate cutover.

For an existing database, stop all API/Worker writers, apply migrations, deploy
matching binaries, then restart. Mixed old/new writers are unsupported. A
rollback also requires stopped writers and matching previous binaries: `Down`
restores the previous allocator schema in sequence mode while preserving the
sequence and shared-variable data. See
[upgrade and compatibility rules](../docs/deployment.md#upgrade-and-compatibility-rules).

## Intermediate conditional catch events

An `intermediateConditionalCatchEvent` is a persisted wait whose condition can
observe declared instance variables. Its node JSON uses this shape:

```json
{
  "type": "intermediateConditionalCatchEvent",
  "conditional": {
    "condition": "approved == true",
    "deliveryMode": "durableAsync"
  }
}
```

`conditional.condition` is required and is limited to 4,000 Unicode scalar
values. It uses NCalc built-ins and Flowbit's pure string helpers, must reference
1-64 declared persisted instance variables, and cannot use a top-level
`scope: "shared"` alias, undeclared variables, unknown functions, `FlowInfo`,
gateway/multi-instance helpers, or non-observable `sys.*`, `config.*`,
`setting.*`, `mi.*`, and `gateway.*` context. Shared aliases are rejected for
both delivery modes. Saving also rejects a bracketed name with spaces inside
its brackets, such as `[ approved ]`: NCalc keeps the spaces in the name, so
the condition could never see the value. It likewise rejects a built-in
function in a casing NCalc does not resolve, such as `If` for `if` or `max`
for `Max`. Runtime analysis still accepts definitions saved earlier, so their
instances run as before. The node must
have at least one incoming flow and exactly one unconditional outgoing flow; it
cannot carry task, role, variable, async-job, or another event type's metadata.
`deliveryMode` accepts `atomic` or `durableAsync`; omission means `atomic`, and
the editor omits the field for that default.

The engine evaluates the condition when a token enters the event. If it is
false, the active token rests there. Thereafter every runtime instance-variable
producer records its writes, and a complete transactional write batch considers only
waiting events whose extracted dependency set intersects the changed names.
Each authored condition is evaluated once against the same post-batch
PostgreSQL current-variable snapshot, then a true result is applied to all of
that node's active wait activations. Evaluation and wake selection occur while
the writer holds the instance row lock and transaction.

- `atomic` advances each still-active matching token through its fixed outgoing
  flow in that writer transaction.
- `durableAsync` persists a `conditionalWake` control job and the token's exact
  activation/job wait fence in that transaction. A leased worker later advances
  the latched flow without re-evaluating the condition, so a subsequent write
  cannot retract an already durable wake.

Tokens, latches, jobs, variables, and immutable definition IDs are PostgreSQL
state. Worker leases and activation fences make delivery safe across API/worker
restarts and multiple replicas; notifications are only wake-up hints and
polling remains authoritative. Extracted dependency plans are bounded
per-process caches keyed by immutable definition ID and rebuild deterministically
after restart or eviction, so they are not correctness state. A running instance
may switch versions at an active conditional wait only when its normalized
condition, effective delivery mode, and outgoing-flow contract remain
compatible; compatible open jobs are rebound under the instance lock.

Definition validation enforces the instance-only dependency rule for every
delivery mode. This release has no legacy shared-conditional execution path; the
guarded removal migration must succeed before the matching application binaries
are deployed.

## Conditional boundary events

A `conditionalBoundaryEvent` attaches the same conditional expression contract
to a durable activity:

```json
{
  "type": "conditionalBoundaryEvent",
  "attachedToRef": 12,
  "cancelActivity": false,
  "conditional": {
    "condition": "riskScore >= 80",
    "deliveryMode": "durableAsync"
  }
}
```

Omitting `cancelActivity` makes the boundary interrupting; omitting
`deliveryMode` selects `atomic`. A boundary has no incoming flow and exactly one
unconditional outgoing flow. It may attach to a normal or multi-instance user
task, an intermediate message, timer, or signal wait, a `task`, `serviceTask`, or
`scriptTask` with `asyncBefore: true`, or a multi-instance `callActivity`. On an
automatic multi-instance body the subscription belongs to the parent token
activation, starts at token entry (also while it waits behind another body of the
node), and never exists per item. A host may own at most eight timer,
conditional, and [signal](#signal-events) boundaries combined; its optional error
boundaries are counted separately. No HTTP endpoint manually triggers a conditional boundary.

Every host activation owns persisted subscription rows fenced by instance,
host token, activation, and boundary node. Initial truth starts at false, so a
condition already true on entry is captured immediately. A non-interrupting
subscription creates a sibling boundary token and remains attached; it rearms
only after evaluating false, and each later false-to-true edge creates another
handler. A true-to-true write is a no-op. An interrupting capture cancels the
host's open task or multi-instance work, waits, timers, jobs, and sibling
subscriptions, then reuses the host token for the boundary path. If several
conditions match in one batch, every non-interrupting boundary is captured in
node-id order, followed by the lowest-id interrupting boundary; other
interrupting matches are suppressed.

Variable writers evaluate only authored nodes whose dependency sets intersect
the complete committed write batch. They load one current-variable snapshot,
evaluate each affected authored expression once, and fan the Boolean result out
to targeted active catch tokens and boundary subscriptions. All durable
occurrences are persisted before any atomic continuation runs. Durable boundary
jobs carry both subscription and occurrence fences, so multiple rearmed edges
can remain queued concurrently and stale/duplicate workers cannot repeat an
effect. Successful user actions, message outputs, service mappings, and script
writes are evaluated while the host is still active; an interrupting match wins
over normal completion. A failed service or script is different: job finalization
holds the conditional drain until the loop has selected the failed host's error
boundary and cancelled the host's conditional subscriptions, or thrown because
none matches. Conditional catches on other tokens still observe the status.

The instance row remains the transaction-serialization lock. Completion versus
capture, timer versus conditional interruption, and competing variable writers
therefore have a deterministic first-lock-wins outcome. An external call that is
already executing cannot be physically stopped mid-call; cancellation fences
its job and rejects a late result, matching timer-boundary behavior. Version
switching requires an exact active boundary contract (attachment, normalized
condition, delivery mode, interruption flag, and outgoing flow) and rebinds the
subscription and open jobs under the lock.

Deployment is additive and ordered: apply
`AddConditionalBoundaryEvents`, upgrade every API and Worker replica and the
editor, then allow definitions containing `conditionalBoundaryEvent` to be
published. Mixed conditional-boundary-aware and legacy replicas are unsupported,
and no historical subscription backfill is required.

## Gateways and scoped interruption

Gateway direction is inferred from topology. A split has exactly one incoming
and at least two outgoing flows; a merge has at least two incoming and exactly
one outgoing flow. One-in/one-out and many-in/many-out gateways are rejected, so
split and merge behavior must be authored as separate nodes. Their types are
independent: for example, a Parallel split may feed an Inclusive or Exclusive
merge.

- Exclusive splits keep ordered first-match/default routing; Exclusive merges
  pass each arriving token without synchronization.
- Parallel splits select every outgoing flow and Parallel merges wait for every
  static incoming flow.
- Inclusive splits select every true condition (or the required default).
  Inclusive merges use cached graph reachability plus current active token
  positions to apply the unpaired BPMN enabling rule and retain surplus tokens
  for later batches.
- Complex gateways persist a per-instance/node phase and cycle. Their
  `activationCondition` can use literal `IncomingCount(flowId)`,
  `TotalIncomingCount()`, and outgoing conditions can use
  `[gateway.waitingForStart]` to distinguish start from reset routing.

Any valid Exclusive, Parallel, Inclusive, or Complex merge may opt into a
scope-aware cancelling join:

```json
"joinCancellation": {
  "gatewayRef": 2
}
```

Omitting `joinCancellation` preserves the merge's existing behavior. The policy
is stored only in the versioned workflow-definition JSONB, so it requires no
database schema migration.

`gatewayRef` must identify a structurally upstream Parallel, Inclusive, or
Complex split whose activation contains every merge input. This is a Flowbit
extension: it does not change when the merge is enabled. After the merge fires,
Flowbit retains one contributing token, promotes it out of the referenced
activation, and atomically cancels the activation's other unfinished descendant
work before following the merge's outgoing flow. Cancellation is limited to
that activation, including nested branches, user and multi-instance tasks,
message/timer waits, and durable jobs; unrelated instance work remains active.

The gateway-specific firing rules still apply. An Exclusive merge fires on its
first arrival, making the option an explicit first-arrival-wins policy. Parallel
merges still wait for every static input, Inclusive merges still use the
unpaired enabling rule, and Complex merges still wait for their activation
condition; a cancelling Complex merge closes that activation without running a
reset-phase output. If the contributing tokens do not share an active referenced
scope at firing time, the transition returns `409 Conflict` and rolls back
rather than routing or partially cancelling work. Enabling, disabling, or
changing `gatewayRef` is a gateway-contract change, so a running instance cannot
switch to that workflow version while active gateway/branch state remains.

Every Parallel, Inclusive, or Complex firing is recorded in
`gateway_executions`; diverging firings create generic branch lineage even when
only one flow is selected. `scopedInterruptEvent` is a Flowbit extension whose
`gatewayRef` targets a structurally reachable Parallel, Inclusive, or Complex
split. It interrupts the nearest active matching activation in the triggering
token's ancestry, cancels sibling and nested work atomically, and follows its
single authored continuation. A stale event records `scopedInterruptSkipped`
and continues without cancellation.

Parallel, Inclusive, and Complex cancelling merges record `joinCancellation` on
their joined merge execution. Exclusive merges retain the normal `gateway`
history record and create no merge execution. In every case, the referenced
split execution records `interruptingJoin` when unfinished work was cancelled;
its interrupting token and merge node identify the winning route.

The fan-out limit is configured by `Workflow.Gateway.MaxActiveTokens` and
defaults to 1000. Adjacency and reachability plans are cached per immutable
workflow-definition ID.

## Link events

`intermediateLinkThrowEvent` and `intermediateLinkCatchEvent` are pass-through
"go to" connectors inside one definition. They pair by `name`: trimmed as .NET
`string.Trim()` trims it, then compared exactly and case-sensitively, with no
Unicode normalization. Several throws may share one catch; link catch names are
unique under `StringComparer.OrdinalIgnoreCase`, and a throw resolves to the first
catch, in node order, whose trimmed name equals its own. A throw has at least one
incoming flow and no outgoing flow; a catch has no incoming flow and exactly one
unconditional outgoing flow without user-action or multi-instance metadata, and
needs at least one throw of its name. No JSON property, migration, job kind,
route, or setting was added. See the
[node reference](../docs/node-reference.md#intermediatelinkthrowevent).

`LinkEventRules` (`Flowbit.Shared`) is the one source of pairing: the name key,
each throw's catch, each catch's throws, the validation problems, and
`ImplicitEdges`. Every analysis or display that follows a link reads it rather
than comparing names itself:

- definition reachability for `joinCancellation` and `scopedInterruptEvent.gatewayRef`
  (`WorkflowDefinitionValidator.BuildStructuralAdjacency`);
- Inclusive and Complex merge enabling and Complex drains (`GatewayTopologyIndex`,
  whose `LinkCatchOf` also gives routing a throw's catch);
- reactivation hazards (`FindUnsafeReactivationTopology`);
- the shared-variable lock-order proof
  (`SharedVariableTransactionLockOrderValidator.RouteChoices`: a throw routes to
  its catch, and link events acquire no keys);
- exact version-change topology (`link_event_contract_changed` when a throw
  resolves to a different catch node; renaming a whole link keeps every pair);
- the AI assistant's reachability check (`WorkflowAiProposalChecks.Reachable`);
- Flowbit.Ui's instance-diagram partner buttons.

Diagram history and the assistant's layout need no link edge: both events'
visits mark them reached, the catch's flow is counted on exit, and a catch with
no incoming flow starts a row in column 0 of its lane. A new graph analysis must
add the link edges from `LinkEventRules`, as each of these does.

`ResolvePassThroughAsync` handles a token on a throw before
`SelectPassThroughFlow`: it writes a `linkThrow` history row from the throw to the
catch with no sequence flow or action, moves the token to the catch on its
current gateway branch with no entry flow, completes the throw's visit as
`normal` with no exit flow, and queues the token. The catch then takes the
generic pass-through step with note `linkCatch`; its visit completes as `normal`
through its flow, whose traversal evidence has kind `linkCatch`. The hop has no
flow evidence, so `FlowInfo` cannot name it. Each event is one routing step
against the per-token and routing-step limits, so a scoped interrupt after a link
takes effect two steps later than one reached directly from a fork. No completion
reason was added. A loop of only link events and automatic nodes saves and fails
at run time with `Pass-through routing cycle detected.`

A token never rests on a link event at commit, so link events alone never block
a version change. Upgrade every API, UI, and Worker replica before a definition
with link events is saved: a replica without them treats a throw as a resting
node and strands the token, and no publication switch guards this. Before rolling
binaries back, retire those definitions and finish or cancel their instances. See
[deployment](../docs/deployment.md#upgrade-and-compatibility-rules).

## Signal events

An `intermediateSignalCatchEvent` rests until a signal with its `signal.name` is
delivered, then maps the broadcast's payload through its typed
`signal.outputMappings` and follows its one outgoing flow. A `signalBoundaryEvent`
listens for its signal while its host is active: by default a delivery interrupts
the host, and with `cancelActivity: false` it adds a branch at the boundary and
keeps listening. A signal is thrown through `POST /api/signal-broadcasts`, or by
a workflow: an `intermediateSignalThrowEvent` throws and follows its one outgoing
flow, and a `signalEndEvent` throws as its token ends there (see
[throw and end events](#signal-throw-and-end-events)). A `signalStartEvent` starts
its family when a signal is thrown to the family or to all workflows, while its
version is the published default (see [signal starts](#signal-start-events)).
A [signal catalog](#signal-catalog) entry can give a name a payload contract and
throw permissions; saves, publications, reactivations, and API throws are checked
against it, and running instances never read it.
Authoring is in the node reference for the
[catch](../docs/node-reference.md#intermediatesignalcatchevent), the
[boundary](../docs/node-reference.md#signalboundaryevent), the
[throw](../docs/node-reference.md#intermediatesignalthrowevent), and the
[end event](../docs/node-reference.md#signalendevent), the
[start](../docs/node-reference.md#signalstartevent),
integration in the [developer guide](../docs/developer-guide.md#broadcast-signals),
routes in the [API reference](../docs/api-guide.md#signals), and rollout in
[deployment](../docs/deployment.md#signal-events).

`SignalEventRules` (`Flowbit.Shared`) owns the name rule (1 to 100 lowercase
letters, digits, `.`, `_`, or `-`, starting with a letter or digit, compared
exactly), the 100-mapping limit, the throw endpoint's name check, the scope kinds
and payload rules of throw and end events (`ThrowProblems`), the four-type `Label`,
and `HasSignalWaits`, a per-definition flag computed once per definition object
that is true only for a catch or boundary (`BpmnFlowNodeTypes.IsSignalWait`).
`BpmnFlowNodeTypes.IsSignalEvent` is true for all four signal types,
`IsSignalThrow`, `IsSignalEnd`, and `ThrowsSignal` name the two that throw, and a
definition whose only signal events throw runs no subscription statement.
`WorkflowDefinitionValidator.ValidateSignalCatch` adds the topology, the typed
mapping shapes, and the shared-variable rule: a mapping cannot write a shared
alias, and its default template, its validation, and a targeted process
variable's validation cannot read one, found from parsed references, never by
matching text. `ValidateSignalBoundary` applies the same name and mapping rules,
then `ValidateObservableBoundary` with `allowAutomaticBodies: false`: the hosts of
timer and conditional boundaries (a normal or multi-instance user task; a message,
timer, or signal catch; a `task`, `serviceTask`, or `scriptTask` with
`asyncBefore`) except any multi-instance body, so never a call activity or a
conditional catch. `BoundaryEventRules.MaxObservableBoundariesPerHost` (eight)
counts timer, conditional, and signal boundaries together
(`BpmnFlowNodeTypes.IsObservableBoundary`), and
`SignalEventRules.BoundaryNameProblems` refuses two signal boundaries with one
name on a host and a boundary that repeats its host catch's name.
`WorkflowModelMigrator` defaults a missing `cancelActivity` to true on every
observable boundary, so a non-interrupting flag survives normalization.
`RequiresDurableProcessing` returns true for every signal event, throw and end
events included, so the publication gate needs
`WorkflowDurableProcessing:PublicationEnabled`.

**Invariants.**

1. A signal is a broadcast, not a queue. It reaches the waits that exist when it
   is thrown and is never kept for a later wait.
2. Recipients are frozen once, in one statement of the throw. Delivery adds no
   recipient and repeats none.
3. One outcome per recipient. `signal_deliveries` is unique per broadcast and
   subscription, and a delivery's final status commits in the transaction that
   makes the instance change it describes.
4. A subscription lives exactly as long as its wait. Its rows are written only
   under the instance lock, in the transaction that starts or ends the wait.
5. Throwing never waits for an instance. The throw takes no runtime lock, and
   delivery rows hold no foreign key to an instance, token, or subscription,
   because a foreign-key check would wait for a transaction holding that row
   `FOR UPDATE`.
6. One instance per delivery transaction, locked in the established order, with
   no external call inside it.
7. Receivers are independent: one delivery's failure never rolls back another or
   the throw.
8. The Worker is required.
9. Workflows without signals pay nothing: the subscription statements in routing
   and on host exit are skipped for a definition without a signal wait, and a
   command-capturing test pins that a user action in such a workflow issues no
   statement on a `signal_` table. A transition runs a throw statement only when
   it enters a throw or end event.
10. A throw from a workflow commits with its step, never waits for another
    instance or for a delivery, and a refused throw fails its step.
11. One clock decides an expiry (EVENT-04E): the database computes `ExpiresAt`
    at the throw and every decision that ends or refuses a delivery compares it
    with `clock_timestamp()`. No host clock decides, and no `now()`, except the
    soft open-broadcast count.
12. After the expiry, no delivery acts: a pending delivery of an expired
    broadcast gets no outcome other than `skipped` with `broadcast_expired`,
    unless a cancel arrives first, and an expiry writes nothing to an instance
    and locks none to settle a broadcast.
13. Delivery never reads the [signal catalog](#signal-catalog) (EVENT-04F):
    every live version already fits its entries, so no runtime transaction
    touches `signal_catalog_entries` or `workflow_definition_signal_names`.

**Subscriptions.** `EnsureSignalSubscriptionsAsync` runs in
`ResolvePassThroughAsync` for the token's current node, after
`EnsureAttachedConditionalBoundarySubscriptionsAsync` and its activation
re-check, under the same guard that skips a resumed failed activity. A conditional
boundary that is already true interrupts its host inside that earlier call, so a
subscription created before the re-check could belong to a token that has left.
It creates the catch's own row for a signal catch and, when
`IsBoundaryHostEligibleAsync` accepts the host, one row per attached signal
boundary, with `AttachedToNodeId` set to the host and `CancelActivity` from the
boundary. That is host entry, before an `asyncBefore` job runs, as for
conditional boundaries. It returns before any query unless the definition has
signal waits and the node is a signal catch or the host of a signal boundary, and
the activation-fence uniqueness `(InstanceId, TokenId, ActivationId,
SignalNodeId)` makes it idempotent. The catch then takes the existing resting
branch, which arms its timer boundaries; its token has no wait state, like a token
on a message catch.
`CancelSignalSubscriptionsAsync` runs wherever conditional boundary subscriptions
are cancelled: `CancelAttachedBoundaryWaitsAsync` (every host exit),
`CancelDurableWorkForTokensAsync` (instance cancellation, terminate, fault, and
cancelled gateway scopes), `InterruptBoundaryHostAsync` (an interrupting
conditional or signal boundary), `FireTimerBoundaryAsync`, `FireTimerCatchAsync`,
and the error-capture branch of `ResolvePassThroughAsync`. A host that starts an
`asyncAfter` wait leaves through `CancelAttachedBoundaryWaitsAsync` too, so its
signal boundaries stop listening while the continuation waits. Callers that pass
the instance's definition skip the statement when `HasSignalWaits` is false; every caller does except instance
cancellation, which has no definition at hand and runs the one statement anyway; that is safe across version changes,
because an open subscription blocks a change to a definition without its signal
event.

**Throw.** `SignalBroadcastService.ThrowAsync` checks the name and builds a
`SignalBroadcastScope` from the request: one family (`workflowKey`), the
instance with one business key in a family (`workflowKey` and `businessKey`),
one instance (`instanceId` alone), or every family (`allWorkflows`). It hashes
the request before reading anything, so a repeated idempotency key replays
whatever happened to the family since; a family or all-workflows request hashes
exactly as before the narrow scopes existed. It then checks the scope without a
lock: the family exists, a business key's family has enabled business keys, and
an instance scope reads its instance's family, which the broadcast records in
`WorkflowKey`. `BusinessKeyRules` (`Flowbit.Shared`) is the one normalization of
a business key, shared with starts. In one transaction the throw takes a
transaction advisory lock on the caller's idempotency key when one is given,
replays or refuses an earlier broadcast with that key, counts unfinished
broadcasts against `Signals.MaxOpenBroadcasts` without a lock (a soft threshold),
inserts the broadcast, and freezes the recipients with one
`INSERT ... SELECT ... LIMIT max + 1` over the active subscriptions of the name
in the scope: one literal statement per scope kind. The business-key statement
starts from the (`WorkflowKey`, `BusinessKey`, `Status`) index of
`workflow_instances`, the instance statement filters subscriptions by
`InstanceId`, and neither has a locking clause. `signal_broadcasts.InstanceId`
has no foreign key, because the check would wait for a transaction holding the
instance row. More than `Signals.MaxSubscriptionsPerBroadcast` rows rolls
the throw back. It then stores the counts and the recipients per family and
enqueues `signalBroadcastDeliver` jobs, each with a `signal_broadcast_jobs` link
row: one per represented definition, or, for a definition with enough
recipients, several share jobs ([parallel delivery](#parallel-signal-delivery)). It snapshots the thrower (`user` or `client`,
its identity, roles, and the claims `WorkflowAudit:AllowedClaims` selects) and
never logs the payload or a business key. The open-broadcast count reads only
`user` and `client` broadcasts (`SignalSettings.ApiThrowerKinds`). Everything
after the replay and the count, from the insert to the delivery jobs, is
`SignalBroadcastWriter`, which the engine's throws share. A client sees, cancels, and retries only its own
broadcasts and receives result codes without descriptions.

**Delivery.** `SignalBroadcastJobProcessor` handles one broadcast and one
definition, or one share of a split definition: it pages through pending
deliveries 100 at a time in ascending ID with a cursor, so a failing delivery
cannot starve later ones, runs each in its own scope and transaction through
`ISignalDeliveryExecutor.DeliverSignalAsync`, and recounts the broadcast after
each page, or a share job at most every two seconds and at its end. A delivery locks the instance hierarchy
through `GetInstanceForUpdateAsync`, then the subscription row, then the delivery
row; a delivery that is no longer pending ends there. It takes no shared-variable
row. An ended subscription or a stopped instance makes it `skipped` with
`subscription_ended`. An active subscription whose token is not active with its
activation on the catch, or on the boundary's host, is an invariant failure
(`SignalDeliveryInvariantException`, below). A boundary whose host is no longer
eligible, because its token waits for the `asyncAfter` continuation, raises a
`WorkflowConflictException` and ends `skipped` with `stale`; normally the host's
exit has already cancelled the subscription, and the delivery ends
`subscription_ended` first. Otherwise the executor resolves the mappings with
`ResolveTypedOutputs` against the instance's current definition and the payload.
For a catch it writes them on the catch's visit, lets conditional events observe
them through `ResumeForVariableChangesAsync`, and,
if the token is still the same runnable activation, completes the subscription,
cancels the catch's boundary waits, records the `signalCatch` traversal, the
`signalReceived` history row, and the `signalReceived` visit completion, and
routes on with `forceDurableActivities`. It runs as `SignalActor()`, the fixed
actor `signal` with no roles, claims, or delegation, and gives the token the
broadcast's `AutomaticActivationCount`: 0 for a broadcast thrown through the API,
which starts a new chain as any external trigger does, and the thrower's count
plus one for a broadcast a workflow threw ([loop guard](#signal-throw-and-end-events)). A conditional boundary that took
the token first ends the delivery as `delivered` with `superseded`.

A boundary delivery takes one of two paths after the mappings resolve:

- **Interrupting** (`CancelActivity`). It completes the subscription first, so the
  host's cleanup cannot cancel it, then calls `InterruptBoundaryHostAsync` with
  completion reason `signalReceived` and job-cancel reason
  `interruptingSignalBoundary`. That helper is the one cancel sequence
  `CaptureConditionalBoundaryAsync` also uses, so the two cannot drift: the
  automatic body, open user tasks and multi-instance children, timer,
  conditional, and signal subscriptions, other jobs, and calls; it then cancels
  the host's visit with the given reason and moves the token onto the boundary. The
  conditional capture passes the subscription it keeps; the signal path passes
  none. The values are written on the boundary's visit, conditional events observe
  them, and `AdvanceFromSignalEventAsync` records the `signalBoundary` traversal
  and the `signalReceived` history row and completion and routes on. Result
  `interrupted`.
- **Non-interrupting.** `ReadMaxActiveTokensAsync` reads
  `Workflow.Gateway.MaxActiveTokens` (1,000 when missing or not a positive whole
  number); when the instance's active tokens plus one would exceed it,
  `SignalTokenLimitException` makes the delivery `failed` with
  `signal_token_limit`, nothing commits, and the boundary stays subscribed.
  Otherwise `RecordOccurrenceAsync` increases `Occurrence` on the still-active
  subscription, a sibling token is added on the boundary in the host's gateway
  branch, and the values are written on its visit before it continues as above.
  Result `branched`; each later broadcast adds another branch.

The history payload has `eventKind` `boundary`, the subscription's
`cancelActivity`, and the host token as `hostTokenId`; the row itself belongs to
the token that continues, which for a non-interrupting boundary is the sibling.

Failures settle in a separate short transaction: a mapping failure records
`failed` with `signal_payload_invalid`, `SignalTokenLimitException`
`signal_token_limit`, another `WorkflowDomainException`
`signal_delivery_rejected`, and a `WorkflowConflictException`, such as the call
fence, `skipped` with `stale`; `SignalDeliveryInvariantException` (an active
subscription whose token is not waiting there) and `WorkflowCallChainException`
fail the delivery at once with `delivery_error` and an error log, never a job
incident, which would hold back every other recipient. The engine's message is
bounded with `UnicodeText.Limit`. An unexpected exception leaves the delivery pending and is
rethrown after the pass, so the job retries (four attempts, after 10 seconds, one
minute, and five minutes); on the final attempt it becomes `failed` with
`delivery_error`. `ReconcileExhaustedSignalBroadcastsAsync`, a branch of
`OpenExhaustedLeaseIncidentsAsync`, fails the pending deliveries of a job whose
final lease expired with `lease_exhausted` and recounts the broadcast; the
[lifecycle capture](#lifecycle-webhooks) triggers on `signal_broadcasts` see that raw-SQL
status write as any other, so a recount that finishes the broadcast raises its
`signalBroadcast.*` event beside the `incident.opened` of the same transaction. Cancel and
retry lock the broadcast row and then update delivery rows; a delivery never locks
the broadcast, so the two cannot deadlock. A transition that starts or ends a wait
already holds the instance lock when it writes subscription rows, and a version
change locks open signal subscriptions last, after jobs, incidents, timers, and
conditional-boundary subscriptions.

**Expiry (EVENT-04E).** A throw through the API may set `expiresAfter`, which
`SignalExpiryRules` (`Flowbit.Shared`) parses with
`TimerDefinitionRules.TryParseFixedDuration` and bounds to 1 second to 365 days;
the service and the Signals page both call it. The hash gains a line with the
parsed length only when the field is present, so stored keys still replay.
`SignalBroadcastRepository.AddAsync` reads `clock_timestamp()` once for a
broadcast with a duration and stores `ExpiresAt`, which never changes; a
workflow's throw passes none. The rules:

- **Check after the locks.** `DeliverSignalAsync` asks `IsExpiredAsync`
  (`COALESCE("ExpiresAt" <= clock_timestamp(), FALSE)` by primary key, no
  payload, no lock) right after the delivery row is locked and found pending,
  before any other outcome; `StartFromSignalAsync` asks it after the family lock
  and the delivery row, before it reads the default. A true answer ends the row
  through `ExpireDeliveryAsync`: `skipped`, `broadcast_expired`, no description,
  both timestamps from one `clock_timestamp()`, `AttemptCount` unchanged.
- **Settle under the broadcast's row lock.** `SignalBroadcastExpirer` locks the
  broadcast `FOR UPDATE`, stops unless it is `delivering`, reads the database time
  once, ends every pending delivery in one `UPDATE` whose condition compares
  `ExpiresAt` with `clock_timestamp()` (`ExpirePendingDeliveriesAsync`), recounts,
  commits, and then adds the ended count to `flowbit.signals.deliveries` and logs
  one line. It locks no instance, so it never waits for one; the `UPDATE` waits for
  a delivery inside its transaction and leaves it as it finished.
  `SignalBroadcastJobProcessor` calls it before any page once the broadcast has
  expired, and as soon as a delivery reports `broadcast_expired`. After that
  settle the job completes, even when a delivery earlier in the run failed
  unexpectedly: the settle ended that delivery too, so a retry would find
  nothing pending.
- **Sweep.** `SignalBroadcastExpiryService` in the Worker runs every
  `FlowbitWorker:SignalExpirySweepSeconds` (default 5), reads the database time
  once, and settles at most 20 broadcasts through `ExpireNextDueAsync`, each
  claimed with `FOR UPDATE SKIP LOCKED` by comparing `ExpiresAt` with that value
  on `IX_signal_broadcasts_open_expiry`. PostgreSQL never uses `clock_timestamp()`
  as an index condition, so the claim compares with a value; the settle statement
  still decides with the clock.
- **Derived status.** The status is derived from the rows, never set by a settle:
  a delivering broadcast with nothing pending is `expired` when any delivery is
  `skipped` with `broadcast_expired`, else `completedWithIssues` when any failed,
  else `completed`; `cancelled` and `expired` stay. **`RefreshCountsAsync` and the
  raw SQL of `ReconcileExhaustedSignalBroadcastsAsync` are the only two statements
  that derive it, and change together.** The lost-lease statement reads
  `clock_timestamp()` once in a common table expression and ends a job's pending
  deliveries as expired, without an attempt, when the expiry has passed by then,
  else as `failed` with `lease_exhausted`; the incident opens in both cases.
- **Limits and retry.** `CountOpenAsync` leaves out a broadcast whose `ExpiresAt`
  is not later than `now()`, the one comparison with the transaction's time.
  `RetryFailedAsync` asks `IsExpiredAsync` under the broadcast's row lock, after the
  status check and before the `expectedUpdatedAt` check, and returns `409` past the
  expiry.

Lock order: a delivery holds runtime rows and one delivery row and never asks for
the broadcast row; settle, sweep, retry, cancel, recount, and the lost-lease
reconciliation take the broadcast row first and never a runtime row.

**Versions, reactivation, and analyses.** `WorkflowVersionCompatibilityEvaluator.ValidateOpenSignalSubscriptions`
blocks with `open_signal_subscription_node_missing` or
`open_signal_subscription_contract_changed` (node type, signal name, attachment,
interrupting flag, or outgoing-flow contract) and warns with
`signal_mapping_contract_changed` when only mappings differ.
`ValidateAttachedSignalBoundaries` compares, for every node with an active token,
the signal boundaries attached to it in both versions (ID, type, name, host,
effective `cancelActivity`, and outgoing flow, not mappings) and blocks with
`attached_signal_boundary_contract_changed` when the host gains, loses, or changes
one, because the host subscribed on entry and a gained boundary would never be
subscribed; it is skipped when neither version has signal waits.
`DurableNodeContract` includes signal boundaries, mappings included, so a host
with an open job blocks with `open_job_contract_changed` on any change to them. A
compatible change rebinds the open subscriptions to the target definition and node
name; a pending delivery names its subscription and reads the node from the
instance's current definition, so it needs no change. Reactivation blocks an
instance with an active signal subscription as `unresolved_durable_work`; a
reactivated target's signal boundaries subscribe through the same entry call. The
shared-variable lock-order proof treats a signal catch as an external resting
position, and a signal boundary, through `IsObservableBoundary` in
`IsExternalRestingOrBoundary`, as an external continuation; each delivery starts a
new segment. A `signalReceived` history row carries no action ID, so
`IsActorActionHistory` never selects it and the `signal` actor never becomes a
claim inheritance source.

**Telemetry.** The `Flowbit.Runtime.Signals` meter (`SignalRuntimeTelemetry`)
counts broadcasts by thrower kind (`user`, `client`, or `instance`), deliveries by
status and result code, and refused throws from workflows by cause
(`flowbit.signals.throw_refusals`), never names, payloads, or identities.
`WorkerTelemetry` forwards the delivery and refusal counters to the Worker's `/metrics`, and
`QueueTelemetryService` samples the pending deliveries and the age of the oldest
unfinished broadcast. `GetBacklogAsync` sums the pending count from the counters
stored on the delivering broadcasts, through `IX_signal_broadcasts_open_thrower`,
instead of probing `signal_deliveries` once per open broadcast, because workflows
can keep thousands of narrow broadcasts open; every delivery page, cancel, and
retry recounts those counters under the broadcast's row lock. No lifecycle webhook
event type is added: instance and task changes that a delivery causes are captured
by the existing triggers, and `capture_workflow_incident_lifecycle()` lists
`signalBroadcastDeliver` among the job kinds that report no node.

Instance detail lists the instance's active subscriptions (`signalSubscriptions`,
at most 50, with `signalSubscriptionCount`); the query runs only for a definition
with signal waits. `signalBroadcasts` is a [retention](#history-and-audit-retention)
category; subscriptions stay with their instance.

### Parallel signal delivery

A broadcast with many waits of one workflow definition is delivered by several jobs
at once (EVENT-04G). Nothing a caller, a receiver, or an instance sees changes
except how soon the last delivery runs.

- **The split.** `SignalBroadcastWriter.EnqueueDeliveryJobsAsync` takes each
  definition with its recipient count, at a throw, or its pending count, at a retry
  of failed deliveries. `SignalDeliveryShares.JobCount` gives `n /
  Signals.MinDeliveriesPerJob` jobs, rounded down and held between 1 and
  `Signals.MaxDeliveryJobsPerDefinition`. The settings are read once, through
  `IEngineSettingsRepository.GetByKeysAsync`, and only when a definition has two or
  more recipients, so a throw that reaches one wait per definition runs no new
  statement. A definition with one job gets today's job exactly: phase `deliver`
  and a payload without a share. A definition with several gets jobs with the
  phase `deliverShare`, whose `SignalBroadcastJobPayload` adds `ShareIndex` and
  `ShareCount`, and links that record them; a payload without them reads as share
  0 of 1. The split is decided once: a setting changed later adds no job.
- **The share.** A delivery belongs to the share
  `(hashint8(COALESCE("InstanceId", 0))::bigint & 2147483647) % ShareCount`. The
  database computes it when it is needed, and no row stores it. A hash rather than
  the remainder of the ID, because instance IDs follow patterns. Every delivery to
  one instance is in one share, so the jobs of a broadcast never queue on one
  instance's lock; a start delivery, which has no instance until it is delivered,
  takes the share of 0. `SignalDeliveryShareSql.Condition` is the one expression,
  used by the share job's page query (`ListPendingDeliveryIdsAsync`) and by the
  lost-lease reconciliation; keep the two on it.
- **Exactly once.** The split never carries correctness. A delivery still locks the
  instance hierarchy, the subscription, and its own row, and does nothing when the
  row is no longer pending, so overlapping jobs, such as a retry job beside an
  earlier job of the same definition, deliver each recipient once. Lock order is
  unchanged: a delivery never asks for a broadcast row, and every recount, cancel,
  settle, and retry takes the broadcast row first.
- **Leasing.** `WorkflowJobLeaseRequest.MaxSignalShareCount` bounds the share jobs a
  lease round may take; it defaults to unbounded. The three candidate statements of a
  queue class leave share jobs out before their fairness ranking when it is 0, so a
  family's other jobs never wait behind a share job the round would skip, and the
  round's choice stops taking share jobs at the bound otherwise. Unsplit delivery
  jobs are never counted. Share jobs count as activity jobs toward a Worker's
  [guaranteed activity share](#durable-async-work-and-timers). The Worker passes `FlowbitWorker:SignalShareConcurrency` (by default
  2, the default number of jobs of one split definition) minus its running share
  jobs, and asks `GetNextWakeAtAsync(includeSignalShares: false)` when
  it has no share slot. `GetQueueStatisticsAsync`, retention's overload check, and
  the `flowbit.worker.queue.lag` histogram leave share jobs out, because a Worker
  holds them back on purpose; `flowbit.worker.jobs.signal_share.active` counts the
  running ones.
- **Failures.** A share job's lost lease fails only its share; the other jobs of
  the definition keep delivering, and the broadcast stays `delivering` until they
  finish. Cancel, expiry, and retry are unchanged: each ends or reopens every
  pending delivery of the broadcast under its row lock, whatever jobs exist.

### Signal throw and end events

An `intermediateSignalThrowEvent` (pass-through: at least one incoming flow and
one unconditional outgoing flow) and a `signalEndEvent` (an end event for
`BpmnFlowNodeTypes.IsEnd`, so every end rule, the lock-order proof, and instance
completion treat it as one) carry `signal: { name, scope, payload }`.
`SignalEventModel` gained `Scope` (`SignalThrowScopeModel`: `kind`, `workflowKey`,
`businessKeyVariable`) and `Payload` (`SignalPayloadEntryModel`: `name`,
`variable` or `source`, `required`), both null and omitted on a catch or boundary,
so stored definitions keep their shape; the two new models reject unknown members
(`JsonUnmappedMemberHandling.Disallow`), as the call activity models do, while
`SignalEventModel` stays tolerant. `SignalEventRules.ThrowProblems` gives the
ordered problems of one event, reading declarations from
`CallActivityRules.SourceDeclarations`; `WorkflowDefinitionValidator` runs it for
both types, rejects `scope` and `payload` on a wait, and rejects task, role,
variable, timer, conditional, message, async, and multi-instance settings on both.
`SignalThrowFixtures` feeds the same cases to the API and the editor.
`WorkflowDefinitionReadinessChecker.FindSignalTargetProblemsAsync` requires every
family a `workflow`, `businessKey`, or `ownBusinessKey` scope names, other than
the definition's own key, to have a definition; publication, set-default, and
create or update with publish call it, drafts do not, and the AI assistant
reports it as a publication blocker only. Both types make a definition need the
Worker. See the [node reference](../docs/node-reference.md#signal-scope) for the
scope kinds and payload, and [deployment](../docs/deployment.md#signal-events)
for rollout.

**Writer.** `SignalBroadcastWriter` inserts the broadcast, freezes the recipients
with the scope's literal statement, checks the recipient limit, lists the
recipient definitions, stores the counts and status, and enqueues the delivery
jobs. It refuses to run without an ambient transaction. `ThrowAsync` calls it in
its own transaction after its validation, replay, and count; the engine calls it
inside the step's transaction, which already holds the instance hierarchy and any
shared rows of the segment. The throw locks no existing row, its freeze reads
other instances' subscriptions from its statement's snapshot, and its inserts
reference only the new broadcast and a workflow definition. When the recipient
limit is exceeded, the writer deletes the broadcast it inserted, with its frozen
deliveries, before reporting it, so a caller that catches the refusal cannot
commit part of a broadcast.

**Engine throw.** `WorkflowEngineService.SignalThrows.cs` has
`ThrowSignalFromNodeAsync`, which both events use. In order, it evaluates the
throwing token's `AutomaticActivationCount` with
`WorkflowAutomaticActivationGuard.EvaluateNext` against
`Workflow.Async.MaxConsecutiveAutomaticActivations`; flushes the step's tracked
changes, so the raw freeze sees a subscription created earlier in the same pass;
reads stored instance variables once with `LoadInstanceVariablesAsync` when a
payload entry or `businessKeyVariable` needs them, never the routing overlay;
builds the `SignalBroadcastScope` (`thisInstance` as the instance with its
family, `thisWorkflow` and `workflow` as a family, `businessKey` and
`ownBusinessKey` through `BusinessKeyRules.Normalize`, `allWorkflows`) and the
payload (at most 256 KiB by `JsonbText.ByteCount`); counts open `instance`
broadcasts against `Signals.MaxOpenWorkflowBroadcasts` without a lock; and calls
the writer with thrower kind `instance`, `ThrownBy` the instance ID in invariant
digits, roles `[]`, no idempotency key, the node's ID and name, and the count plus
one. It never looks a family up. It returns the history payload (`broadcastId`,
`signalName`, `eventNodeId`, `eventKind`, `scopeKind`, `workflowKey`,
`recipientCount`). Its broadcast metric and its information line with IDs and
counts go through `IUnitOfWork.AfterCommit`, so they run only once the step
commits and never for a step that rolls back or is retried. A refusal
goes through `Refuse`, which records `flowbit.signals.throw_refusals` with its
cause, logs `Instance {id} node {id} did not throw its signal: {cause}.`, and
throws a `WorkflowDomainException` whose message starts with the event's label
and never holds a business key or a payload value. That exception fails the step
the usual way: `400` and rollback in a request, the job's failure policy and a
`job_execution_failed` incident in a Worker job, `signal_delivery_rejected` in a
delivery, `call_start_failed` in a call child's start, and a failed item in an
administrative batch.

**Where each event throws.** `ResolvePassThroughAsync` has a branch for
`IsSignalThrow` after the link throw's: it throws, then advances through
`AdvanceAutomaticTokenAsync` with the note `signalThrown` and the returned payload,
which also becomes the outgoing flow's traversal kind; the visit completes as
`normal`. A signal end event throws where its token enters it, through
`ThrowSignalAtEndAsync`, which returns at once for any other end event. It is
called at the five places that complete a token at an end event, after the
token's update is saved and before the instance's completion is decided, so the
instance is still running when its other waits are frozen: `TakeFlowCoreAsync`
(a user action), `CloseAndAdvanceMultiInstanceAsync` (a multi-instance outcome or
interrupt), `DeliverMessageAsync` (a message), `AdvanceAutomaticTokenAsync` (every
automatic advance, including gateways, jobs, calls, and administrative actions),
and `AdvanceFromSignalEventAsync` (a delivered signal). Each passes the token's ID,
and the helper rereads the token, so it reads the chain count the update left. It
adds a history row from the end event to itself with note `signalThrown`, after
the row that moved the token there; the visit completes as `normalEnd`. A new path
that completes a token at an end event must call this helper. Because the end
event throws in the step that moves its token there, an end event behind a fork
throws in the fork's own step, before any sibling branch has subscribed.

**Loop guard.** A broadcast thrown by a workflow stores the throwing token's chain
count plus one in `AutomaticActivationCount`; one thrown through the API stores 0.
A delivery gives the receiving token the broadcast's count at the three places it
used to reset it: a non-interrupting boundary's sibling token, the host token that
`InterruptBoundaryHostAsync` moves onto an interrupting boundary, and the advance
from the event. The count also follows the work where it changes tokens or
instances, for every definition: `ResumeConditionalWaitsAsync` and the routing
drain take the count of the step whose values were written, so a conditional
boundary's branch or interrupted host continues it and a released conditional
catch takes the greater of its own and that count; a person's action, a message,
and an administrative variable update pass 0, so they start a new chain. A
conditional boundary already true when its host is entered continues the entering
token's count, and the conditional events an automatic multi-instance body's writes
wake continue the body token's. A call activity's child
starts at the calling token's count (the `callStart` job carries it, and entering
the call counted one activation), and `callResume` gives the parent's token the
greater of its own count and the count of the child's last token; a multi-instance
call item's result does the same for the body token. A new way to
create or wake a token must hand the count over in the same way, or a loop through
it is never counted. A throw does not change the throwing token's own count.

**Records and analyses.** The broadcast keeps `ThrowerInstanceId` (a plain column,
no foreign key), `ThrowerNodeId`, and `ThrowerNodeName`; the DTOs return them as
`thrownByInstanceId`, `thrownByNodeId`, and `thrownByNodeName`, and a receiver's
`signalReceived` payload adds `thrownByInstanceId` and `thrownByNodeId`. A managed
client never sees such a broadcast. The broadcast outlives its thrower. The
`signalThrown` rows carry no action ID, so claim and assignment inheritance ignore
them. No token rests on either event and no job or subscription names one, so a
version change adds no blocker and the graph analyses need no case; the
shared-variable access plan of both types is empty. No job kind, completion
reason, route, or lifecycle event type is added; an instance that ends at a signal
end event is captured as one that ends at a plain end event.

### Signal start events

A `signalStartEvent` is an entry (`BpmnFlowNodeTypes.IsEntry`, pass-through, not
`IsStart`, so no request, call, or message start selects it) whose `signal` holds
a name and typed `outputMappings` that declare its start variables.
`EntryEventRules` (`Flowbit.Shared`) is the one place that knows where an entry
declares its start variables (`variables`, `message.outputMappings`, or
`signal.outputMappings`) and its noun; validation and the engine read it instead
of branching on the type. `SignalEventRules.StartProblems` gives the name, a scope
or payload, and a name an earlier start already starts on, and
`ThrowProblems` ends with the self-start rule: a throw whose scope includes the
definition's own family cannot throw a name its signal start starts on. The editor
mirrors both (`SignalStartFixtures`).

- **Listening.** `signal_start_subscriptions` holds one row per family and name
  while the family's published default has a signal start with it. Only
  `WorkflowDefinitionRepository` writes it, in the four operations that change a
  family's default (`AddAsync` of a first version saved as published,
  `SetPublishedAsync` on the default, `SetDefaultAsync`, and `DeleteAsync` of the
  default). Each locks the family's rows `FOR UPDATE` right after the exclusive
  family lock (`LockSignalStartsAsync`), then makes them equal the new default's
  starts (`SyncSignalStartsAsync`, from `SignalEventRules.SignalStarts`), updating a
  persisting name's row in place; a deletion syncs before it deletes the version,
  because the rows reference it. A new operation that changes a default must do
  the same. No Worker reconciles the table.
- **Freeze.** For a family or all-workflows scope, `FreezeDeliveriesAsync` runs a
  second `INSERT ... SELECT ... FOR SHARE OF s` over the rows after the waits, with
  the allowance the waits left, and returns both counts. The share lock makes an
  operation that changes the default wait for a throw in flight and then see its
  pending delivery. Business-key and instance scopes run no second statement. The
  writer stores `StartDeliveryCount` and a `startCount` per family.
- **Delivery.** `DeliverSignalAsync` hands a `start` delivery to
  `StartFromSignalAsync` (`WorkflowEngineService.SignalStarts.cs`): the shared
  family lock, then the delivery row, then the family's current published default
  and its start on the name (none: `skipped`, `subscription_ended`), the entry
  checks every start runs, the mappings through `ResolveStartMappings` in a context
  without an instance (a failure is `SignalPayloadException`), and
  `CreateStartedInstanceAsync`, which the message start shares: business-key claim,
  instance as the actor `signal`, the first token at the broadcast's
  `AutomaticActivationCount`, variables, a `signalReceived` history row with
  `eventKind` `start`, and routing with `forceDurableActivities`. The routing
  step leaving the start records note and traversal kind `signalStart` and the
  visit's reason `signalReceived`. `CompleteStartDeliveryAsync` then records the
  instance, version, and node. Once the start has read the family's default,
  every outcome without an instance throws `SignalStartOutcomeException` with
  that version and start event: a payload that fails a mapping (`failed`
  `signal_payload_invalid`), a duplicate business key (`skipped`
  `business_key_conflict`), and a conflict or a refused start (`failed`
  `signal_delivery_rejected`). The processor records it after the start's
  transaction rolls back, through `CompleteStartWithoutInstanceAsync`, so the
  row names the version its description is about. A start skipped because the
  family no longer starts on the name keeps the version the throw froze. Routing
  from a start runs script and service tasks as Worker jobs, so a task's own
  failure text never reaches a start delivery.
- **Retry.** `RetryFailedDeliveriesAsync` moves a failed start to the version and
  node of its family's subscription, share-locking it, or ends it as `skipped`
  when the family no longer listens; a retry that leaves nothing pending only
  recounts.
- **Invariants.** A start delivery locks no existing instance and never the
  broadcast. A throw waits for no instance; it can wait for one publish, default
  change, or deletion of a listening family. A definition whose only signal event
  is a start runs no signal statement in an instance transition
  (`HasSignalWaits` is false and it throws nothing).

### Signal catalog

The signal catalog (EVENT-04F) gives a signal name a description, a closed payload
contract of typed fields, `throwRoles`, `allowClients`, and `allowWorkflows`.
Settings administrators manage it through `/api/signal-catalog`
(`SignalCatalogEndpoints`, `SignalCatalogService`, `SignalCatalogRepository`) and the
**Signal catalog** page; catalog readers (a JWT role from `Settings.RequiredRole`,
`Signals.RequiredRole`, or `Workflow.RequiredRole`, or a client with
`signals.read` or `signals.throw`) use the `SignalCatalog.Read` policy
(`SignalCatalogReadRequirement`). Contracts are in the
[API reference](../docs/api-guide.md#signal-catalog) and the
[node reference](../docs/node-reference.md#signal-catalog-checks).

- **Rules.** `SignalCatalogEntryRules` (`Flowbit.Shared`) owns the entry limits,
  normalization, messages, type words, and field lists, so the page checks a form
  before any request; `SignalCatalogModes` parses `Signals.CatalogMode` (anything
  but a trimmed `required`, in any casing, is `optional`).
  `SignalCatalogContract` (`Flowbit.Service`) is the only check: `PayloadProblem`
  for an API throw, and `FindDefinitionProblems(definition, entries, mode, stage,
  onlyName)` with the stages `Draft`, `Publication`, and `Reactivation`, which
  marks each problem as a save or publication problem. A field accepts exactly
  what `TypedOutputValueValidator` accepts for a mapping of its type.
  `SignalCatalogAccess` decides who may throw, cancel, or retry a cataloged name
  and computes `canThrow`.
- **Invariants.** (1) Every live version, a published one or one with a running
  instance, fits its entries. (2) Runtime never reads the catalog: no delivery,
  start, workflow throw, timer, job, or Worker pass touches its tables. (3) One
  transaction advisory lock per name,
  `pg_advisory_xact_lock(hashtext('signal-name'), hashtext(name))`, taken before
  any runtime row: definition saves and publications take it shared for each
  name, in ordinal order, after the family lock and before
  `LockSignalStartsAsync`; a reactivation commit takes it shared for the expected
  version's names before it locks the instance; an API throw takes it shared for
  its name inside its transaction; a catalog write takes it exclusively, then the
  entry row `FOR UPDATE`. No transaction takes a name lock while it holds a
  runtime row, and a catalog write waits for nothing taken after a name lock. (4)
  Definitions without signal events run no catalog statement. (5) Messages name
  the signal, node, field, and types, never a value. (6) Names compare exactly.
  (7) Catalog text is data: Razor encodes it and the editor sets it with text
  properties.
- **References.** `WorkflowDefinitionRepository.AddAsync` writes one
  `workflow_definition_signal_names` row per signal event with a valid name
  (`PersistSignalNamesAsync`), cataloged or not; a definition never changes, so
  publication writes nothing. `AddSignalCatalog` backfills the rows from stored
  definitions. Definitions inserted directly into the database get none, so a
  catalog write cannot see them.
- **Definition checks.** `WorkflowDefinitionReadinessChecker`
  (`FindSignalCatalogProblemsAsync`, `ValidateSignalCatalogAsync`) checks without
  locks: `Draft` or `Publication` on create and update, `Publication` on publish
  and set default. `EnforceSignalCatalogAsync` repeats the check authoritatively
  in `AddAsync` (stage from `isPublished`) and `SetPublishedAsync(true)`, right
  after the family lock: shared name locks, `GetManyAsync`, the mode only at
  publication and only when a name has no entry, then the first problem as a
  `WorkflowDomainException`. `SetDefaultAsync` keeps only the readiness check,
  because it accepts only published versions. `WorkflowAiAuthoringService` and
  `POST /api/workflows/validate` add the `Publication`-stage problems as save or
  publication blockers by their flag; the agent's own tools never see them.
- **Reactivation.** `AddSignalCatalogReactivationBlockerAsync` adds
  `signal_catalog_mismatch` with the first `Reactivation`-stage problem (mode
  `optional`), and the commit takes the version's shared name locks
  (`LockReactivationSignalNamesAsync`) before `GetInstanceForUpdateAsync`.
- **Catalog writes.** Create, update, and reactivate run
  `FindDefinitionProblems` at the `Publication` stage, limited to the candidate's
  name (`onlyName`), over the live versions found through the references table,
  in pages of 50, stopping once a sixth problem shows there are more; any problem
  is a `WorkflowConflictException` naming at most five. `PreviewAsync` runs the same
  check without a lock and returns up to 200. Archive counts five blockers
  (`GetUsageCountsAsync`: published and running versions, active waits, family
  starts, delivering broadcasts) and refuses while any is nonzero. Archiving an
  archived entry and reactivating an active one return it unchanged before the
  fence is compared. `UpdatedAt` is truncated to microseconds and moves forward on
  every write.
- **Throws, cancel, retry.** `SignalBroadcastService.ThrowAsync` runs
  `CheckCatalogForThrowAsync` after the idempotency replay and before
  `CountOpenAsync`: the shared name lock, the entry, the mode only for a name
  without an entry, then archived (`400`), `SignalCatalogAccess.Refusal`
  (`WorkflowForbiddenException` with code `signal_catalog_forbidden`, `403`), and
  `PayloadProblem` (`400`). The request hash is unchanged, so stored keys replay.
  `PayloadProblem` refuses a null field, optional ones included, because a
  receiver's mapping refuses null unless its target is nullable; the matching
  publication rule makes an optional payload entry whose variable can be null
  (`CallSourceDeclaration.MayBeNull`) set `required`.
  Cancel and retry read the entry without a lock after the broadcast is found
  visible: retry refuses an archived name and follows the throw rules for
  everyone; cancel skips the check for its thrower (same `ThrownByKind` and
  `ThrownBy`) and ignores the archived status.
- **Hosted editor.** `workflow-editor-host.js` passes the optional
  `signalCatalog` capability (`entries()`, `entry(name)`) beside `timerSchedules`;
  `WorkflowEditor.razor` answers through `GetSignalCatalog` (active entries in
  pages of 200, at most 1,000 summaries with 120-character descriptions and no
  fields) and `GetSignalCatalogEntry` (`ok`, `missing`, `forbidden`, or
  `unavailable`). The list reply can reach about 290 KB at 1,000 entries with
  100-character names and 120-character descriptions. The editor keeps replies in
  per-mount state outside the model, history, saved baseline, and AI snapshots,
  and its save validator does not check the catalog.

Mixed API replicas are unsupported: an older replica publishes, reactivates, and
throws without the catalog, and saves versions without references. See
[deployment](../docs/deployment.md#signal-events).

## Instance-wide flow evidence (`FlowInfo`)

Definitions can query fixed-size, instance-lifetime summaries for a sequence
flow. NCalc uses a literal flow id and property path:

```text
FlowInfo(201, 'actions.count')
Contains(FlowInfo(201, 'actions.last.userRoles'), 'Manager')
FlowInfo(201, 'traversals.last.kind')
FlowInfo(201, 'all')
```

Supported paths are `all`; `actions.count`; `actions.last.user`, `userRoles`,
`occurredAt`, `kind`, or `values`; and the equivalent `traversals.*` paths.
`all` returns this shape (an unused known flow has zero counts and null `last`
values):

```json
{
  "flowId": 201,
  "actions": { "count": 1, "last": { "user": "alice", "userRoles": ["Manager"], "occurredAt": "...", "kind": "userTaskAction", "values": {} } },
  "traversals": { "count": 1, "last": { "user": "alice", "userRoles": ["Manager"], "occurredAt": "...", "kind": "userTaskAction", "values": {} } }
}
```

JavaScript script tasks use the same read-only shape through
`execution.getFlowInfo(201)`, for example
`execution.getFlowInfo(201).actions.last.userRoles`.

`actions` count explicit actor selections; `traversals` count token movement.
A normal user-task selection and a parent multi-instance interrupt are both; a
multi-instance child vote is action-only; its aggregate winner/default is
traversal-only; and automatic routing is traversal-only. The last evidence
snapshots the validated actor and all their roles at action time, so a directly
following gateway can route on the role of the user who selected the flow.

An `asyncAfter` user task defers the traversal to its durable continuation. A
normal selection records its action when the task completes; a multi-instance
aggregate winner/default records nothing at that point. The continuation then
records exactly one traversal, kind `userTaskAsyncAfter` or
`multiInstanceAsyncAfter` (`administrativeAction` for an administrative
selection), correlated with the completed user task and, for multi-instance
work, its execution. `traversals.count` therefore advances by one per
continuation.

`FlowInfo` is allowed in non-default Exclusive, Inclusive, and Complex outgoing
conditions, multi-instance completion conditions, NCalc script assignments, and
JavaScript script tasks. It is not available in Complex activation conditions,
user-action visibility conditions, assignee/cardinality
expressions, or variable/output/header validation. `CountFlow` and `PercentFlow`
are unchanged and remain scoped to the current multi-instance execution.

Each recorded event appends to the audit ledger and transactionally updates one
summary row per instance/flow. Runtime expressions load summaries once and do
not scan or load detailed history, so evaluation cost does not grow with loops
or multi-instance fan-out. Definitions that do not reference `FlowInfo` skip the
summary query and write no occurrence or summary rows. The additive migration
does not backfill or guess old events; existing instances expose only evidence
recorded after deployment.

Earlier releases recorded an ordinary (non-administrative) async-after
continuation's traversal twice, the second row without task correlation.
Occurrence and summary rows already written that way are not rewritten: an
affected instance keeps the extra traversal in that flow's `traversals.count`
and occurrence history, and only continuations processed by an upgraded Worker
count once. Earlier releases also rejected, for a definition using `FlowInfo`,
the child action that decided a multi-instance outcome which does not traverse
immediately (an `asyncAfter` parent, or a host a conditional boundary
interrupted in the same batch). That action now commits and records no
aggregate occurrence.

## Call activities

A `callActivity` starts a child instance of another workflow family and rests until a durable result is delivered. Authoring is in the [node reference](../docs/node-reference.md#callactivity), integration in the [developer guide](../docs/developer-guide.md#call-another-workflow), and rollout in [deployment](../docs/deployment.md#call-activity-rollout).

**One existing instance per transaction.** A transaction locks the runtime rows of at most one existing instance. The only second instance it may touch is a child it is creating, which no other transaction can see yet. Cross-instance jobs are messages: `callResume` belongs to the child's rows and `callCancel` to the parent's, each names its invocation in `CallInvocationId`, and processing one locks only the receiver. No row written by one side holds a foreign key to the other side's instance or token, because a foreign-key check would wait on a `FOR UPDATE` lock held by the other side.

**Row ownership.** `call_activity_executions` rows are written only under the parent's instance lock, and `call_activity_results` rows are written once under the child's lock and never change. Each side reads the other without locking. Stored states are `queued`, `running`, `completed`, `failed`, and `cancelled`; `resultReady` is a read projection of `running` plus a result row. `failed` means a failure was delivered, and `cancelled` means the parent activation abandoned the call, which differs from a child cancelled on its own.

**Admission.** Depth is exact because it is immutable. Reserved unsettled calls are counted under the entering instance's lock, including this transaction's own, so the open-call limit is a soft threshold rather than an exact quota. A call blocked before admission has `CapacityReserved = false`, no child, and an incident; its retry repeats admission. An admitted retry reuses its slot. Every settlement clears the flag atomically, and every call entry counts against the automatic-activation guard, even when delivery follows a person's action. The child's first token starts at the calling token's count, and delivery gives the parent's token the greater of its own count and that of the child's last token. That includes an entry its boundary catches, which creates no job: at the limit it falls through to the guard's incident, and the retry reaches the boundary from `callStart`.

**Phases.**

1. *Entry*, in `ResolvePassThroughAsync`: capture inputs, check admission, persist the queued invocation, set the token's `callStart` wait, and enqueue `callStart`, all in one commit. A failure takes the boundary in this transaction, or opens an incident without reserving.
2. *Creation*, in `ProcessCallStartJobAsync`: take the target family's shared lock, then the parent's locks, and recheck that the invocation is still queued. Resolve the published default, repeat the contract and readiness checks, and call `StartInstanceCoreAsync` with the fixed actor, the ambient transaction, and forced durability, so the pass runs no external call while holding the parent's locks. The invocation is linked right after the child's insert and before routing, so a child that ends in this pass already has its link. A start failure rolls back the whole transaction, then applies the failure in a new one.
3. *Terminal capture*, in `SetInstanceTerminalStatusAsync`: every path that ends an instance goes through this coordinator. If the invocation is unsettled, it writes the result row and enqueues one `callResume` on the child's rows through `jobs.EnqueueAsync`, so a busy parent cannot roll back a child's completion. Invalid outputs are captured as a `call_output_invalid` outcome and never roll back the child. If the invocation is already settled, the child writes no result and closes any incident on its `callCancel` job, because nothing is left to stop.
4. *Delivery*, in `ProcessCallResumeJobAsync`: take the parent's locks, validate the whole frozen overlay against the effective values, because a target's rule may read a shared alias, write one batch attributed to the call visit, settle, and route on with forced durability. A failing boundary write or downstream route rolls delivery back and keeps the result for normal job recovery. A settled invocation or a terminal parent completes the job as stale.
5. *Abandonment*, in `AbandonCallsForTokensAsync`: `CancelDurableWorkForTokensAsync` is the shared hook for instance cancel, terminate, fault, scoped interrupt, join cancellation, and administrative actions. It settles the tokens' unsettled calls as `cancelled` and enqueues `callCancel` for each child through `jobs.EnqueueAsync`, so a parent at its job cap can still be cancelled. It also closes any incident on the call's `callResume` job, because nothing is left to deliver. `CancelCallMessageIncidentAsync` writes only job, attempt, and incident rows, so neither closure touches the other instance's runtime rows. The other direct callers of `CancelOtherJobsByTokenIdsAsync` host only timer and conditional nodes, and a test pins that.
6. *Cascade*, in `ProcessCallCancelJobAsync`: take the child's locks, bypassing the fence, and cancel it without its `cancelRoles` check, because the decision was authorized on the parent. That passes through the same hook, so the cascade continues one job per level.

**The call fence.** After locking an instance with a non-null `CallRootInstanceId`, `GetInstanceForUpdateAsync` reads its complete chain of incoming invocations in one recursive query without locks, following persisted `CallDepth` bounded by the supported maximum of 32, never the configured `MaxDepth`. A valid chain containing a `cancelled` invocation throws `WorkflowCallFenceException`: commands return `409` and jobs complete as stale. A missing link, cycle, truncation, or inconsistent root or depth throws `WorkflowCallChainException`, which fails closed and opens a `job_invariant_violation` incident on a job. `callCancel` and instance cancellation bypass the fence. Roots skip the query, so instances outside a call tree pay nothing. Because the read takes no lock, a transition already in progress may commit just after the parent's cancel, and its result is discarded at delivery. Instance detail reads the same chain for a descendant below a direct child, to report `parentCall.cancellationInProgress`, and reports false rather than failing the read on an invalid chain.

**Reads and stored text.** Reads that only describe a call select its columns without the captured contract and values, which can reach a mebibyte, and use `GetSummaryByChildAsync` rather than `GetByChildAsync`. Call and job failure text goes through `UnicodeText.Limit`, which counts Unicode characters the way PostgreSQL does. Cutting by UTF-16 length can split a surrogate pair, and the driver then refuses the whole write, which would wedge the call.

**Identity and limits.** Child start, `callResume`, and `callCancel` use `CallActivityActor()`, the fixed system actor `callActivity`, with no job-payload actor. Unsettled calls block version changes on both sides, a linked child cannot be reactivated, and a root can be reactivated only once its calls have settled and its descendants have stopped. Definition rules live in `CallActivityRules` and `WorkflowDefinitionValidator`, and cross-definition checks in `WorkflowDefinitionReadinessChecker`. The shared-variable lock-order proof treats a call as a durable resting boundary, and delivery as the start of a new segment.

**Retained identity.** The invocation row is the relationship and outlives history retention. Only its captured values can be cleared, after settlement. A fresh activation ID, not a node-execution reference, is the ownership fence, so pruning history cannot affect it.

## Lifecycle webhooks

Outbound lifecycle webhooks (INT-01) deliver committed transitions to external receivers. Receivers follow the [developer guide](../docs/developer-guide.md#lifecycle-webhooks), administrators the [UI guide](../docs/ui-guide.md#lifecycle-webhooks) and [API reference](../docs/api-guide.md#lifecycle-webhooks), and operators [deployment](../docs/deployment.md#lifecycle-webhooks).

**Capture is in the database, not the engine.** Deferred constraint triggers on `workflow_instances`, `user_tasks`, `workflow_incidents`, and `user_delegations` (`capture_*_lifecycle()` in the `AddOutboundLifecycleWebhooks` migration), and on `signal_broadcasts` (`capture_signal_broadcast_lifecycle()` in `AddSignalBroadcastLifecycleEvents`), derive events from `OLD`/`NEW`, match active subscription revisions, and insert `lifecycle_events` with the exact body bytes. Runtime C# code never describes events, so every API, Worker, raw-SQL, set-based, and `ON CONFLICT DO NOTHING` path is covered by construction. **A new lifecycle status, source column, or source table must update these capture functions**; tests in `LifecycleEventCaptureTests` pin the catalog rules. A new job kind must be classified in `LifecycleEventCaptureTests`, and listed in `capture_workflow_incident_lifecycle()` when its incidents have no authored node. Every string a body copies is bounded by its column, and an incident's node external id longer than the 300 characters a running node can hold is reported as null rather than truncated.

- **Signal broadcasts (EVENT-04D, EVENT-04E).** `signalBroadcast.completed`, `signalBroadcast.completedWithIssues`, `signalBroadcast.cancelled`, and `signalBroadcast.expired` are raised for each committed change of a broadcast's `Status` to that value, whichever writer made it: a delivery job's recount, `SetRecipientsAsync` for a throw that froze no recipient (in the throwing step's transaction for a workflow), a cancel, a retry that leaves nothing pending, an expiry's settle by a delivery job or the Worker's sweep, and the raw-SQL `ReconcileExhaustedSignalBroadcastsAsync` of a lost lease. `AddSignalBroadcastExpiry` replaced the function to read `ExpiredCount` and append `,"expiredCount":n` to the `expired` body only, so the three earlier bodies are unchanged. The `WHEN` clauses skip a recount that keeps the status and a change back to `delivering`. At commit the function reads the row again by its primary key, without `PayloadJson`, so the event carries the counts the transaction commits (a cancel writes its status before it recounts), and a replaced status or a deleted row raises nothing. The envelope's family and instance are the scope's, so a broadcast to all workflows matches only subscriptions without a family. **A new broadcast status must extend `capture_signal_broadcast_lifecycle()`, `LifecycleEventCatalog`, and `SignalBroadcastLifecycleEventTests` together**; until then the function ignores it. A broadcast that stays `delivering` behind a job incident raises nothing.
- **Capture configuration.** The canonical `Webhooks.CaptureEnabled` engine setting stores lowercase `true`/`false`; database guards reject alternate keys, invalid values, and deletion. Settings administrators edit it through the existing page/API, while SQL operators retain `set_lifecycle_event_capture(boolean, text)`. A database audit trigger records one management audit event per actual toggle. API metadata-only saves still advance `UpdatedAt`/`UpdatedBy`; unchanged SQL helper calls do nothing. Capture catalog `changedAt`/`changedBy` mean the latest setting edit. `ConsolidateLifecycleCaptureSettings` removes the former singleton table and requires a coordinated upgrade; see [rollout](../docs/deployment.md#rollout).
- **Commit semantics.** Column lists and `WHEN` clauses decide at row-change time whether a call is queued, so unrelated updates queue nothing. Queued calls run at commit in change order, after rows written later in the transaction (node executions) exist, and read the definition applying at commit. Rollback, savepoint rollback, an unchanged update, capture off, `SET LOCAL flowbit.lifecycle_events = 'off'`, or no matching target store nothing. A trigger failure fails the source commit.
- **Locks.** Capture runs after every runtime lock its transaction takes and takes none itself; it reads subscription rows without locks and has no foreign keys to them. Management, dispatch, and cleanup never lock runtime rows. Webhook rows locked together follow subscription → dispatch state → signing key → delivery → attempt. Fanout locks its batch of events, then share-locks their subscriptions before reading their state, so it waits for an archive in progress and never leaves a pending delivery behind a settled archive. Call activities keep their one-existing-instance-per-transaction rule: parent and child events belong to their own transactions.
- **Recipients.** `RecipientUserIds` holds internal canonical recipients for the planned notification center (UI-13), which will add its own internal target to `lifecycle_capture_wanted` and `lifecycle_event_targets` and must reauthorize access before showing anything. They never reach external bodies or delivery reads.

**Delivery is a separate queue in the Worker.** `LifecycleEventFanoutService` creates one delivery per captured target in the same transaction that marks fanout complete (no highest-seen cursor, because commits arrive out of order), settles archived subscriptions in bounded batches, recovers expired leases as `outcomeUnknown`, and retires key material. `WebhookDispatcher` acquires leases fairly (least-recently-acquired subscription first) up to each subscription's `MaxConcurrency` under its dispatch-state lock, records a send intent before network I/O, signs with `StandardWebhookSignature`, sends through `WebhookHttpTransport` with no database connection held, and finalizes only while the lease token, generation, and expiry still match, retrying a failed finalize briefly so a brief database failure does not resend an accepted request. Prepare-send and finalize compare the expiry with the database clock read once the delivery row is locked, so a lease that ends during a lock wait can neither start a send nor record an outcome. Prepare-send drops a key revoked or expired since it was loaded, and releases the lease after a rotation so the new current key signs. A paused or backing-off subscription is selected only through a due test, and the next wake comes from each eligible subscription's earliest delivery, a test, or a backoff end, so a held backlog is never scanned; due work that cannot be acquired waits a full poll. Webhook work never uses `workflow_jobs`, never cancels with an instance, and never opens workflow incidents. Its own pool (`WebhookDataSource`, one connection per send plus four by default) and send concurrency keep dead receivers from starving workflow jobs.

- **Budget and backoff.** `WebhookRetryPolicy` owns status classification, the retry schedule (12 sends within 72 hours of a generation's first send intent), `Retry-After`, and receiver backoff: five retryable outcomes, single probes, a one-hour cap, and an automatic pause after 72 hours. Only a probe sent after backoff began doubles it, and a backoff with no probe for over an hour starts again instead of pausing. Chosen times are persisted, never recalculated on restart.
- **Security.** `WebhookDestinationPolicy` applies the same save-time and connection-time SSRF rules in the API and Worker. Secrets are protected by `DataProtectionWebhookSecretProtector` with the certificate-wrapped `Flowbit.Webhooks` ring in `webhook_data_protection_keys`; it never falls back to machine-local or ephemeral keys, and a host whose certificates cannot unwrap every ring key is unavailable rather than letting Data Protection add a key it can read. Temporary unavailability releases a leased delivery unspent; a secret that cannot be decrypted after reloading the ring fails as `signing_unavailable`.
- **Readiness.** `WebhookTelemetry` tracks each loop (fanout, dispatch, delivery, signing) separately, so one that keeps failing keeps `/health/ready` degraded even while another succeeds.
- **Retention.** `webhookDeliveries` and `lifecycleEvents` are retention categories (below). They never touch runtime rows or `HistoryPrunedAt`.

## Durable async work and timers

`task`, `serviceTask`, `scriptTask`, and `userTask` support `asyncBefore` and
`asyncAfter`. A multi-instance user task applies those flags to its parent
execution, not to every child item. A multi-instance service or script task
requires `asyncBefore`, whose job initializes the body; each item then runs as its
own `multiInstanceItem` job, and `asyncAfter` runs once after the result is
published (see [automatic multi-instance activities](#automatic-multi-instance-activities)).
Conditional catches may use
`conditional.deliveryMode: "durableAsync"` to enqueue control work, and signal
catches and boundaries are always reached through `signalBroadcastDeliver` jobs (see
[Signal events](#signal-events)). Definitions
may also use
`timerStartEvent`, `intermediateTimerCatchEvent`, and `timerBoundaryEvent` with
exactly one ISO-8601 `timeDate`, `timeDuration`, or `timeCycle` schedule, or, on
a timer start only, a [cron schedule](#cron-timer-starts). On a
catch or boundary, `timeDate` and `timeDuration` may be NCalc expressions (see
[expression timers](#expression-timers)).
Timer boundaries may be interrupting or noninterrupting and may recur.

The worker leases bounded work with PostgreSQL `FOR UPDATE SKIP LOCKED`.
Workflow mutations still use the instance-first runtime lock order and verify
the job lease generation, token activation, wait phase, and subscription before
committing. Service calls and JavaScript execution happen between short staging
and finalization transactions, so the external/CPU-heavy body holds neither an
instance lock nor a database transaction. Output targets use variable-version
conflict detection; a concurrent write opens an incident instead of silently
overwriting it.

A conflict ends a job quietly only when the job is stale, meaning it has lost its
work. While its token still waits on it, or its timer boundary still has that
occurrence to fire, nothing else can move that work, so the job opens a
`job_conflict` incident instead (`JobStillOwnsItsWorkAsync`). A write to an
archived shared key is one cause. A running instance or published definition
blocks the archive, but an older instance reactivated after its key was retired
can still reach it. A manual retry runs the job again, including a REST call, so
correct the cause first.

A REST service task may have up to eight error boundaries with HTTP status
matchers (`ErrorBoundaryMatchRules`). A failed outcome carries its usable status
(`TaskExecutionOutcome.HttpStatusCode`, null for status `0`, statuses outside
`100..599`, preflight failures, and scripts), and selection runs once per failed
attempt: exact status, then range, then catch-all. The persisted
`ServiceTaskResult` is the only input on a durable resume, so an old staged
result needs no change and no call is repeated. `boundaryFirst` routes a match
at once and retries a failure with no match; `retryFirst` retries first and
routes on the final attempt's result. Ambiguous stored data throws rather than
choosing: `WorkflowDomainException` in a synchronous transition, and
`WorkflowJobInvariantException` in a job, because a domain failure would be
retried and repeat the external call. The job snapshot and output fence cover
the error variables of every boundary on the host, since the result is not yet
known, so a write to an unselected boundary's variable still conflicts.
`HttpServiceTaskInvoker` treats `IOException` as a transport failure, so a
connection lost mid-body keeps the received status.

Worker defaults are eight total slots, six activity slots, and four concurrent
activity jobs per instance. Two slots therefore remain available for
timer/control work. Activity jobs are script and service tasks, signal
deliveries, and batch jobs; control jobs are timer firings and other short engine
steps. A lease round takes control jobs first, except that it takes activity jobs
first while fewer of them run than `FlowbitWorker:GuaranteedActivityConcurrency`
says: unset, half of the activity slots rounded up, three at the defaults. The
option holds no slot empty, and 0 keeps control jobs first in every round. Under
a backlog of both classes a Worker at its defaults therefore runs three activity
jobs and five control jobs.

One round reads the candidates of both classes in one batch, chooses one job for
each fairness key in memory, leases the chosen jobs in a second batch, and
commits: four round trips whatever it leases, because a dispatcher runs one round
at a time and a finished job's slot stays empty until the next round ends. The
statement for queued jobs ranks the first due jobs in queue order and ranks every
due job only when those hold fewer fairness keys than the round asked for, so its
cost does not grow with a backlog. It finds the instances already at
`MaxPerInstance` once, and runs with sorting turned off, so that PostgreSQL reads
the queue's index in order even after a backlog has left that index sparse.
`LeaseRoundComparisonTests` compares a round's choice with the round it replaced.
A change of a leased job's state is saved in the transaction that locked the job,
without Entity Framework's automatic savepoint, as every save is since phase 5 (see
[Storage](#storage)). A savepoint left the replaced row version with a multixact,
whose index entries PostgreSQL never marks dead during a scan, so every round read
the entry of each job that had left `running` until the job table was next vacuumed.

PostgreSQL notifications are wake-up hints; one-second
polling remains authoritative, a finished job immediately wakes its dispatcher
to refill the slot, and an idle dispatcher shortens its backoff to the next
persisted due or lease-expiry deadline. Calls have at-least-once
external semantics and receive stable `sys.jobId` and `sys.jobAttempt` values,
so downstream services should use `sys.jobId` as an idempotency key. If
finalizing a captured result fails unexpectedly, the worker retries the
finalization after a five-second, database-timed delay and never repeats the
call. Durable job payloads keep only the caller claims that
`WorkflowContext:AllowedClaims` names resolve to on the enqueuing host.

Stopping a worker ends acquisition while running jobs keep their leases and may
finish within `FlowbitWorker:ShutdownDrainSeconds`. Jobs still running after
that window are cancelled and their leases released, so another replica
recovers them immediately instead of after lease expiry; their attempts record
the failure code `workerShutdown`. A worker whose build
contains migrations the database lacks stays not ready and processes no
durable work, timer-start reconciliation, or retention until they are applied.

Durable automatic activity lineages are bounded by the shared engine setting
`Workflow.Async.MaxConsecutiveAutomaticActivations` (default `1000`; missing,
invalid, or nonpositive values use that default). The 1,001st consecutive
automatic `task`, `serviceTask`, or `scriptTask` activation is persisted as an
`automatic_loop_limit` incident before its body can run. User-task actions,
multi-instance completion, message delivery, and timer triggers start a fresh
allowance. A conditional event that an automatic step wakes, a call activity's
child and the parent it returns to, and a delivery of a signal that a workflow
threw continue the chain instead (see the
[signal loop guard](#signal-throw-and-end-events)). An administrator can retry the
incident to queue the same stable job as activation one of a new allowance.

The Blazor **Operations** page and `/api/jobs` / `/api/incidents` resources
default to the `admin` role. Override the comma-separated global role list with
the `WorkflowJobs.RequiredRole` engine setting. Job, incident, and attempt
collections use opaque keyset cursors; their list rows intentionally exclude
snapshots, result payloads, stack traces, and embedded attempt collections.
Instance summaries expose only grouped open/queued/running/incident counts and
the nearest due time.

For an additive rollout, first deploy the schema and API with
`WorkflowDurableProcessing:PublicationEnabled=false`. Draft definitions may
still be saved, but publishing or making an async, timer, or durable-conditional
definition the default is rejected. Start at least one worker and confirm
`/health/ready` returns 200, which requires every migration in the worker build
and a successful durable-queue query, then set the gate to `true`.
Existing definitions and running instances remain synchronous and require no
backfill.

Standard .NET meters publish worker and engine signals under `Flowbit.Worker`
and `Flowbit.Runtime.Jobs`. They include queue depth/age, timer lateness,
acquisition and instance-lock wait latency, lease loss, retries, finalization
retries, output conflicts, incidents, and cleanup volume. The worker also
exposes these signals in Prometheus text format at `/metrics`; `/health/live` is
its process liveness probe. These operational endpoints listen on `FlowbitWorker:HealthListenUrl`
(`http://0.0.0.0:8081` by default). Timer-start reconciliation uses one
transaction-scoped advisory leader and processes at most
`FlowbitWorker:TimerStartReconcileBatchSize` workflow families per pass, so
additional replicas provide failover without duplicating the full scan. It only
scans families whose published default contains a timer start or that still
own an open timer-start subscription, and it share-locks those default rows so
runtime writes referencing them are never blocked. Each worker checks an
immutable default version for timer starts once, so later passes read only key
columns rather than definition documents.

### Cron timer starts

A timer start may set `timer.cron` with a required IANA `timer.timeZone`
(see the [node reference](../docs/node-reference.md#cron-schedules)). Ownership
and invariants:

- **Grammar.** `CronScheduleRules` (Shared) owns Flowbit's restricted dialect,
  its field limits, and the calendar-feasibility check over the fixed 400-year
  Gregorian cycle. The editor mirrors it message for message inside its save
  validator span. Only expressions it accepts reach the calculator.
- **Calculator.** `CronTimerSchedule` (Service) is the only reader of the pinned
  Cronos package. It resolves the zone through `IanaTimeZones`, returns UTC
  instants strictly after its reference, accepts a result only within 36,525
  days, and treats no result, an unresolvable zone, or the end of the
  representable range as a scheduling error. Definition validation, the preview
  service, reconciliation, and successor scheduling all use it.
- **Dispatch.** Cron is never a `WorkflowTimerSchedule` with a null interval:
  `WorkflowTimerSchedule.Resolve` throws for it, and
  `ResolveFirstCronOccurrence`/`ResolveNextCronOccurrence` handle it explicitly.
  `TimerScheduleKinds.Cron` is recurring for `IsRecurringMisfire`.
- **First occurrence.** Reconciliation schedules the first occurrence strictly
  after the default's persisted `DefaultActivatedAt`. If that is more than one
  minute late at the pass's captured clock, it schedules the first occurrence
  after that clock instead. The subscription stores `ScheduleKind = cron`, the
  trimmed expression, the zone in `ScheduleTimeZone`, and `Occurrence = 0`.
- **Firing.** `ProcessTimerStartJobAsync` keeps the family → job → subscription
  lock order and its fences, captures the clock once, and either misfires (more
  than one minute late: no instance, successor strictly after now) or starts the
  instance and schedules the first occurrence after the nominal time that is at
  most one minute in the past. Instance creation, the compare-and-swap advance,
  the successor job, and the job completion commit together. `ReadCronSchedule`
  reads the subscription's own expression and zone and requires them to match
  the immutable definition.
- **Never completed.** A cron subscription is only ever advanced or cancelled.
  A missing successor throws, rolling back the attempted start, and the job
  retries into an incident. `CK_timer_subscriptions_cron_not_completed` refuses
  completion in the database as well, which also stops a Worker released before
  cron; `CK_timer_subscriptions_cron_shape` keeps cron rows timer-start shaped
  with a zone and no calendar.
- **Saved times.** A saved `NextDueAt` is never recalculated by restarts,
  reconciliation, missing-job repair, or time-zone data updates; only the next
  successor uses current zone data. `Occurrence` is a fencing generation for
  cron, not a count of matches.
- **Preview.** `TimerSchedulePreviewService` backs
  `POST /api/workflows/timer-schedules/preview` and the zone list inside the
  workflow-administrator group. It reads no definition and writes nothing.

## History and audit retention

Open **Manage → Retention policies** (`/retention`) to configure deployment-wide
retention. The API uses the dynamic `Settings.RequiredRole` permission (default
`admin`). Each category accepts **Keep forever** or a positive whole number of
days. Previewing a draft policy neither saves it nor deletes data. Previews are
bounded, to 10,000 rows a table and 3 seconds, and identify lower-bound counts
when either limit is reached; they count what the next runs would meet, from
each instance table's position.

| Category | Retained data and age reference |
| --- | --- |
| Workflow history | Instance events and flow occurrences, aged from instance finish. |
| Variable history | Superseded instance-variable values, aged from instance finish. |
| Node activity | Terminal node executions, aged from instance finish. |
| Administrative audits | Eligible standalone variable-update/version-change audits, aged from instance finish. |
| Shared-variable history | Revisions aged from instance finish when workflow-linked, otherwise creation. |
| Completed jobs | Terminal unleased jobs without open incidents, attempts, and orphan snapshots. |
| Resolved incidents | Incidents aged from resolution. |
| Settled webhook deliveries | Succeeded and discarded [webhook](#lifecycle-webhooks) deliveries, attempts first, aged from settlement. Pending, retrying, leased, and failed deliveries are protected. |
| Lifecycle events | Fanned-out events that no delivery references, aged from the event time. |
| Signal broadcasts | Finished [signal](#signal-events) broadcasts with their payloads, deliveries, and job links, aged from completion. A broadcast that is delivering or has a pending delivery is protected; deleting one frees its idempotency key. |

The five history/audit policies, the two webhook policies, and signal broadcasts
initially keep data forever. The first upgraded
Worker initializes the operational policies from
`FlowbitWorker:CompletedJobRetentionDays` and `ResolvedIncidentRetentionDays`
(defaults 30/90; bootstrap values must be 1–36,500 days). Subsequent configuration changes use the saved policies;
restarting a Worker does not overwrite them. Use consistent bootstrap settings
on all replicas. Before initialization the UI shows the operational policies as
awaiting the Worker.

`Flowbit.Worker` owns scheduled and manually requested cleanup. **Run now** queues
or joins a durable run using saved policies and respects the same throttling as
hourly runs. The UI server never performs cleanup. A dedicated retention pool
allows at most two connections per process, separate from the runtime pool.
Default Worker limits are:

| `FlowbitWorker` option | Default |
| --- | ---: |
| `RetentionBatchSize` | 250 |
| `RetentionBatchDelayMilliseconds` | 1000 |
| `RetentionIdleDelayMilliseconds` | 5000 |
| `RetentionMaxRunnableJobs` | 100 |
| `RetentionMaxQueueLagSeconds` | 30 |

`RetentionBatchSize` replaces the legacy `CleanupBatchSize` setting.

Cleanup yields to a busy workflow queue, uses short transactions, skips
contended instances, and resumes persisted progress after interruptions. Every
statement has a five-second timeout and a 500 ms lock timeout.

- **Instance history scans.** The workflow-history, variable-history,
  node-activity, and administrative-audit tables are read in finish order from a
  saved position on the coordinator row (`ScanPositionsJson`): the finish time
  and id of the last finished instance each table has dealt with. A batch reads
  up to 20 times `RetentionBatchSize` instances after the position and up to
  `RetentionBatchSize` of their rows, locks the instances that own a row to
  delete (by id, `SKIP LOCKED`), deletes, sets the markers, and moves the
  position past every instance whose rows it read to the end. An instance with
  more rows waits with a row position. Each run takes a fresh cutoff and starts
  where the last one stopped, so it reads only instances that became old enough
  since. The two tables of a category take turns, batch by batch.
- **The revisit queue.** `retention_revisits` holds instances behind a
  position that still need a visit: one that was locked when its scan reached
  it, and one whose row another category's deletion released (a variable row
  that pinned a node visit or an update audit, a shared revision that pinned a
  node visit). Each run takes a table's queue first.
- **Other categories.** Shared-variable history, jobs, incidents, webhooks, and
  signal broadcasts keep their id scans, which retain their cutoff and table
  frontier across runs while the policy is unchanged.
- **Turns.** A category's turn in a run ends after 30 seconds of database work.
  A run that ends with a category at its turn makes the next run due at once;
  otherwise the next run is due an hour after the last one ended. After each
  batch the Worker waits `RetentionBatchDelayMilliseconds` or three times the
  batch's work, whichever is longer.

Manual runs do not bypass limits. Monitor workflow latency and database I/O when
tuning these settings: a separate connection pool does not isolate PostgreSQL
disk work. [How retention keeps up](../docs/deployment.md#how-retention-keeps-up)
gives the measured rate and how to size a period.

Some expired rows remain protected. Cleanup preserves instance/token/task state,
current-variable source history, lifetime FlowInfo summaries, keyed retry
results, message receipts and their history references, and all batch audit
structures. Shared revisions preserve catalog current/value references and
request receipts; retained variable and shared history can also pin node
executions. Retention never nulls a reference to force deletion.

`FinishedAt` records the latest terminal transition independently of ordinary
instance updates. Any actual instance-owned history deletion atomically sets
`HistoryPrunedAt`, after which reactivation is permanently unavailable—even if
the policy is later disabled. Instance and shared-variable details disclose
pruned history. No-op cleanup and job/incident cleanup do not disable reactivation.

Management routes are `GET /api/retention`,
`PUT /api/retention/policies/{category}` with `retentionDays` and
`expectedRevision`, read-only `POST /api/retention/preview`, and
`POST /api/retention/runs`. Policy edits use optimistic revision checks;
coordinator/status records retain bounded current and last-run results.

Apply the additive migration first, then upgrade every API and Worker replica
before enabling the new policies. Existing terminal rows use `UpdatedAt` as a
conservative finish-time backfill. Mixed old/new cleanup Workers are unsupported.
The migration rejects downgrade after any history has been pruned; restoring
the previous schema and its deleted history requires a full database backup.
This feature permanently deletes eligible live-table records; it does not export
archives, configure per-workflow periods, prune running-instance history, or
remove protected batch/retry records.

## Run Locally

Follow the canonical [getting-started guide](../docs/getting-started.md) for
PowerShell and Bash commands, development token acquisition, and an executable
HTTP tutorial. From the repository root, `docker compose up --build -d --wait`
builds and starts PostgreSQL 17, API, UI, and Worker using [compose.yaml](../compose.yaml).
The application Dockerfiles live in their project directories and require the
repository root as build context. The .NET SDK is needed only inside the builds;
the images run on the non-root .NET 10 ASP.NET Core runtime.

This local stack uses Development mode, loopback host ports, matching API/UI JWT
settings, and a persistent PostgreSQL named volume. Database health gates API
startup; the API migrates before its OpenAPI check allows the UI and Worker to
start. See [Docker configuration and lifecycle](../docs/deployment.md#local-docker-compose-stack)
for ports, optional `.env` values, volume retention/reset, and deployment limits.
The getting-started guide also retains the alternative host .NET setup.

For an existing database, use [deployment and migration guidance](../docs/deployment.md)
and the compatibility notes below. Development API startup applies migrations;
it does not import workflow definitions automatically.

The [built-in engine settings reference](../docs/engine-settings.md) owns the
complete persisted-setting inventory, formats, runtime defaults, seed migrations,
and change timing. `SeedDefaultSettings` seeds the original five permission
settings (`admin`) and three execution limits (`1000`), plus workflow-context
`setting.examples.messageClientId` (JSON string `"example-message-client"`) and
`setting.examples.messageCorrelation` (JSON string `"orders:inbound"`). Later
feature migrations seed settings management, shared-variable and local-user
permissions, and the three batch limits; `WorkflowVariableUpdates.MaxBatchInstances`
is seeded by `AddInstanceVariableUpdates`, not `SeedDefaultSettings`.
`ConsolidateLifecycleCaptureSettings` imports `Webhooks.CaptureEnabled` from the
old capture table (fresh installs start disabled), adds nullable `CreatedBy` and
`UpdatedBy` to engine settings, and removes the old table without a compatibility
view. Authenticated creates set both actors; updates preserve the creator and
stamp the updater, including writes through AI-model management. Unknown
historical attribution stays null. These are row metadata, not a full audit log.

Seeds preserve recognized existing overrides. `Authentication.UserIdentityClaim`
and `AiAuthoring.Models` are unseeded; manage the latter only through the AI-model
page/API. Task-distribution credentials and other deployment secrets belong in
`WorkflowContext:Config` or another secret-backed configuration provider.

### Gateway migration rollout

The generic gateway runtime is intentionally incompatible with the retired
parallel-specific schema and JSON vocabulary. For a deployment that predates
`inclusiveGateway`, `complexGateway`, and `scopedInterruptEvent`:

1. Stop every Flowbit API and worker process.
2. Back up anything that must be retained, then reset the `flowbit` schema (or
   recreate the database).
3. Apply the current EF Core migrations to the empty schema.
4. Deploy and start the matching API and UI versions.
5. Re-import workflow definitions using only the canonical gateway node types
   and `scopedInterruptEvent.gatewayRef`.

Do not run old and new binaries against the same database. Legacy
`parallelInterruptEvent`, `parallelGatewayRef`, parallel-specific runtime rows,
and in-flight gateway executions are not migrated.

## Main API

- `GET /api/workflows`
- `GET /api/workflows/{id}`
- `POST /api/workflows`
- `PUT /api/workflows/{id}`
- `POST /api/workflows/{id}/publish`
- `GET /api/workflows/{workflowKey}/callers` (published callers and their compatibility)
- `POST /api/instances`
- `GET /api/instances?status=running` (SQL-authorized, opaque cursor paging)
- `GET /api/instances?includeVariables=true`
- `POST /api/instances/search` (advanced SQL-backed variable search)
- `GET /api/instances/inbox` (actor-scoped)
- `GET /api/instances/inbox?includeVariables=true` (actor-scoped)
- `POST /api/instances/inbox/search` (advanced, actor-scoped)
- `GET /api/instances/{id}/calls` (paged outgoing call activities)
- `POST /api/user-tasks/manage/search` (advanced, assignment-manager scoped)
- `POST /api/task-distribution/workflows/{workflowKey}/tasks/search`
- `GET /api/node-executions` (authorized cross-workflow activity)
- `POST /api/node-executions/search` (advanced authorized activity search)
- `GET /api/node-executions/{id}` (authorized execution detail)
- `GET /api/jobs` (admin by default; opaque cursor paging)
- `GET /api/jobs/statistics`
- `GET /api/jobs/{id}`
- `GET /api/jobs/{id}/attempts` (opaque cursor paging)
- `GET /api/incidents` (admin by default; opaque cursor paging)
- `GET /api/incidents/{id}`
- `POST /api/incidents/{id}/retry`
- `GET /api/instances/{id}`
- `GET /api/instances/{id}/diagram-history` (instance-detail access; grouped retained nodes, traversal counts, and coverage for the current exact version across all runs)
- `GET /api/instances/{id}/flows`
- `POST /api/instances/{id}/claim`
- `POST /api/instances/{id}/unclaim`
- `POST /api/instances/{id}/flows/{flowId}`
- `POST /api/instances/{id}/cancel`
- `GET /api/instances/{id}/reactivation` (workflow-admin eligibility preview)
- `POST /api/instances/{id}/reactivation` (workflow-admin terminal reactivation)
- `PATCH /api/instances/{id}/variables` (workflow-admin raw JSON upsert)
- `POST /api/instance-variable-update-batches/candidates/search`
- `POST /api/instance-variable-update-batches` (`202`, durable preparation)
- `GET /api/instance-variable-update-batches`
- `GET /api/instance-variable-update-batches/{batchId}`
- `GET /api/instance-variable-update-batches/{batchId}/items`
- `POST /api/instance-variable-update-batches/{batchId}/confirm`
- `POST /api/instance-variable-update-batches/{batchId}/cancel`
- `GET /api/user-tasks/manage` (assignment-manager scoped)
- `POST /api/user-tasks/{taskId}/assign`
- `POST /api/user-tasks/{taskId}/unassign`
- `GET /api/task-distribution/workflows/{workflowKey}/tasks`
- `POST /api/task-distribution/workflows/{workflowKey}/tasks/{taskId}/assign`
- `POST /api/task-distribution/workflows/{workflowKey}/tasks/{taskId}/unassign`
- `GET /api/auth/context` (server-resolved workflow actor and roles)
- `GET /api/instances/{id}/administrative-actions` (workflow-administrator discovery)
- `POST /api/instances/{id}/administrative-actions` (immediate audited override)
- `GET /api/multi-instance-executions/{executionId}/flows`
- `POST /api/multi-instance-executions/{executionId}/flows/{flowId}`
- `POST /api/signal-broadcasts` (`202`; `Signals.RequiredRole` or `signals.throw`;
  scope: `workflowKey`, `workflowKey` with `businessKey`, `instanceId`, or `allWorkflows`)
- `GET /api/signal-broadcasts` (optional repeated `thrownByKind`: `user`,
  `client`, or `instance`), `GET /api/signal-broadcasts/{id}`,
  `GET /api/signal-broadcasts/{id}/deliveries` (a client sees only its own)
- `POST /api/signal-broadcasts/{id}/cancel`,
  `POST /api/signal-broadcasts/{id}/retry-failed`
- `GET /api/signal-subscriptions/summary` (users only; optional `businessKey` with
  `workflowKey`, or `instanceId`)
- `GET /api/signal-catalog/entries`, `GET /api/signal-catalog/entries/{name}`
  (catalog readers), and `POST /api/signal-catalog/entries`,
  `PUT /api/signal-catalog/entries/{name}`, `POST .../{name}/archive`,
  `POST .../{name}/reactivate`, `GET .../{name}/usage`,
  `POST /api/signal-catalog/preview`, `GET /api/signal-catalog/uncataloged-names`
  (`Settings.RequiredRole`); see [signal catalog](#signal-catalog)

## Terminal instance reactivation

A caller holding the dynamic `Workflow.RequiredRole` administrator role can
preview and reactivate a `completed` or `cancelled` instance. The preview returns
the instance's current workflow-version and `UpdatedAt` fences, global runtime
blockers, warnings, and distinct eligible user tasks previously visited in that
same immutable version. Faulted or running instances are not supported.

`POST /api/instances/{id}/reactivation` requires `targetNodeId`,
`expectedWorkflowId`, `expectedUpdatedAt`, and a trimmed reason containing 1 to
1,000 Unicode characters. Eligible targets are completed or cancelled normal
node executions for top-level, non-multi-instance `userTask` nodes. Async-before
tasks, branch-scoped visits, unsafe gateway re-entry, currently true conditional
boundaries, dirty runtime artifacts, unresolved durable work, and retained
Complex Gateway state or lineage are rejected, and so is a version with signal
events that no longer fits the [signal catalog](#signal-catalog)
(`signal_catalog_mismatch`). The commit repeats every check under the instance
lock, after the shared locks of the version's signal names, and returns
`409 Conflict` for drift or a business-key ownership conflict.

Reactivation continues the current process state; it does not roll variables or
external systems back. In one transaction the engine reacquires any released
business-key claim, changes the instance to `running`, creates a fresh root
token, user task, node execution and activation fence, initializes normal task
boundaries and ownership inheritance, and requires exactly one stable active
task at the requested node. All prior tokens, work items, executions, jobs,
subscriptions, variables, receipts, FlowInfo summaries, and history remain
unchanged. The engine appends an `instanceReactivated` history row but records no
sequence-flow occurrence because no authored flow was traversed. It also stores
the new root token as the instance's `LastReactivationTokenId`: tokens from that
ID onward belong to the current run, and unlike the history row, retention never
removes it. Instance detail exposes it as `lastReactivationTokenId`. If task entry
cannot reach the stable-wait postcondition, the status, claim, new runtime rows,
and audit all roll back together.

## Administrative task actions

All administrative-action HTTP routes and public administrative service/engine
entry points require a nonblank actor and the shared `WorkflowAdministratorPolicy`.
The current `Workflow.RequiredRole` setting supplies comma-separated roles,
matched case-insensitively; absent/blank means `admin`, and custom values replace
that default. This covers catalogs, candidate search, audit reads, creation,
confirmation, cancellation, and direct instance execution before any retry result
is returned. It does not change ordinary task, inbox, claim, assignment,
delegation, or multi-instance interrupt permissions or captured role policies.

GET `/api/instances/{id}/administrative-actions` uses an instance-scoped database
candidate query with exact count and numbered paging. Ordinary tasks appear
individually and multi-instance parents appear once, with their unfinished
active/pending child count. The response combines each position's version,
token/activation/timestamp fences with selectable non-default direct flows and
their input definitions. Parallel positions remain independently addressable.

POST to the same route checks ownership and the displayed version, token
activation, position timestamp, and affected count under the established
instance → gateway state → token → multi-instance → open-task lock hierarchy.
It then inserts a real single batch/item audit and calls the scoped engine via
`IAdministrativeActionExecutor` in the same unit-of-work transaction. Ordinary
routing, conditional-boundary early returns, and `asyncAfter` paths commit only
when the engine owns its transaction; immediate execution leaves commit/disposal
to the outer service. Successful routing, history, FlowInfo evidence, the
succeeded item, and completed batch commit atomically. Failure rolls all of them
back. The response is actual refreshed instance state plus the audit batch ID.
No administrative preparation/execution job is enqueued, and the existing Worker
entry point retains its own transaction.

Direct overrides bypass task/action roles, assignment, claims, inbox visibility,
and the selected flow condition while retaining typed input validation,
downstream routing, and limits. `forceParent` cancels unfinished multi-instance
children without votes; `completeAllChildren` records the chosen action/common
inputs on every unfinished child and suppresses intermediate aggregate routing.
Both traverse the selected flow once and retain completed-child history.
When complete-all processes a still-pending sequential child, its node visit
starts and completes at the administrative action time, with the administrator
as its trigger. Existing active-visit start times are preserved; pending
children cancelled by force-parent remain unstarted.
Timer-boundary overrides remain on the durable batch API.

Batch preparation rechecks the current administrator setting against the stored
preparer roles per item; execution checks the stored confirmer roles. A denial
becomes `ineligible` during preparation or `skipped` with `authentication_changed`
during execution, without endless retries. These are role snapshots, not live
identity-provider checks. Already committed successes and administrative
`asyncAfter` continuations remain valid and retain their original audit context.
Authored asynchronous work still needs the Worker after a direct action.

This authorization change requires coordinated API/Worker rollout but no new
database migration. See the [upgrade rules](../docs/deployment.md#upgrade-and-compatibility-rules),
[HTTP contract](../docs/api-guide.md#instance-administrative-actions), and
[UI procedure](../docs/ui-guide.md#use-instance-administrative-actions).

## Administrative instance-variable updates

`PATCH /api/instances/{id}/variables` synchronously appends one or more raw JSON
values to a running workflow instance in one locked transaction. The request is
`{ "variables": [{ "name": "name", "value": ... }], "reason": "...",
"idempotencyKey": "..." }`. Existing values are never updated in place: every
request adds variable-history rows and the current-value trigger advances the
projection. The result reports one administrative update-operation ID, the
instance timestamp, and each variable's actual `added` or `updated` outcome and
history-row ID. Instance detail includes the correlated update audits and each
variable-history row carries its nullable update-operation ID.

These are deliberately administrative **raw JSON** writes. They bypass workflow
variable declarations, type and array contracts, nullability, and NCalc rules;
JSON `null` is a value and is not deletion. Names are trimmed, compared
case-insensitively, limited to 300 Unicode characters, and cannot start with
`sys.`, `config.`, `setting.`, or `mi.`. When an existing name differs only by
case, its stored casing is retained. Identical values still create audit rows.
Only running instances are accepted, and all endpoints require authentication
plus the dynamic `Workflow.RequiredRole` workflow-administrator policy.

The `/api/instance-variable-update-batches` resource freezes either explicit
instance IDs or all instances matching an applied family-scoped filter with
exclusions. Candidate search always enforces `running`, requires one workflow
key, optionally constrains one immutable version, and supports instance,
business-key, current-node, advanced current-variable, structured sort, cursor,
and `includeVariables` options. Only the applied mutation filter is persisted;
sort, cursor, page, and display options are not part of the frozen selection.

Batch creation returns `202 Accepted` and starts durable preparation. One
prepare job is created for every represented workflow definition. Preparation
classifies names as add/update, records active-job warnings, and produces
eligible/ineligible/warning counts. Confirmation fences those counts and the
batch timestamp, snapshots the confirming identity and roles, and creates one
execution job per represented definition. Instances then commit independently,
while all requested variables for one instance, its administrative audit, and
its successful batch-item transition commit together. Execution rechecks the
running/family contract; drift is skipped. Changes made after preparation are
intentionally overwritten under the instance lock. Cancelling stops only
unstarted items and never reverses successes.

The API and the standalone `Flowbit.Worker` must both be running for batches to
progress. Durable leases, retries, incidents, cleanup, and expired-lease
reconciliation use the shared PostgreSQL worker infrastructure; PostgreSQL
notifications remain wake-up hints. Active instance jobs do not block an update,
but the API and UI warn that a job may continue with a previously frozen variable
snapshot. Limits are 1 MiB per request body, 100 variable rows, 10,000 instances
per batch (configurable downward with
`WorkflowVariableUpdates.MaxBatchInstances`), 100,000 expanded writes, and
100 MiB of expanded serialized values.

## Node execution activity

`GET /api/node-executions` and `POST /api/node-executions/search` are the
read-only, cross-workflow activity search resources. The Blazor **Activity**
page uses the POST search route. `GET /api/node-executions/{id}` returns one
authorized execution with its execution-local detail. These routes do not grant
assignment, claim, cancellation, or workflow-mutation authority; the existing
inbox and Task Assignments APIs remain the action surfaces for human work.

A node execution represents one token visit to one node. Gateway splits
therefore produce a visit for each spawned branch token. A normal user task
shares one execution with its work item. A multi-instance user task instead
produces one execution per child work item and deliberately has no duplicate
parent execution row. Execution kind is `node` for a token visit,
`userTaskItem` for a multi-instance user-task child, and `automaticActivityItem`
for one item of a multi-instance service, script, or call body. The supported
lifecycle statuses are `pending`, `active`, `completed`, `cancelled`, `faulted`,
and `merged`; completion reasons distinguish normal/user/administrative/message/
timer/conditional/multi-instance work, gateway firing/interruption behavior,
caught errors, scoped or instance cancellation, call results, and terminal end
behavior. The reason values are `normal`, `userAction`, `administrativeAction`,
`messageDelivery`, `multiInstanceItem`, `multiInstanceCompleted`,
`multiInstanceInterrupt`, `boundaryCaught`, `normalEnd`, `terminateEnd`,
`errorEnd`, `instanceCancelled`, `gatewayScopeCancelled`, `gatewayJoinMerged`,
`parallelFork`, `parallelJoin`, `inclusiveSplit`, `inclusiveMerge`,
`complexActivation`, `complexReset`, `scopedInterrupt`,
`scopedInterruptSkipped`, `timerFired`, `conditionalTriggered`,
`callCompleted`, and `callFailed`.

The list returns `PagedResult<NodeExecutionSummaryDto>` and the detail route
returns `NodeExecutionDetailDto`. Summary rows include immutable workflow,
instance, token, node, branch, flow, actor, ownership, lifecycle, duration, and
cutover correlation. Detail adds actor and node-role snapshots, user-task
assignment and claim data, multi-instance item/result context, committed failure
information (descriptions are bounded to 1,000 Unicode characters), and only
variable changes attributed to that execution. It does not
present current instance variables as if they were an execution-time snapshot.
For those writes, `sourceActionId` retains the runtime source and can therefore
identify either a selected sequence flow or an automatic/message/boundary node.

List filters cover execution, instance, workflow version/key/version, business
key, token, user-task, multi-instance, branch, item, node, lifecycle, actor,
owner, flow, and timestamp/duration fields. Inclusive `From` and exclusive `To`
bounds are used for created, started, updated, and completed time ranges.
Repeated status, node-type, instance-status, and completion-reason values are
OR-combined within their group; different groups are AND-combined. Each of
these filters accepts every value its constants class defines (every
`BpmnFlowNodeTypes` type, for example), matched ignoring letter case; an unknown
value returns 400.

| Filter group | Query parameters |
| --- | --- |
| Identity/context | `executionId`, `instanceId`, `workflowId`, `workflowKey`, `workflowVersion`, `businessKey`, `tokenId`, `userTaskId`, `multiInstanceExecutionId`, `gatewayBranchId`, `itemIndex` |
| Node/lifecycle | `executionKind`, `nodeId`, `nodeName`, `nodeExternalId`, repeated `nodeType`, repeated `status`, repeated `instanceStatus`, repeated `completionReason`, `isMultiInstance`, `isCutoverSeeded` |
| People/flows | `owner`, `startedBy`, `completedBy`, `enteredViaFlowId`, `selectedFlowId`, `exitedViaFlowId`, `aggregateFlowId` |
| Time/duration | `createdFrom`, `createdTo`, `startedFrom`, `startedTo`, `updatedFrom`, `updatedTo`, `completedFrom`, `completedTo`, `minDurationMilliseconds`, `maxDurationMilliseconds` |

Repeated `var=name:value` parameters keep the existing instance-search
semantics: each pair tests the owning instance's **latest scalar value** using an
exact case-insensitive comparison. Up to ten pairs may be supplied and all must
match. They are current-instance filters, not historical values captured at
execution time.

Up to three unique `sort=field:asc|desc` clauses may select `id`, `instanceId`,
`workflowId`, `nodeId`, `createdAt`, `startedAt`, `updatedAt`, `completedAt`, or
`duration`. The default is `updatedAt:desc,id:desc`; nullable fields use
`NULLS LAST`, and an ID tie-breaker is always applied. Paging defaults to page 1
and 50 rows, permits at most 200 rows, and reports an exact database-backed
`totalCount`. Invalid identifiers, enums, time ranges, durations, variables, or
sort clauses return 400.

Visibility is evaluated in SQL before count, ordering, and paging. A caller can
read a row when one of their JWT roles appears either in the dynamic global
reader setting or in that immutable workflow version's `taskAssignmentRoles`.
Set the global reader roles in `flowbit.engine_settings` with namespace
`NodeExecution`, key `RequiredRole`, and a comma-separated value. A missing or
blank value defaults to `admin`. Both routes require authentication, so an
unauthenticated caller receives 401. An authenticated caller with no visible
workflow versions gets an empty page; an out-of-scope detail ID returns 404. UI
code intentionally does not duplicate or hard-code these role rules.

Node execution tracking is complete only for committed work from the migration
cutover onward. The migration seeds open active/pending user-task work plus
active non-multi-instance token visits, marks those rows with
`isCutoverSeeded=true`, and uses the cutover time for seeded active
`startedAt` values. It does not fabricate completed executions from legacy
`instance_history`. A failed transition that rolls back has no committed
execution record; a caught service/script failure is committed as a faulted host
execution followed by its boundary execution. Execution rows are retained
with their owning workflow instance by default; an administrator may enable
node-activity retention for finished instances. Pruning history permanently
blocks reactivation of the affected instance.

`InstanceDiagramHistoryQueryService` and its focused repository aggregate recorded diagram history independently of rich node-execution search and `WorkflowEngineService`. The summary uses instance-detail access and one consistent database snapshot, with graph-sized results from all retained evidence of the current exact definition. Ordinary sources count `node` exits; async-after and multi-instance sources count target entries, deduplicated by multi-instance execution for child targets. Selected votes never count as traversals. An ordinary exit proves a target reached even when its multi-instance children never existed. Edges from async-after/multi-instance sources into multi-instance targets conservatively report `multiInstanceEntryUnrecorded` because an arrival can end before children exist.

Open visits rebind on version switches, completed exits retain their definition, and target-side counts can move with an open target visit. Counting follows the displayed source definition: changing a completed source between ordinary and async-after/MI categories can add or omit the rebound target’s pre-switch incoming count; another version is never reconstructed. Parent and called-child diagrams remain separate. `NodeActivityFromCreation` and first `NodeActivityPrunedAt` preserve coverage independently of current run/version. The additive migration classifies legacy instances only from unseeded plain/message/timer start evidence without previous history pruning. Node-activity retention sets its marker and the instance revision atomically with actual deletion; other categories do not. Multi-instance fan-out advances the instance revision in its existing transaction so unchanged polls cannot miss new entry evidence. A staged service/script pending-to-active change can leave the revision unchanged because reached-node/flow evidence does not change. See [rollout and classification](../docs/deployment.md#database-migrations) and the [diagram guide](../docs/ui-guide.md#read-the-instance-diagram).

`instance_history` remains a heterogeneous transition and audit log used by
legacy instance detail and claim/assignment inheritance. It is not a complete
node-lifecycle ledger and should not be used to derive visit cardinality,
durations, or every cancellation.

Actual user-task claim/unclaim changes append one `taskClaim` event in the same
transaction, including recovery, delegated release, and inherited claims.
Unchanged retries add no event. The payload records `operation`,
`previousClaimedBy`, `newClaimedBy`, and `authority`; inheritance additionally
records `claimMode`, `sourceHistoryId`, and `sourceNodeId` with a system actor.
These rows have a null action/flow ID and do not participate in prior-flow-actor
inheritance. Assignment clearing keeps its existing `taskAssignment` event.

`WorkflowAudit:AllowedClaims` (default `[]`) independently selects JWT claims for
audit capture. History exposes `actorClaims`; node detail exposes independent
`startedByClaims` and `completedByClaims`. Each is a JSON object of string arrays
that retains repeated values. Null means not recorded; an empty object means
capture was enabled but no selected claim was present. Claim/unclaim does not
replace either node snapshot. Delegation retains the actual caller's claims and
separate represented-owner attribution. Durable work preserves its captured
causal snapshot. System-only events, older rows, and older queued work do not
receive invented JWT claims. Snapshots follow their respective history and
node-activity retention policies, and list/search DTOs remain compact. See
[configuration, access, and rollout](../docs/deployment.md#selected-claim-audit).

The multi-instance execution endpoints expose only selectable interrupting flows
(`cancelRemainingInstances=true`) authorized by both the current node and flow
roles. They let an authorized actor interrupt the parent execution even without
an active child work item; unfinished child items are cancelled and the workflow
continues through the selected flow.

Task assignment mutations use `expectedUpdatedAt` for optimistic concurrency and
accept an optional audit reason. Assignment clears any existing claim and creates
direct ownership; unassignment clears both ownership fields and restores the
node's authored `requiresClaim` setting. For `requiresAssignment` tasks, unassign
returns the work item to the hidden assignment queue without rerunning
inheritance. Every real assignment change is recorded as an instance-history
audit entry. Manager authorization comes from the task's immutable workflow
version: workflows without `taskAssignmentRoles` expose no tasks through the
manager endpoints or `/task-management`.

The optional task-distribution endpoints are machine-facing and do not use JWT
roles.
They authenticate `X-Client-Id` / `X-Client-Secret` against `taskDistribution`
on the current published default definition, while listing and mutating tasks
across all versions of that workflow family. They preserve the same optimistic
concurrency and audit behavior as manager actions. The list is minimal by
default; `includeVariables=true` adds latest instance variables for the returned
page. Missing configuration disables only external distribution; configured
assignment managers can continue using the manager endpoints and
`/task-management`. Production callers must use TLS and should be rate-limited
at the gateway. Both assignment surfaces include the unassigned
`requiresAssignment` tasks they are authorized to manage; regular inbox users
cannot discover, claim, or act on those tasks. Instance detail responses redact
`taskDistribution.clientSecret`.

A manager-enabled required-assignment definition can start without family
distribution credentials. A distributor-only definition instead depends on the
current published default's credentials. Starting that version is rejected when
the credentials are unavailable, and default-version changes or deletion of the
default are guarded while running distributor-dependent instances would
otherwise lose their external assignment channel.

Example configuration:

```json
"taskDistribution": {
  "clientId": "workforce-service",
  "clientSecret": "${setting.taskDistribution.clientSecret}"
}
```

Known multi-instance `mode`, `source`, and `completionEvaluation` casing is
canonicalized when definitions are loaded. Unknown or explicitly null values,
duplicate node/flow ids, and case-variant duplicate variable names are rejected.
Cardinality and collection fan-out are bounded before allocation by
`Workflow.MultiInstance.MaxInstances`.

## Authentication ownership

The API and UI select `Authentication:Mode=OpenIdConnect` or the Development-only
`DevelopmentToken` utility. OIDC is a confidential UI authorization-code client
with S256 PKCE by default; disabling PKCE is an explicit compatibility choice.
The API validates the provider's JWT access tokens through discovery/JWKS,
checks its own audience and configured API scope, and retains all existing
workflow authorization. The development symmetric key is not an OIDC fallback.

The UI owns protected in-memory authentication tickets and tokens per login;
the browser receives a session identifier cookie. Token acquisition is explicit
before each API request and serialized per login, with no automatic API retry.
The ordinary client and AI streaming client share the identity/token provider.
The cookie-authenticated UI Minimal API `GET /_info` uses that same provider to
return the caller's access token, expiry, and API-resolved actor as non-cacheable
JSON. It never returns refresh/ID tokens or accepts a target-user/session selector;
see [the diagnostic contract](../docs/openid-connect.md#view-your-current-access-token).
One UI replica is supported, and restart invalidates its sessions. Development
test identity retains its process-wide shared state. The static standalone editor needs no identity
provider. See [configuration, local Keycloak, and operations](../docs/openid-connect.md).

The JWT claim used as the canonical workflow actor can be configured in
`flowbit.engine_settings` with namespace `Authentication`, key
`UserIdentityClaim`, and a stable claim name such as `sub` or `oid`. The value is
loaded once at API startup. The configured claim is strict; a non-default OIDC
name-claim setting is the next strict override. Otherwise all three modes use
`Username`, then the `ClaimTypes.Name` URI, then `sub`/mapped `NameIdentifier`.
Only absent claims fall through; an invalid present claim or missing configured
claim causes a 401. Restart all API replicas after changing it, and migrate or
drain active assignments and claims before switching identity formats.

## Verification

Docker is required for the isolated PostgreSQL tests. Confirm that the current
account can reach the Docker daemon with `docker info` before running the full
suite. The [GitHub Actions test job](../.github/workflows/tests.yml) runs the
same suite on pushes and pull requests. Historical workflow inputs
are tracked in [test fixtures](tests/Flowbit.Tests/Fixtures/README.md) and copied
by the test project; no generated fixture directory or custom MSBuild target is
needed:

```powershell
docker info
dotnet test .\tests\Flowbit.Tests\Flowbit.Tests.csproj
dotnet run --project .\tools\MultiInstanceVerifier\MultiInstanceVerifier.csproj
dotnet run --project .\tools\MultiInstanceApiTests\MultiInstanceApiTests.csproj -- --manage-api
```

From Bash:

```bash
docker info
dotnet test ./tests/Flowbit.Tests/Flowbit.Tests.csproj
dotnet run --project ./tools/MultiInstanceVerifier/MultiInstanceVerifier.csproj
dotnet run --project ./tools/MultiInstanceApiTests/MultiInstanceApiTests.csproj -- --manage-api
```

The live API runner writes Markdown and JSON evidence under the repository-level
`TestResults` directory and includes restart recovery plus a 1,000-item load case.

To prove that the [lifecycle capture triggers](#lifecycle-webhooks) accept every
producer path, run the same suite as a producer sweep. It turns capture on with an
active subscription to all fifteen subscribable event types before the first test, and appends
the number of recorded events per type to the report file when the run ends. Tests
that delete events make those counts lower bounds. The sweep proves that capture
breaks no producer path; the events of each path are asserted separately by
`LifecycleEventCaptureTests`, whose `MessageStart` and `AdministrativeActions` files
cover message starts and deliveries and immediate and batch administrative actions,
and by `SignalBroadcastLifecycleEventTests`, whose `InstanceEvents` file covers the
instance and task events of signal starts and deliveries (INT-02):

```powershell
$env:FLOWBIT_TEST_LIFECYCLE_CAPTURE = 'all'
$env:FLOWBIT_TEST_LIFECYCLE_CAPTURE_REPORT = "$PWD\lifecycle-capture.tsv"
dotnet test .\tests\Flowbit.Tests\Flowbit.Tests.csproj
Remove-Item Env:FLOWBIT_TEST_LIFECYCLE_CAPTURE, Env:FLOWBIT_TEST_LIFECYCLE_CAPTURE_REPORT
```

From Bash:

```bash
FLOWBIT_TEST_LIFECYCLE_CAPTURE=all FLOWBIT_TEST_LIFECYCLE_CAPTURE_REPORT="$PWD/lifecycle-capture.tsv" \
  dotnet test ./tests/Flowbit.Tests/Flowbit.Tests.csproj
```

### Instance diagram summary benchmark

The summary tests always verify exact counts and graph-sized responses for
100,000 retained loop visits and 100,000 MI child visits. They write response
sizes, five warmed HTTP timings, environment details, and PostgreSQL
`EXPLAIN (ANALYZE, BUFFERS)` plans under repository-level
`artifacts/diagram-history/`. Synthetic rows serve this query load test only;
the benchmark uses its own disposable PostgreSQL fixture so those rows cannot
affect other API tests. Runtime and browser scenarios use committed engine actions.

Run the timing check separately, with other test/browser stacks stopped. The
one-second warmed response target is a local validation target, not a production
SLA. Ordinary suite runs record `targetMet` without enforcing latency under
unrelated machine load. Set `FLOWBIT_DIAGRAM_HISTORY_ENFORCE_LATENCY=1` to enforce
the target and investigate any miss without truncating evidence:

```powershell
$env:FLOWBIT_DIAGRAM_HISTORY_ENFORCE_LATENCY = '1'
try {
    dotnet test ./tests/Flowbit.Tests/Flowbit.Tests.csproj -c Release --filter 'FullyQualifiedName~HundredThousandRetainedVisitsStayExactAndGraphSized'
} finally {
    Remove-Item Env:FLOWBIT_DIAGRAM_HISTORY_ENFORCE_LATENCY
}
```

From Bash:

```bash
FLOWBIT_DIAGRAM_HISTORY_ENFORCE_LATENCY=1 \
  dotnet test ./tests/Flowbit.Tests/Flowbit.Tests.csproj -c Release --filter 'FullyQualifiedName~HundredThousandRetainedVisitsStayExactAndGraphSized'
```

### Browser smoke suite (separate command)

The standalone Chromium suite is not part of `Flowbit.slnx`; run it explicitly
after publishing the hosts. It starts its own disposable PostgreSQL container
and API/UI processes on ephemeral loopback ports, so no development stack or
fixed port is needed:

```powershell
dotnet publish ./src/Flowbit.Api/Flowbit.Api.csproj -c Release -o ../artifacts/browser/hosts/api /p:UseAppHost=false
dotnet publish ./src/Flowbit.Ui/Flowbit.Ui.csproj -c Release -o ../artifacts/browser/hosts/ui /p:UseAppHost=false
dotnet build ./tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release
pwsh ./tests/Flowbit.BrowserTests/bin/Release/net10.0/playwright.ps1 install chromium
dotnet test ./tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore
```

From Bash (add `--with-deps` on Linux so OS browser dependencies are installed):

```bash
dotnet publish ./src/Flowbit.Api/Flowbit.Api.csproj -c Release -o ../artifacts/browser/hosts/api /p:UseAppHost=false
dotnet publish ./src/Flowbit.Ui/Flowbit.Ui.csproj -c Release -o ../artifacts/browser/hosts/ui /p:UseAppHost=false
dotnet build ./tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release
pwsh ./tests/Flowbit.BrowserTests/bin/Release/net10.0/playwright.ps1 install --with-deps chromium
dotnet test ./tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore
```

Set `FLOWBIT_BROWSER_HEADED=1` to launch Chromium headed for local diagnosis.
The suite covers editor E1–E25, hosted-editor H1–H19, and runtime R1–R20 scenarios (see the project
README); manual native-picker and full acceptance checks remain the caller's
responsibility.

The browser project also checks its own auxiliary-page diagnostics, retained
warnings/network failures, one-shot native browser dialogs, and timeout cleanup
(142 cases, of which 138 are editor, hosted-editor, runtime, and authentication
product scenarios). Each scenario retains
`diagnostics.json`, including successful runs.
The UI shell and instance summary expose nonvisual `data-interactive` markers
from Blazor's renderer state so tests do not act on prerendered controls.

The separate local
[Worker-enabled acceptance suite](tests/Flowbit.BrowserAcceptanceTests/README.md)
also lives outside both solutions. It enables durable publication, owns an
isolated Worker, and records batch/audit browser evidence without changing the
smoke suite's CI job. Follow its README for matching PowerShell/Bash commands,
published-host overrides for historical comparisons, response gates, and
remaining manual native-picker responsibilities.

## Advanced variable search

Five additive POST endpoints accept endpoint-specific native selectors plus a
shared Mongo-inspired `variableFilter` object:

| Endpoint | Scope retained from its GET counterpart |
| --- | --- |
| `POST /api/instances/search` | Instance selectors, structured sort, cursor/paging, and `includeVariables` |
| `POST /api/instances/inbox/search` | Actor inbox selectors, structured sort, paging, and `includeVariables` |
| `POST /api/user-tasks/manage/search` | Task, instance, owner/ownership selectors and manager-scoped paging |
| `POST /api/task-distribution/workflows/{workflowKey}/tasks/search` | Distribution selectors, paging, and `includeVariables`; workflow key stays in the route and credentials stay in headers |
| `POST /api/node-executions/search` | All execution selectors/ranges, structured sort, and paging |

An empty JSON object preserves the corresponding unfiltered GET defaults. POST
sorting uses objects such as `{ "field": "updatedAt", "direction": "desc" }`;
each endpoint retains its existing allowed fields, default order, cursor rules,
page limits, authorization, status codes, and `PagedResult<T>` response shape.

Instance search example:

```http
POST /api/instances/search
Content-Type: application/json

{
  "workflowKey": "health-certificate",
  "variableFilter": {
    "$and": [
      { "request.medicalCenter.id": { "$eq": "MC-1042" } },
      { "request.services": { "$contains": "health-certificate" } }
    ]
  },
  "sort": [{ "field": "updatedAt", "direction": "desc" }],
  "pageSize": 50,
  "includeVariables": true
}
```

Actor inbox example:

```http
POST /api/instances/inbox/search
Content-Type: application/json

{
  "variableFilter": {
    "request.medicalCenter.id": { "$eq": "MC-1042" }
  },
  "sort": [{ "field": "taskUpdatedAt", "direction": "desc" }],
  "page": 1,
  "pageSize": 50,
  "includeVariables": true
}
```

Assignment-manager example:

```http
POST /api/user-tasks/manage/search
Content-Type: application/json

{
  "ownership": "unassigned",
  "variableFilter": { "request.region": { "$in": ["north", "central"] } },
  "page": 1,
  "pageSize": 50
}
```

External distributor example (credentials remain transport headers, not body
fields):

```http
POST /api/task-distribution/workflows/health-certificate/tasks/search
X-Client-Id: workforce-service
X-Client-Secret: <secret>
Content-Type: application/json

{
  "owner": "clinic-queue",
  "variableFilter": {
    "request.services": { "$containsAny": ["health-certificate", "screening"] }
  },
  "includeVariables": true,
  "page": 1,
  "pageSize": 50
}
```

Node-execution example:

```http
POST /api/node-executions/search
Content-Type: application/json

{
  "statuses": ["completed"],
  "createdFrom": "2026-07-01T00:00:00Z",
  "variableFilter": { "request.medicalCenter.id": { "$eq": "MC-1042" } },
  "sort": [{ "field": "updatedAt", "direction": "desc" }],
  "page": 1,
  "pageSize": 50
}
```

The first segment of a dotted field identifies the Flowbit variable and later
segments address JSON object properties. Array indexes are not supported; use
containment operators or `$elemMatch`. If a variable name or JSON key itself
contains a dot, use the unambiguous `$field` form:

```json
{
  "$field": {
    "$var": "request.medicalCenter",
    "$path": ["id"],
    "$eq": "MC-1042"
  }
}
```

Inside `$elemMatch`, the same escape hatch is element-relative: omit `$var`
and provide `$path` for a dotted property name on the current array element.

```json
{
  "items": {
    "$elemMatch": {
      "$field": {
        "$path": ["medical.center", "id"],
        "$eq": "MC-1042"
      }
    }
  }
}
```

Supported logical operators are `$and`, `$or`, and `$not`. Supported comparison
operators are `$eq`, `$eqIgnoreCase`, `$ne`, `$in`, `$nin`, `$gt`, `$gte`,
`$lt`, `$lte`, `$exists`, `$contains`, `$containsAny`, `$containsAll`, and
`$elemMatch`. Multiple ordinary fields are an implicit AND, as are multiple
operators on one field. A logical node cannot mix logical and field members;
wrap them in an explicit `$and` instead. `$elemMatch` evaluates its complete
nested predicate against one array element.

`$eq` is typed and case-sensitive; use `$eqIgnoreCase` for strings. Object
equality follows normalized PostgreSQL `jsonb` equality, while array equality is
order-sensitive. `$in` and `$nin` accept scalar alternatives; use containment
operators for JSON arrays/objects. Range operators accept JSON numbers only in
this version. Dates and datetimes support equality/membership but not ranges.
Missing paths do not satisfy comparisons, including `$ne` and `$nin`;
`$exists:false` is the only missing-path match, and explicit JSON `null` remains
distinct from a missing path.

Requests reject unknown operators, mixed node shapes, raw JSONPath, `$where`,
regex, executable expressions, and type-invalid operands with 400. A search body
is limited to 64 KiB; `variableFilter` is limited to five logical levels, 20
comparison predicates, 100 values per membership operator, and 16 JSON path
segments.

The validated filter is compiled only from whitelisted, parameterized PostgreSQL
templates and runs before count, sorting, and paging. Every repository composes
its mandatory role, actor, assignment, claim, delegation, workflow-family, or
execution-visibility predicate with the variable filter using AND. Consequently,
a caller's `$or` or `$not` cannot weaken authorization. Variable filtering is a
search predicate, not authorization: derive tenant/medical-center constraints
from trusted identity data, and keep outgoing-flow conditions as action-time
guards. No result membership is filtered in memory.

`flowbit.instance_variables` remains the append-only audit source. Migration
backfill plus an `AFTER INSERT` trigger maintains
`flowbit.instance_variable_current_values`, keeping only the greatest source ID
per instance/name. Its variable-name, `jsonb_ops` GIN, root case-insensitive
string, and root numeric indexes support the shared SQL compiler. The string index
holds an MD5 of the lowercased value, so long strings can be stored, and
`$eqIgnoreCase` compares the full value after matching the hash; targeted
expression indexes can be added later for measured hot nested paths. Latest
`includeVariables` enrichment also reads this projection.

All legacy GET routes remain unchanged. Repeated `var=name:value` filters retain
their exact case-insensitive latest-scalar-text behavior and are translated to
the shared SQL filter internally; repeated values remain AND-combined (including
the node-execution route's existing ten-filter limit). The Blazor Instances,
My Work, Task Assignments, Activity, and Task Distribution search surfaces use
the POST routes on every load, including an empty advanced filter; dashboard
summary reads retain their lightweight GET calls. `includeVariables=true` still
returns the latest JSON value for each name, omitting the property when false or
absent.

All five search surfaces expose a developer/admin multiline JSON editor with
syntax/root-object validation and formatting. API validation remains
authoritative for operators and operand types. Instances, My Work, and Task
Distribution can request and expand returned variable values; Task Assignments
and Activity use variables only as search predicates because their POST
contracts do not return them. The read-only `/task-distribution` diagnostic UI
is shown only in the Development environment; direct navigation outside
Development redirects to the UI home page. It remains
credential-authenticated by workflow key and `X-Client-Id` /
`X-Client-Secret`; credentials remain component state, the secret is sent only
as a header, and neither credential is placed in a URL or persisted by the UI.
These controls are diagnostics, not authorization: production clients must
derive tenant or medical-center predicates from trusted identity data.

### Instance and inbox sorting

The instance list and inbox accept up to three repeated `sort=field:direction`
parameters in priority order. Directions are `asc` and `desc`.

```text
GET /api/instances?sort=createdAt:asc&sort=id:desc
GET /api/instances/inbox?sort=instanceCreatedAt:desc&sort=userTaskId:asc
```

Instance fields are `id`, `createdAt`, and `updatedAt`. Inbox fields are
`userTaskId`, `instanceId`, `taskCreatedAt`, `taskUpdatedAt`,
`instanceCreatedAt`, `instanceUpdatedAt`, `dueAt`, and `priority`; tasks
without a due date or priority sort last in both directions. Without an
explicit sort, the existing defaults remain `updatedAt DESC, id DESC` and
`taskUpdatedAt DESC, userTaskId DESC`, respectively. An implicit unique-ID
tie-breaker keeps pages deterministic. The instance list returns an opaque
`nextCursor`; pass it back as `cursor` for the next page. A cursor is bound to
its sort order, and a later page without the preceding cursor is rejected.
Instance visibility is applied in SQL before the exact count, ordering, paging,
and grouped job enrichment: callers with a role in
`WorkflowInstances.RequiredRole` (default `admin`) see every version, while
other authenticated callers see versions whose `taskAssignmentRoles` intersect
their JWT roles. Invalid, duplicate, or excessive sort clauses and malformed
cursors return 400.

Inbox responses expose explicit task and instance creation/update timestamps.
The older `createdAt` and `updatedAt` properties remain compatibility aliases
for `taskCreatedAt` and `taskUpdatedAt`.

## User tasks

Each token resting on a `userTask` owns a persisted work item. Task-addressed routes are authoritative when an instance may have more than one active work item:

| Route | Purpose |
| --- | --- |
| `GET /api/user-tasks/{taskId}` | Read an authorized task, its completion metadata, and caller capabilities. |
| `GET /api/user-tasks/{taskId}/flows` | List actions currently visible and executable by the caller. |
| `POST /api/user-tasks/{taskId}/claim` | Claim an active shared-pool task. |
| `POST /api/user-tasks/{taskId}/unclaim` | Release a claim as its owner or through a workflow `unclaimRoles` override. |
| `POST /api/user-tasks/{taskId}/flows/{flowId}` | Execute a visible action with optional typed variables. |
| `POST /api/user-tasks/{taskId}/assign` | Assign or reassign a task as a configured task-assignment manager. |
| `POST /api/user-tasks/{taskId}/unassign` | Return a managed assignment to its authored pool behavior. |
| `GET /api/user-tasks/manage` | Page through active tasks authorized by `taskAssignmentRoles`. |
| `GET /api/instances/{instanceId}/user-tasks` | Page through the caller's authorized task history for one instance. |
| `GET /api/instances/inbox` | List active work and caller-specific claim/action capabilities. |

The older instance-addressed `/api/instances/{id}/claim`, `/unclaim`, `/flows`, and `/flows/{flowId}` routes delegate to the same task core. They return `409` when no single active task can be addressed safely.

### Due dates and priorities

A `userTask` may set `dueDate` and `priority`. `WorkflowEngineService.ToSnapshot` resolves them where it resolves the assignee expression, and also when a multi-instance execution starts, at the point where the execution's role policy is captured; the token that only enters a multi-instance task does not resolve them. A fixed ISO-8601 duration or offset date-time is used as is (`UserTaskDueRules`); anything else is an NCalc expression whose text result must have one of those forms, and a priority must be a whole number in the `int` range. An unusable result logs a warning and leaves the value empty; it never fails the transition.

The snapshot carries the due value as an instant or as a duration, and `WorkflowRuntimeRepository` adds a duration to the same timestamp it records as the work item's `CreatedAt`, both in `NewUserTask` and in the bulk insert of multi-instance children, which also inserts pending sequential children. Saved values are never recomputed. `WorkflowVersionCompatibilityEvaluator` leaves both properties out of node contracts.

Inbox, task, task-history, task-management, and task-distribution responses add `dueAt`, `priority`, and a read-time `dueStatus` from `UserTaskDueClock`, which uses one clock instant per request and the `UserTasks.DueSoonThreshold` engine setting. Engine settings are not cached, so the engine reads the threshold at most once per scope and only when a returned task has a due time or a `dueSoon`/`upcoming` filter needs it; requests without due dates keep their query counts. The inbox `dueStatus`, `dueFrom`/`dueTo`, and `minPriority`/`maxPriority` filters are bound parameters in `BuildInboxWhere`, applied before visibility, one-per-actor selection, counting, ordering, and paging. See [due date and priority](../docs/node-reference.md#due-date-and-priority).

### Business calendars

A timer `timeDuration` can name a calendar in `timer.calendar`, and a user-task `dueDate` duration in `dueDateCalendar`; both then count working time. Settings administrators manage calendars through `BusinessCalendarService` (`/api/business-calendars`, `Settings.RequiredRole`). `business_calendars` stores each calendar's `citext` name, IANA time zone, and `jsonb` weekly hours and holidays. `BusinessCalendarContentRules` validates content on writes, including that the host knows the time zone. Stored content is read back without that check, so a calendar stays listable on a host that lacks its zone.

- **Calculation.** `BusinessCalendar.TryAdd` applies the days, keeping the time of day on the Nth following working day, then counts the time through working periods. It searches `BusinessCalendarRules.MaxSearchDays` (36,525) days, so `CountableDurationProblem` rejects a longer duration at validation. `BusinessCalendarTimeZones.ToInstant` maps a local time to the first instant at which the clock shows it or later. It uses `TimeZoneInfo` with the host's time-zone data and no extra package.
- **Resolution.** The scoped `BusinessCalendarResolver` loads each calendar once per request or Worker scope, without locks.
- **Timers.** The engine resolves a calendar timer through `ResolveTimerScheduleAsync` when a catch or boundary activates. `TimerStartReconciliationService` resolves timer starts the same way. A timer start it cannot schedule, for any `WorkflowDomainException`, keeps a paused subscription and a `timer_schedule_failed` incident job without a `ScheduledOccurrenceAt`, instead of stalling the batch or logging on every pass. Retrying the incident runs that job, and `ProcessTimerStartJobAsync` cancels the paused subscription so the next pass schedules the timer start again. `timer_subscriptions.ScheduleCalendar` records the calendar beside the schedule kind and expression. A missing calendar fails the activation with `WorkflowDomainException`.
- **Due dates.** `ResolveUserTaskDueAndPriority` turns a duration into a working-time `UserTaskDueValue`. `WorkflowRuntimeRepository` resolves it through the resolver at the work item's `CreatedAt`, once for all multi-instance children. A due date that cannot be counted is left empty and logged.
- **References.** `WorkflowDefinitionRepository` replaces a version's `workflow_definition_business_calendars` rows when the version is saved and when it is published. The calendar rows are locked `FOR KEY SHARE` in name order, after the shared-variable bindings.
- **Deletion.** `BusinessCalendarRepository.DeleteAsync` locks the calendar `FOR UPDATE` and refuses while a published version, a running instance, or an open job uses it. Updates take `FOR NO KEY UPDATE`, so they never wait for definition saves.
- **Readiness.** `WorkflowDefinitionReadinessChecker.ValidateBusinessCalendarReferencesAsync` requires every named calendar to exist and to be written in its exact casing. It runs on save, publish, and default selection, and in AI authoring validation.
- **Version compatibility.** The timer node contract keeps `timer.calendar`, and `TimerDescriptorMatches` compares `ScheduleCalendar` ignoring case. `CanonicalNode` drops `dueDateCalendar`.

See [working-time durations](../docs/node-reference.md#working-time-durations).

### Expression timers

A timer catch's or boundary's `timeDate` or `timeDuration` that is not a fixed value is an NCalc expression evaluated once per activation. See [expression schedules](../docs/node-reference.md#expression-schedules).

- **Classification.** `TimerDefinitionRules.ClassifyScheduleValue` decides fixed, expression, or unusable. It shares UI-04's intended-fixed rule and `QuotedLiteral` with `UserTaskDueRules`, and adds signed durations, other scripts' digits, recurrence text, the other property's values, and `${...}` inside text. The editor's `classifyTimerScheduleValue` mirrors it; tests run both over the same fixtures.
- **Analysis.** `TimerExpressionDefinitionAnalyzer` checks syntax, functions, and references with NCalc's AST over the stored-variable vocabulary of `ConditionalEventDefinitionAnalyzer.DeclaredStoredVariableNames`, rejecting shared aliases and `sys.*`, `config.*`, `setting.*`, `mi.*`, and `gateway.*`, any function evaluation would not resolve, including an NCalc built-in in another casing such as `If` or `max` (`SequenceFlowConditionEvaluator.BuiltInFunctionSpellings` lists the spellings), then any bracketed name with spaces inside the brackets, such as `[ slaDuration ]`, which NCalc would never match, and evaluating a variable-free expression at once. It runs last in `ValidateNormalized`, only for expression values, so fixed-only definitions validate as before. `TimerExpressionPlanCache` keeps one plan per immutable definition id and repeats the analysis for cached or older definitions.
- **Activation.** `ResolveTimerScheduleAsync` receives the activation's stored instance values and one `activatedAt` shared by a catch and its boundaries or by a host's boundaries. Synchronous routing passes `storedOverlay`; staged service and script jobs read `LoadLatestVariableVersionsAsync` before activating boundaries and merge shared values only afterwards, because that merge can lock shared rows. `TimerExpressionEvaluator` reads only the plan's referenced names, and `WorkflowTimerSchedule.TryResolveExpressionResult` counts a duration in its literal calendar.
- **Failures.** Every evaluation and arithmetic failure becomes a `WorkflowDomainException` whose message names the node, property, and cause but no value or NCalc message, because those can contain instance data that would reach job failures, incidents, and logs. One value-free warning is logged per failure. A `WorkflowConflictException` would complete a Worker job as stale, so it is never used here.
- **Persistence.** `BuildTimerSubscription` stores the authored text in `ScheduleExpression` and the resolved due time in `NextDueAt`; nothing re-evaluates a saved schedule. Firing, restart recovery, retries of a scheduled timer, and administrative timer actions never call the evaluator.
- **Reactivation.** `EvaluateReactivationTimerBoundariesAsync` evaluates a target's timer boundaries in the preview: an unresolvable expression blocks the target (`timer_boundary_unresolvable`), and an already-due boundary, fixed or expression, adds a `timer_boundary_already_due` warning. The commit repeats the assessment.
- **Version compatibility.** Open timers compare authored text, wrapper included; conditional events strip their wrapper instead.

### Conditions are visibility and execution guards

A condition on a sequence flow leaving a user task is evaluated against values already stored on the workflow instance. For example, `amount > 5000` makes the action visible only while the stored `amount` satisfies that expression. The action endpoint re-evaluates the same condition while holding the instance/task lock, before applying submitted action variables. A caller cannot reveal or execute a hidden flow by posting a new `amount` in that same action.

Invalid or unresolved expressions evaluate to `false`. Task, flow, assignment, claim, and role checks still apply independently.

Inbox membership, ordering, and `TotalCount` come entirely from the database page. Latest variables and multi-instance state are loaded in page-bounded batches, after which flow roles, bypass roles, and conditions refine only the returned task's visible actions and capabilities. If no action is available, the task remains in the page with `canAct=false` and `canClaim=false`; service evaluation never removes or reorders an inbox item.

User tasks can opt into a separate SQL-authoritative membership rule with
`inboxVisibilityCondition`. For example:

```json
{
  "type": "userTask",
  "inboxVisibilityCondition": "[sys.claim.department] == [department] and [amount] + [tax] <= Number([config.approvalLimit])"
}
```

The bounded language supports parentheses, `and`/`or`/`not` (and
`&&`/`||`/`!`), `== != > >= < <=`, numeric `+ - * / %`, unary `+/-`, scalar
variable-to-variable comparisons, and `Number(expr)`. References may address
declared scalar instance variables, supported scalar `sys.*` values,
allowlisted `sys.claim.*`, and any `config.*` or `setting.*` key. PostgreSQL
evaluates the compiled rule before one-per-actor selection, count, ordering,
and paging. Missing/null/wrongly typed values, invalid numeric conversions,
overflow, and division/modulo by zero are `UNKNOWN`; only exact `TRUE` includes
the task. Personal task discovery and actions enforce the same database rule,
while management, distribution, assignment, and administrative operations keep
their existing privileged scope. This rule is independent of an outgoing
sequence flow's `condition`, which continues to control only that action.

String equality is case-insensitive without trimming; ordering is limited to
numbers, `yyyy-MM-dd` dates, and RFC3339 datetimes. Supported fixed context is
`sys.user`, `sys.actingFor`, `sys.now`, `sys.today`, and the instance/workflow/
node IDs and names; `sys.roles` and `mi.*` are intentionally unavailable.
Inside a bracketed reference, write `\]` for `]` and `\\` for `\`.

### Acting without a claim

An action may set:

```json
{
  "canActWithoutClaim": true,
  "canActWithoutClaimRoles": ["Supervisor"]
}
```

The bypass roles are additional to the user task's roles and the sequence flow's normal `roles`. They are checked only when the caller does not own the claim. Consequently, a normal claimant may take the action without a bypass role, while a supervisor may take it unclaimed or despite another actor's claim. An empty or missing `canActWithoutClaimRoles` list preserves the historical behavior: every otherwise-authorized actor may bypass. Claim bypass never overrides direct assignment.

### Capabilities and completion metadata

`UserTaskDto.capabilities` contains `claimedByMe`, `canClaim`, `canUnclaim`, and `canAct` for the current caller. The server derives these flags from active state, assignment, node and flow roles, stored conditions, claim ownership, bypass roles, and multi-instance ownership rules. Clients should render controls from these flags and still handle a locked re-check failure caused by concurrent activity.

Completed tasks expose `selectedFlowId`, `completedBy`, `result`, and `completedAt`. Normal task action history is correlated with both `tokenId` and `userTaskId`. Cancelled tasks do not receive action outcome metadata.
