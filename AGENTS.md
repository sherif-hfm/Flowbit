# Flowbit — Workflow Editor

A dependency-free visual editor with shared HTML, CSS, and JavaScript assets for designing business process
workflows in the browser. Users lay out **flow nodes** inside **lanes**
(swimlane-style containers), connect them with **sequence flows** (directed
edges), attach typed **variables**, and save/load the whole model as JSON.

The model is a simplified, BPMN 2.0-aligned subset. Flow nodes are typed as
`startEvent`, `userTask`, `task`, `serviceTask`, `callActivity`, `exclusiveGateway`,
`inclusiveGateway`, `complexGateway`, or `endEvent`, plus `parallelGateway`,
`intermediateConditionalCatchEvent`, `conditionalBoundaryEvent`, `scopedInterruptEvent`,
`intermediateLinkThrowEvent`, `intermediateLinkCatchEvent`,
`intermediateSignalCatchEvent`, `signalBoundaryEvent`,
`intermediateSignalThrowEvent`, `signalEndEvent`, `signalStartEvent`, and
`terminateEndEvent`, drawn with BPMN-style shapes (event circles, task rounded
rectangles, gateway diamonds). `scopedInterruptEvent` is a documented Flowbit
extension; strict BPMN would normally model that scope with an interruptible
subprocess.
Connections are first-class `sequenceFlows` with their own ids. See
[BPMN alignment](#bpmn-alignment) for how the vocabulary maps to the standard
and what is intentionally simplified.

There is no build step, no server, and no external libraries. Everything runs
client-side using plain HTML, CSS, and vanilla JavaScript with inline SVG.

---

## Files

| File | Purpose |
| --- | --- |
| `flowbit-editor.html` | Compatibility launcher for the canonical editor. |
| `Flowbit/src/Flowbit.Ui/wwwroot/editor/` | Shared editor template, scoped CSS, JavaScript factory, and standalone HTML/bootstrap. |
| [`docs/`](docs/index.md) | Developer onboarding, HTTP API contracts, BPMN support, and deployment guides. |
| [`examples/`](examples/README.md) | Curated, categorized workflow JSON definitions with inputs, expected behavior, and runtime prerequisites in the canonical catalog. |
| `Flowbit/` | .NET 10 Web API + Blazor Server workflow runtime using PostgreSQL. |
| `compose.yaml`, `.env.example` | Local PostgreSQL, API, UI, and Worker stack with optional environment overrides. |
| `Flowbit/src/Flowbit.{Api,Ui,Worker}/Dockerfile` | .NET 10 application image builds; use the repository root as build context. |
| `AGENTS.md` | This document. |

To run it, open `flowbit-editor.html` directly in a modern browser. No install,
no server required.

---

## Mandatory documentation maintenance

Documentation is part of completing a project change. For every feature, bug
fix, removal, or configuration change, assess its effect on documented behavior
and update the affected documentation in the same change. Do not wait for a
separate request to update docs, and do not declare the work complete while
known documentation conflicts caused by the change remain.

Use this ownership map to select the relevant pages; update only those affected:

| Changed area | Documentation to review and update |
| --- | --- |
| HTTP routes, DTOs, authorization, errors, filters, pagination, or concurrency contracts | [API reference](docs/api-guide.md); [developer guide](docs/developer-guide.md) when integration behavior changes. |
| Workflow JSON, variables, roles, messages, version selection, retries, or idempotency | [Developer guide](docs/developer-guide.md); [node and property reference](docs/node-reference.md) for authored configuration. |
| Node types, validation/topology rules, execution semantics, extensions, or limitations | [BPMN support](docs/bpmn-support.md) and [node and property reference](docs/node-reference.md). |
| Local prerequisites, startup commands, token setup, or tutorial behavior | [Getting started](docs/getting-started.md). |
| Flowbit.Ui navigation, forms, actions, permissions, or operational screens | [Flowbit.Ui guide](docs/ui-guide.md). |
| Configuration, authentication boundaries, migrations, upgrades, Worker operation, monitoring, or recovery | [Deployment and operations](docs/deployment.md). |
| Sample definitions, required actors/inputs, or expected outcomes | [Example catalog](examples/README.md) and the affected example JSON. |
| Runtime architecture, persistence, or implementation invariants | [Runtime reference](Flowbit/README.md) and the relevant sections of this file. |
| Database tables, columns, keys, foreign keys, triggers, or other migration-created objects | [Database schema reference](docs/database-schema.md). |
| Product capabilities or screenshots that no longer represent the product | [Root README](README.md) and affected documentation images. |
| New, renamed, or removed guides | [Documentation home](docs/index.md) and incoming links. |

Before completing the change:

1. Compare affected documentation with the final implementation and relevant
   tests. Document current behavior, including limitations and breaking changes;
   do not describe planned functionality as implemented.
2. Update each explanation in its owning page and cross-link related guides.
   Preserve unrelated marketing content and screenshots; replace an image when
   the change makes it misleading. Keep public integration examples HTTP-only,
   and keep runnable setup/walkthrough commands aligned in PowerShell and Bash.
3. Validate changed relative links, anchors, image references, and JSON examples.
   When changing API contracts, compare affected operations with registrations,
   DTOs, authorization/error handling, tests, and development OpenAPI. Exercise
   changed runnable commands or walkthrough steps when their behavior changes.
   Follow [real-browser verification](#mandatory-real-browser-ui-verification)
   for UI changes and exercise changed UI walkthroughs in a real browser. Report
   unavailable checks explicitly; do not claim they passed.
4. In the final response, identify the documentation updated and relevant
   validation results. If no documentation update is needed, state
   **Documentation impact: none** with a concrete reason, such as an internal
   refactor preserving all documented behavior. Avoid unrelated edits merely to
   make a documentation file appear in the diff.

These are contributor and agent completion requirements, not an automatic
background updater or a CI guarantee of documentation accuracy.

---

## How it works (architecture)

The canonical editor lives under `Flowbit/src/Flowbit.Ui/wwwroot/editor/`.
`editor-template.js` owns shared markup, `flowbit-editor.css` owns scoped styling,
and `flowbit-editor.js` exposes `FlowbitEditor.mount(container, options)` for model,
rendering, validation, and interactions. `flowbit-editor.html` and `standalone.js`
mount the same editor without a server; `theme-init.js` applies its initial theme.
The root HTML is a compatibility launcher. Keep the complete asset folder together.
Flowbit.Ui uses `workflow-editor-host.js` for direct Blazor interop and mounts
into an empty element owned by `WorkflowEditor.razor`; no iframe is used.
Instance detail mounts the same assets read-only through the adapter's
`createViewer` export (`mode: "viewer"`), into an empty element owned by
`Components/Shared/InstanceDiagram.razor`.
The key pieces:

- **State and lifecycle**: Each mount privately owns `model`, history, selection,
  dragging, and DOM references. The controller exposes `load`, `prepareExport`,
  `acknowledgeSaved`, `getState`, `setHostState`, and `dispose`. Callbacks report
  dirty state, document replacement, and hosted save requests. Disposal cancels
  listeners, timers, animation frames, readers, and observers before clearing
  the root. The supported hosts each mount one editor or viewer per page. A
  viewer's controller exposes only `load(definition, overlay)`,
  `setOverlay(overlay)`, `selectNode(nodeId | null)`, and `dispose`, and its
  `onSelectionChange` callback reports the selected node. An overlay marks nodes
  as `active`, `ended`, `faulted`, or `cancelled`, with an optional badge and a
  label. Optional `reached` flags and `{ id, traversalCount }` flows live in
  separate viewer history maps; malformed entries, unknown ids, and invalid
  counts are ignored. Overlay loads/updates redraw edges and nodes. Historical
  nodes never add canvas tab stops or change the initial fit; selecting one
  through the host's textual list brings it into view without changing zoom.
  Current/final markers and history are independent. A hosted mount also receives an optional
  `timerSchedules` capability (`preview(request)`, `timeZones()`), which
  `workflow-editor-host.js` routes to the `[JSInvokable]`
  `PreviewTimerSchedule`/`GetTimerScheduleTimeZones` methods of
  `WorkflowEditor.razor`; Blazor calls the API with its own credentials and
  replies `{ status: ok|invalid|forbidden|unavailable, ... }`, never throwing to
  the editor. Without it the editor behaves as standalone. Beside it, an optional
  `signalCatalog` capability (`entries()`, `entry(name)`) routes to
  `GetSignalCatalog` (active entries in pages of 200, at most 1,000 summaries
  with 120-character descriptions and no fields; about 290 KB at 1,000 entries
  with 100-character names) and
  `GetSignalCatalogEntry` (`ok`, `missing`, `forbidden`, or `unavailable`). The
  editor asks for the list once per mount, for an entry when a selected signal
  event's name matches one or the name field changes, and keeps replies in
  per-mount state outside the model, history, saved baseline, and AI snapshots,
  as `cronPreview` does. Catalog text reaches the DOM only through text
  properties (`textContent`, option `value`/`label`), never through
  `selectField`, `field()`, a template string, or `innerHTML`. A failed or
  forbidden reply leaves the editor as standalone, and the save validator never
  checks the catalog.
- **Isolation**: CSS, DOM queries, theme, and keyboard handling belong to the
  mounting root. Responsive layout and inspector sizing use that container.
  Hosted mode uses the app's light appearance and a compact command bar;
  standalone mode retains its branding and theme toggle. Viewer mode also uses
  the light appearance. It removes the toolbar, authoring palette, diagram
  tools, and inspector from the page, keeps the dialogs hidden, keeps the pan
  tool, and records no undo history. Optional runtime-history decorations use
  their own classes, never authoring trace highlighting. It ignores editing shortcuts. Only Ctrl or Meta with
  the wheel zooms, so the plain wheel scrolls the page. Blazor owns API/auth,
  route, and saved-version metadata; JavaScript owns the editor subtree.
- **Rendering**: `render()` is the top-level redraw. It calls `renderLanes()`,
  `renderEdges()`, `renderNodes()`, `renderInspector()`, and `renderHint()`.
  The canvas is an `<svg>` with three layer groups: `#lanes`, `#edges`, `#nodes`
  (drawn in that back-to-front order).
- **Inspector**: The right-hand `<aside id="inspector">` is a context panel that
  edits whatever is selected (a flow node, a sequence flow, or a lane). Built
  dynamically via `field()`, `selectField()`, `variableRow()`, and
  `variableCheckbox()` helpers; `attachInspectorHelp()` adds a field's or
  heading's info button and help. The Type selector's graph-changing body lives in
  the named helper `changeNodeTypeFromInspector(node, nextType)` (before
  `renderNodeInspector()`); it returns `false` for a rejected transition (end
  or link-throw target with outgoing flows, or declined gateway-semantics confirmation) and
  `true` after all accepted-transition work. The selector adapter inside
  `renderNodeInspector()` owns both redraw decisions (`renderInspector()` on
  rejection, full `render()` on acceptance); the helper never redraws or
  touches history — history commits stay with the editor-root change/click
  handlers.
- **Interaction**: Pointer events on the SVG drive dragging nodes, dragging lanes
  (which moves their contained nodes), and resizing lanes. "Connect mode" lets
  the user click a source node then a target node to create a `sequenceFlow`
  between them.
- **Persistence**: `prepareWorkflowExport()` canonicalizes a copy, validates it,
  and returns the shared pretty-printed JSON used by both file and API saves.
  `save()` uses the File System Access API `showSaveFilePicker` when available,
  otherwise falling back to a download. `normalizeLoadedModel()` detects the
  schema and migrates supported legacy documents before `loadFromObject()`
  installs the result; malformed/unsupported input preserves the current document.
- **Seed data**: `seedSample()` builds the "Parallel Purchase Review" example.
- **AI authoring**: the hosted Blazor assistant owns the selected AI model, requirements, PDF extraction review,
  the conversation state, and proposal requests. It never receives provider keys.
  - **AI models.** Settings administrators (`Settings.RequiredRole`) manage the models on `/ai-models` and
    `/api/ai-models`. `AiModelSettingsService` stores them as one JSON array in engine setting `AiAuthoring.Models`
    (`AiModelSettingRules` owns the field, endpoint and 16-character minimum key rules) with a revision per model, and
    resolves a turn's `modelId` to a server-only `AiModelConnection` through `IAiModelStore`. Keys are write-only: never
    return them in a DTO, page or log, and never log or interpolate an `AiModelConnection` beyond its printed form, which
    omits the key. `EngineSettingsService` hides that row and refuses generic writes to it. Turns refuse a caller
    `X-Flowbit-AI-Key` header with `api_key_not_accepted`; the removed `WorkflowAi:OpenCode*` settings only warn.
  - **Editor operations.** Dedicated snapshot/apply operations preserve undo history, the saved baseline, and the locked
    workflow-family identity, rejecting stale proposals after document changes. Do not use `load()` or file import for
    AI edits.
  - **Engine.** One model agent controls authoring (the Flowbit AI Lab v3 approach) on Microsoft Agent Framework
    1.23.0, with Microsoft.Extensions.AI tool calling and the OpenAI .NET SDK against the selected model's
    OpenAI-compatible endpoint (`OpenAiCompatibleChatClientFactory`).
    - `WorkflowAiAgent` owns the three-line instructions; their fingerprint changes with their wording.
    - `WorkflowAiWorkspace` owns the six tools (`get_files_list`, `get_file`, `save_append_file`, `edit_file`,
      `validate_workflow`, `validate_item`) over the `WorkflowAiDocs` view (six guides plus canonical examples from
      `IAuthoringKnowledge`) and the agent's in-memory `workflow.json`/`open-questions.md`.
    - Instructions, tool names and tool descriptions are user decisions; do not change them, or add tools, without a
      request.
  - **Turns.** `WorkflowAiConversation` runs one turn:
    - the exact message, with credential values replaced and labelled page/catalog blocks;
    - the agent run;
    - the end-of-turn `WorkflowAiWorkflowCheck` with at most `MaxNudges` follow-ups;
    - then the proposal: restore credentials, lay out, and validate again with readiness.

    The host never edits the agent's workflow. Only layout fields change before a proposal.
  - **Limits.** 40 model requests, a 1,800-second run deadline, 32,768 output tokens per call, the reasoning effort
    configured per model, and no automatic retries; a stopped run pauses and Continue resumes it.
  - **Errors returned to the model** must name their code, JSON path, the element they are in, and the specific cause
    (`WorkflowAiError.Describe()`). Structural problems are all reported; definition rules give Flowbit's first error.
  - **Conversation state.** Each model call starts with a checkpoint (`WorkflowAiCheckpointingChatClient`): the stored
    session plus the not-yet-stored input. The state lives only in the open Blazor Server circuit and is untrusted when
    it returns. It is bound to the configured model's id, provider model name, endpoint and reasoning effort (not its
    key) and holds credential placeholders, never values or the provider key. Do not add a server-side session store
    without a request.
  - **Diagram changes.** A changed editor diagram replaces `workflow.json` before the next message, with the fixed sync
    line; an unchanged editor keeps the agent's file.
  - **Removed engine.** Removed engine settings (`ExecutionVariant`, enabled `RequirementsReviewEnabled`) fail with
    `provider_configuration`; other removed settings are ignored with a startup warning.
  - **Telemetry.** Metadata-only `Flowbit.Ai.Authoring` spans and metrics must never contain prompts, workflow, source,
    path or exception text.
  - **Proposals.** Only a fully validated final proposal may reach the editor apply operation; generation and
    checkpoints never save the workflow.
  - **Shared checks.** `WorkflowDefinitionReadinessChecker` owns the reusable catalog, shared-service durability,
    lock-order, and publication checks called by both definition lifecycle operations and read-only authoring
    validation, including the signal catalog check, whose problems a proposal lists as save or publication
    blockers while the agent itself never sees the catalog. Tests use mocked HTTP only; billed provider runs need explicit authorization. See
    [AI authoring](docs/ai-authoring.md).
- **Save validator**: `validateModelForSave(candidate)` is a thin entry point.
  Each call builds a fresh context with `createSaveValidationContext(candidate)`
  (error accumulator, candidate arrays, lookup maps, structural adjacency, and
  reachability helpers), then executes named `validateSave*` phase functions in
  a fixed order: attributes, workflow key, unique ids, role sources, task
  distribution, inbox visibility, assignment, user-task due date and priority,
  variable names, FlowInfo and gateway expression usage, shared bindings,
  script tasks, variable contracts, variable presentation, declared producers,
  async/job/timer settings, per-node-type settings (error boundaries, wait
  boundaries, then `validateSaveCallActivities`, which mirrors
  `CallActivityRules.FindLocalProblem`, the message, timer, and conditional
  events, then `validateSaveSignalEvents` and `validateSaveSignalThrows`), end
  events, link events
  (`validateSaveLinkEvents`), node types, gateway
  topology, graph scopes, entry identity, signal starts
  (`validateSaveSignalStarts`), and multi-instance outcomes. Rule helpers such as `validateTypedOutputMappings`
  and `validateRuntimeOutputTarget` stay shared across phases. The whole
  validator lives between the `// BEGIN/END WORKFLOW SAVE VALIDATOR` markers and
  must return the same ordered error array for the same candidate;
  [EditorValidatorCharacterizationTests](Flowbit/tests/Flowbit.Tests/EditorValidatorCharacterizationTests.cs)
  pins those ordered arrays.

The editor is dependency-free at runtime. Its save validator and selected editor
helpers are covered by the `Flowbit/tests/Flowbit.Tests` test project; visual and
pointer interactions still require manual in-browser validation.

## Mandatory real-browser UI verification

For every change affecting HTML, CSS, rendered layout, or pointer/keyboard
interactions:

1. Run the relevant automated tests.
2. Serve the relevant application over localhost and open it in a real browser.
3. Exercise the changed behavior with real clicks, typing, keyboard input, and
   pointer drags, as applicable.
4. Inspect the rendered layout at relevant viewport widths and check the browser
   console for errors and warnings.
5. Jint, jsdom, DOM stubs, simulated browser environments, and unit tests do not
   count as real-browser verification.
6. If real-browser testing is unavailable, do not claim that the UI is verified;
   clearly report the limitation.
7. In the final response, report separately:
   - the automated test command and result;
   - the browser and localhost URL, interactions exercised, viewport sizes, and
     console result;
   - a screenshot when the visual appearance changed.

A repeatable Chromium smoke suite exists at
`Flowbit/tests/Flowbit.BrowserTests/` (outside both solution files). It runs the
real copied editor and the real published API/UI over localhost with a
disposable PostgreSQL container; see its
[README](Flowbit/tests/Flowbit.BrowserTests/README.md) for setup and the
E1–E25/H1–H19/R1–R20 coverage matrix. It is the baseline for editor/runtime UI changes,
but it does not replace scenario-specific manual verification: the native
file-picker success/cancel path, visual comparisons, and behaviors outside the
matrix still need the manual steps above.

The separate local Worker-enabled acceptance suite at
`Flowbit/tests/Flowbit.BrowserAcceptanceTests/` also stays outside both solution
files and the existing GitHub CI jobs. Its
[README](Flowbit/tests/Flowbit.BrowserAcceptanceTests/README.md) documents the
explicit durable stack, fixture-owned Worker lifecycle, real API response gates,
historical-host overrides and evidence. A stack may own several Workers
(`StartAdditionalWorkerAsync`, with a hard `KillAsync`), and the webhook collection
owns a verifying webhook receiver whose scripted answers never change Flowbit's
requests or rows. The ordinary smoke fixture remains
Worker-free. Test-only gates must forward real API responses unchanged and must
not inject application state or edit database rows to manufacture acceptance.

---

## Runtime engine (`Flowbit/`)

### Automatic multi-instance activities (TASK-05)

`multiInstance` on a `serviceTask`, `scriptTask`, or `callActivity` makes an automatic
body (`AutomaticMultiInstanceRules.IsAutomaticBody`) that saves, publishes, and runs on
every host; there is no feature switch. Publication goes through the ordinary durable
gate (`WorkflowDurableProcessing:PublicationEnabled`,
`WorkflowDefinitionReadinessChecker.EnsureDurablePublicationAllowed`), and the editor,
standalone and hosted alike, always shows the controls. Every node type with a body has
an adapter: service and script bodies enter through their `asyncBefore` job and run
`multiInstanceItem` jobs dispatched by node type in
`WorkflowEngineService.AutomaticMultiInstanceItems.cs`; call bodies enter through
`multiInstanceStart` and run their items as call invocations. Never let an automatic
body run as one ordinary activity, and add `multiInstance` to another node type only in
a change that completes its entry, item, failure, and cancellation paths.

**Call adapter (TASK-05D).** `WorkflowEngineService.AutomaticMultiInstanceCalls.cs` owns
call bodies; they never use the service/script `asyncBefore` entry or `multiInstanceItem`
jobs. Routing queues a `multiInstanceStart` job (token wait `multiInstanceStart`,
`CK_workflow_jobs_multi_instance_start_shape`) before it reads any of the body's shared
rows, because the lock-order proof treats a body as a pre-node boundary. That job takes
the target family's lock before the parent's runtime locks, checks the call depth once,
and resolves and checks the published default once; `InitializeBodyAsync` keeps the
pin only for a nonempty collection, and a nonempty body without one fails before any
body row exists, through the same entry exit as REST/script (`HandleAutomaticEntryFailureAsync`,
catch-all at once, otherwise retries then an incident). Admission runs only in the
dispatch job (`DispatchCallsAsync`): each admitted item gets a reserved invocation with
no inputs and its `callStart`, and reads no shared row. The root's open-call limit is
back-pressure: items stay pending and the dispatch parks with `callCapacity`, also after
admitting only part of its window (a partial admission never completes the dispatch, or
nothing would retry until one of the body's own items settled), and only a body with
nothing in flight at the longest backoff opens `call_capacity_exceeded`. An item incident
opens only after the item's fence is checked again in the incident's own transaction,
because a sibling's failure may have cancelled the item since the failure was found. An item's `callStart`
runs a parent-only stage transaction (shared inputs and output fences on the item, mapped
inputs on the invocation, and the `sys.*`/`config.*`/`setting.*` values the local-output
defaults and validations reference, read as the fixed `callActivity` actor; an item never
reads its body's aggregate, so validation refuses it as an input source), then a start transaction that takes the family lock first and
starts the pinned version with the saved inputs; neither `callStart` transaction holds
the family lock and a parent shared row together, and every transaction that takes the
family lock takes it first. Its `callResume` saves the mapped candidate, commits,
then publishes it, settling the invocation and acknowledging the message in the same
transaction. A failed item settles its own invocation before the body abandons the
others, so a finished child never gets a cancel message. Execution positions never
show an item's invocation as the body token's call.

**Shared item protocol.** `WorkflowEngineService.AutomaticMultiInstanceItems.cs` owns
what the service and script adapters share: one dispatch by node type for a body's
`asyncBefore` entry job and its `multiInstanceItem` jobs, body entry through
`InitializeBodyAsync`, staging, candidate save, publication, and the authored-failure
and refusal exits. The item-owner lock takes instance, token, body, item, then job.
An adapter names the instance inputs its body freezes, supplies the staged
environment, and produces an item's candidate; it never writes runtime variables or
advances a token. An authored failure's `TaskExecutionOutcome` carries the HTTP
status only when a REST response supplied one.

**Script adapter (TASK-05C).** `WorkflowEngineService.AutomaticMultiInstanceScripts.cs`
runs each script item as stage, evaluate, save, publish in separate transactions:
no runtime or shared lock is held while NCalc or Jint runs, and an item whose
candidate is saved goes straight to publication on every later attempt. It freezes
an NCalc body's referenced instance inputs and every stored name for JavaScript,
never the body's own aggregate target or its collection, which the snapshot already
holds once; NCalc items stage only the `config.*`/`setting.*`/`sys.*` names they
reference, JavaScript items all of them. An entry failure (a source that cannot be
frozen) takes the catch-all boundary through `EnterAutomaticErrorBoundaryAsync`, the
same route as a body's own error: Error-phase locks only and a validated error
target, never ordinary pass-through and the node's ordinary lock plan.
`EvaluateAutomaticScriptItem` uses its own `IScriptContext`, never
`EngineScriptContext`: writes resolve to declared locals or writable shared aliases
outside the reserved collection/aggregate/error targets, one key through two aliases
fails, and fences narrow to the aliases written. Failures take exactly one exit:
authored script/output failures follow the node's job policy (`CaptureItemFailureAsync`
or retry, then an incident); size refusals go through `RefuseItemResultAsync`; a
shared value conflict opens `output_version_conflict` over the saved candidate. A
JavaScript stage locks every shared binding of the definition except the body's
collection key, read-only bindings and its own aggregate included: writable bindings
as targets, the rest as conservative reads. Those reads are `OptionalReadAliases`,
absent when unset, while statically named dependencies still fail closed. Save refuses
an NCalc or REST expression or template, or any local output's, that names the body's
own aggregate, which items never receive.

**REST adapter (TASK-05B).** `WorkflowEngineService.AutomaticMultiInstanceServices.cs`
runs each REST item as stage, invoke, map, save, publish. A body freezes exactly the
instance names its URL, header and body placeholders, mapping default templates and
validations, and local outputs reference (`AutomaticServiceReferencedNames`, never a
text match), and an item stages only the referenced `config.*`/`setting.*`/`sys.*`
names. The request is rendered again from the saved context on every attempt, so
`sys.jobId` stays stable and a rotated credential never reaches an item that already
staged. No lock is held during HTTP. `MapAutomaticServiceItem` maps a 2xx in memory
through `ResolveTypedOutputs`; the status target receives this response's status
before any validation runs. The saved candidate is the only durable record of a
success: never use the job's result-ready row for an item, because incident retry
decides publication-only recovery from the candidate alone. Template, transport,
timeout and non-2xx failures are `service_task_failed` with the response's selectable
status; mapping and output-contract failures are `multi_instance_result_invalid`,
selected by the 2xx status; a validation failing only at publication has no status,
so only a catch-all catches it. A failed item publishes no status, and the error
variable receives the code; a call or mapping failure records on the item and its
node visit a description that names the HTTP status, or says no response arrived,
and never holds request or response data. Publication repeats only the validations of mappings that filled
their targets, from the response or a mapping default; the candidate records those targets, because a local
output's default is in the candidate whether or not a mapping wrote it. A statically read shared alias with no value stops
staging with a `job_conflict` incident, never a boundary. REST effects are at least
once: a crash between the call and the candidate save resends with the same `sys.jobId`.

`AutomaticMultiInstanceRules` owns the common authored contract, including dedicated
local output declarations; the migrators preserve automatic settings and invalid
imports for validation. `IAutomaticMultiInstanceRepository` separates automatic
body/item state from human tasks. Existing execution rows default to `userTask`;
human readers explicitly filter that kind. Automatic progress uses a separate
DTO collection, never human `MultiInstance`/`MultiInstances` fields.

`AutomaticMultiInstanceCoordinator` owns shared item admission, candidate storage,
and publication operations under the caller's ambient transaction and locked
instance/gateway/token. Lock body/items before jobs and shared rows. Commit the
candidate-storage transaction before publication; a rollback must never erase the
only accepted external result. Shared candidates, inputs and local results belong
to the item/body and survive job retention. `AutomaticMultiInstanceValues` owns
bounded snapshots and index-ordered aggregate envelopes; `AutomaticMultiInstanceLimits`
owns the 1–1,000 concurrency parsing/fallback/cap contract. Every automatic size
limit counts `JsonbText.ByteCount`: the bytes PostgreSQL prints for the stored
`jsonb` (`octet_length(value::text)`, with spaces after commas and colons and numbers
in full), the measure the size check constraints use. Never measure compact JSON
for a limit a database check also enforces; the code must refuse first.

Retain FlowInfo once on the body at successful initialization. Rebuild local
defaults from frozen inputs for each actual execution attempt. Only explicit
`output_version_conflict` recovery refreshes saved publication fences; other
incident retries retain them. `AutomaticMultiInstanceItemFence` supports ordinary
item leases and invocation-aware callStart/callResume leases under parent locks,
without locking the child instance. Calls use the fixed system actor, no caller
claims or job-attempt expression context; their adapter owns invocation settlement
and message acknowledgement. Item visits retain incoming-flow and completion attribution;
shared writes link the retained visit. Progress matches the exact activation and
batch-loads current control incidents independently of item counts.

The coordinator also owns initialization/reset, durable capacity backoff,
saved error-route capture, and aggregate publication. The engine supplies its
`IAutomaticMultiInstanceLifecycle` graph callbacks for timer/conditional lifetime,
notification draining, cancellation and continuation. Dispatch/completion jobs
use the reserved control slot; a capacity wait reuses its persisted result-ready
job without consuming another activity attempt. Item publication keeps a dispatch
wake of the current control generation that is queued, or leased but not yet past
the instance lock, when it leaves the control state unchanged (body running, nothing
blocking admission, not the last item): that wake runs after the commit and admits
against the published state. Every other wake is superseded before shared locks, as
before. Check for a body's control job with `HasOpenControlJobAsync`, never by
listing the instance's open jobs. Exact automatic access phases
separate initialization, staging, item publication, aggregate publication and the
selected error route. Shared collection reads always use the body snapshot after
initialization. The monotonic lock proof treats these durable phases separately.
Error routing uses the saved winning route and current completion fence, acquires
the selected error phase's live dependencies, and validates the target before
writing. It does not introduce a separate error-value snapshot or version policy.
Initialization resolves concurrency from current settings and the newly frozen
item count, rather than a caller's earlier collection count.

Automatic entry and items never create a duplicate parent node visit. Fresh
database activation/lease fences protect every mutation; cancellation cleanup
can still settle work after the owning token has moved. Uncaught deterministic
aggregate failures end the token with `multiInstanceFailed` and a stable,
value-free fault code. An item result that retrying cannot change goes through
`RefuseItemResultAsync`: the body stops at once, publishes nothing, then takes its
catch-all error boundary or faults the same way.

An item is blocked while its own `multiInstanceItem` job, a call item's
`callStart`, or the child-owned `callResume` delivering its result (found through the
parent's invocation) has an open incident. Progress and admission read this from the
incident; never write body or item rows when an incident opens, because that runs
from job-side locks and would invert the runtime lock order. Only `multiInstanceItem`
jobs carry `AutomaticMultiInstanceItemId`; call messages reach the item through their
invocation, and incident retry checks an open body only for the item, dispatch and
completion kinds. A nonempty call body stores its target pin at creation
(`CK_multi_instance_executions_call_pin_shape`). `CancelActiveMultiInstancesForTokensAsync`
handles human executions only; automatic bodies settle through their own repository.
Settling a body clears its items' staged inputs and candidates. Item-local outputs are
never stored instance variables: conditional, timer-expression, inbox-visibility and
version-compatibility analysis must skip them, as `CallActivityRules.SourceDeclarations` does.
Common hooks and tests
do not substitute for real Worker/browser release evidence. Record those gates in
[TASK-05A](docs/enhancements/task-05a-multi-instance-core.md) before changing its
release status.

### Waiting-task role policies

`userTask.rolesVariable` and selectable non-default outgoing-flow
`rolesVariable` reference declared process `string[]` variables (instance or
shared). A task/MI execution captures task and action roles together on entry
in immutable `user_task_role_policies`; `user_tasks.Roles` remains the SQL inbox
membership projection. Pending activation, variable changes, and reassignment
preserve that policy. Inbox action checks batch-load exact policy IDs from the
SQL page; do not evaluate role variables or query policies per task.

`taskRoleManagementRoles` is independent of assignment, cancellation, and
action authority, and empty disables it. `IUserTaskRoleManagementService`
owns the four GET/POST role operations on normal user tasks and multi-instance
executions; those handlers inject it directly. The engine no longer implements
or forwards them. The service manages persisted active/pending work, uses the
established lock order, replaces the immutable policy with optimistic
`expectedRolePolicyId`, preserves ownership and completed-item history, and
emits one `taskRolesChanged` history event. A multi-instance edit updates its parent
and every unfinished child atomically. A stale identical retry is unchanged
success; a stale different edit is 409. Runtime definition objects are cached:
project effective roles with `WithResolvedRoles`, never mutate authored flows.

Dynamic and manual lists are bounded to 100 entries and 300 Unicode scalars
per trimmed role; normalize and deduplicate case-insensitively. Invalid dynamic
values fail closed; explicit literal/manual empty lists remain unrestricted.
Role sources and captured action contracts are version-switch blockers for open
work; adding only manager permission is compatible. The additive migration must
precede all API/Worker upgrades before enabling the feature; mixed legacy
replicas are unsupported.

`Flowbit/` is a separate .NET 10 solution for running workflow instances
from the JSON definitions produced by the editor. It preserves the editor's JSON
format rather than normalizing the definition into node/flow tables.

Projects:

- `src/Flowbit.Api` - API layer: Minimal API endpoints, OpenAPI, startup
  composition, and automatic development migration application. The additive
  migrations seed safe default settings in every environment where they run.
- `src/Flowbit.Service` - Service layer: workflow engine behavior,
  definition validation (`WorkflowDefinitionValidator` behind
  `IWorkflowDefinitionValidator` owns the authored/normalized definition rules,
  while `WorkflowDefinitionService` keeps definition lifecycle orchestration
  and DTO mapping, delegating publication gates, shared-catalog binding checks,
  and durability/lock-order checks to `WorkflowDefinitionReadinessChecker`,
  also used by read-only AI authoring), sequence-flow condition evaluation
  (`SequenceFlowConditionEvaluator`, NCalc), the focused instance list/search
  query service (`WorkflowInstanceQueryService` behind
  `IWorkflowInstanceQueryService`, injected directly by list/search endpoints),
  the instance detail/execution projection service
  (`WorkflowInstanceProjectionService` behind `IWorkflowInstanceProjectionService`,
  which owns detail assembly, execution-position projection, grouped
  multi-instance progress, and version-change/variable-update audit loading;
  detail GET injects it directly after actor validation, while the engine
  retains it for command detail, slim-ack, and progress projections), the
  waiting-task role-management service (`UserTaskRoleManagementService` behind
  `IUserTaskRoleManagementService`, which owns permission checking, waiting-scope
  loading, replacement validation, policy comparison, DTO mapping, audit
  assembly, and transaction ownership; the four role endpoints inject it
  directly, and the engine neither implements nor depends on it), shared
  runtime response mapping helpers (`RuntimeProjectionMapper`), service
  interfaces, repository ports, and DI extension.
- `src/Flowbit.Infrastructure` - Infrastructure layer: EF Core,
  PostgreSQL/Npgsql, JSONB mapping, migrations, repository implementations,
  scriptTask JavaScript execution (`JintScriptEvaluator`, sandboxed Jint), and
  unit of work.
- `src/Flowbit.Shared` - shared DTOs and C# model for the editor JSON.
- `src/Flowbit.Ui` - Blazor Server UI that calls the API through a typed
  `HttpClient`.

Storage follows the hybrid design:

- All Flowbit tables, owned sequences, indexes, constraints, and EF migration
  history live in the fixed PostgreSQL `flowbit` schema. Table names below are
  shown without that schema qualifier for readability.
- **Connection defaults.** `AddInfrastructure` passes `ConnectionStrings:Flowbit`
  through `FlowbitConnectionDefaults.Apply`, which adds automatic statement
  preparation (`Max Auto Prepare=200`, `Auto Prepare Min Usages=2`) and
  `-c jit=off` unless the string sets them, and builds the runtime, retention,
  and webhook pools from the result. Build any new pool from that string. The
  node-execution search runs through `CustomPlanScope.RunAsync`, which runs it in
  a transaction with `SET LOCAL plan_cache_mode = force_custom_plan`, because its
  generic plan was much slower on large data. Replanning costs milliseconds per
  call: on the inbox, which every task action reads, it cost 5–17% of
  throughput, so measure a read's request rate before adding it to the scope.
  Keep session state out of request and job code: any setting is `SET LOCAL` in
  a transaction and any advisory lock `pg_advisory_xact_lock`, so a
  transaction-mode pooler such as PgBouncer stays safe; only the Worker's two
  `LISTEN` connections hold a session. A
  prepared statement fails once per pooled connection with `0A000` after a
  migration changes a column it returns, so hosts stop or restart around
  migrations. The API warns at startup when its string sets no
  `Maximum Pool Size`. An index that EF would add for a foreign key is skipped
  when a partial index starts with the key's columns, as
  `IX_gateway_executions_InstanceId` showed (PERF-01); declare a full index when
  the key is read without the partial predicate.
- **Reads at scale (PERF-01 phase 2).** The inbox is one statement for its total and
  page. Its `task_candidates` stage selects through indexes every active task the
  actor could see (assigned to the actor, unassigned with one of the actor's roles
  through `IX_user_tasks_open_pool_roles` on `flowbit.lower_text_array("Roles")`,
  unassigned with none through `IX_user_tasks_open_pool_no_roles`, or owned by a
  delegator), then `base_candidates` applies `BuildInboxWhere`'s whole `WHERE`
  unchanged, so a candidate set may be wider than the result but never narrower.
  The selections stay disjoint for `UNION ALL`, and instance and business-key filters
  narrow each of them. A new way to own a task must add a selection there;
  `InboxStatementComparisonTests` compares the statement with the replaced ones
  (`ReferenceTaskStatements`), and the reference is retired with the next change of an
  inbox rule. `user_tasks` autovacuums once dead rows reach 1% of the table
  (`HasStorageParameter`, migration `LowerUserTaskVacuumThreshold`, which keeps a value the
  deployment set itself): a GIN scan cannot mark an entry dead, so every pool inbox reads
  the entry of each task that left its pool until a vacuum. Give a GIN index on another
  often-updated table the same check. Task management decides its manager-role check once
  per definition version. Test an optional multi-instance execution with
  `ut."MultiInstanceExecutionId" IS NULL`, not `mie."Id" IS NULL` after the left join,
  whose estimate made PostgreSQL join every open task one at a time. The node-execution search
  sorts the set of matches for a page when it has at most 2,000,000. `SearchReadScope`
  bounds the count and page of the inbox, task management, task distribution, the
  instance list, and the node-execution search with `SET LOCAL statement_timeout`
  (`WorkflowSearch:TimeoutSeconds`, 15 by default, below the connection's command
  timeout) and turns a cancelled statement into `400 search_too_broad`; a new search
  over unbounded data belongs in it. `IX_workflow_jobs_queued_due` serves the
  Worker's wake-up and queue statistics; compare a due time with
  `(SELECT clock_timestamp())`, never with `clock_timestamp()` itself, where an index
  should bound the scan.
- **Snapshot reads.** A read whose response is built from several statements runs in
  one repeatable-read snapshot through `SnapshotReads.ReadInSnapshotAsync`
  (`IUnitOfWork.BeginSnapshotReadAsync`): instance detail (`GetDetailAsync`), the
  instance list and search, task management and task distribution with their searches,
  and the node-execution search and detail. Without it, a transition committing between
  the statements showed an instance's new positions beside its old variables, which
  broke acceptance scenarios that polled detail. Inside a caller's transaction the read
  shares it: the engine reads detail there only while holding the instance's lock. A
  command that returns detail (start, take flow, claim, reactivation, version change, an
  administrative action) reads it after its commit, in a snapshot. The snapshot takes no
  lock and writes nothing, its `BEGIN` travels with the first statement, and ending it
  never clears the change tracker. `SearchReadScope` and `CustomPlanScope` treat it as a
  caller's transaction and set their `SET LOCAL` values back afterwards. The inbox is not
  in it: its tasks, their instances' values, and its total are one statement.
  - **A snapshot is not a locking transaction.** `AppDbContext.InSnapshotRead` is true
    while one is open. A repository that trusts tracked entities because "a transaction is
    open" must test `AppDbContext.InLockingTransaction`, never `CurrentTransaction`:
    `ListComplexGatewayStatesAsync` returned no states to a snapshot read whose instance
    was still tracked. The runtime reads that lay tracked entities over stored rows do so
    through `TrackedOverlay`, which is empty in a snapshot, because what a command still
    tracks is only as new as its commit and the snapshot may be newer.
  - **Tests.** `InstanceProjectionTests` holds a lock between two of a read's statements
    and commits a transition there; `SnapshotReadCoverageTests` checks that every
    statement of each route runs in one repeatable-read transaction. A new read that
    pairs rows from separate statements belongs in the snapshot and in that test.
- **Worker lease rounds (PERF-01 phase 4).** `WorkflowJobRepository.LeaseRunnableAsync`
  is one round, and a dispatcher runs one round at a time, so a finished job's slot
  stays empty for as long as a round takes. A round is four round trips whatever it
  leases; keep it so. It reads the candidates of both queue classes in one
  `NpgsqlBatch` (the exhausted leases, then for each class the recovered results, the
  expired leases, and the queued jobs, each locking its rows with
  `FOR UPDATE SKIP LOCKED`), chooses in memory (`ChooseLeaseCandidates`), leases in a
  second batch (`LeaseChosenAsync`), commits, and reads the leased jobs. Exhausted
  leases become incidents before any job is chosen, and the candidates are then read
  again.
  - **The choice.** One job for each fairness key over both classes; inside a class
    recovered results, then expired leases, then queued jobs; share jobs inside
    `MaxSignalShareCount`, and a candidate the allowance leaves out is not replaced in
    that round. `ActivityFirstCount` activity jobs come first, then control jobs, then
    activity jobs for the slots left inside `MaxActivityCount`. The request's default
    of 0 keeps control jobs first, which every caller and test helper that processes
    one job at a time relies on. Only `JobDispatcher` passes more:
    `FlowbitWorker:GuaranteedActivityConcurrency` (unset, half of `ActivityConcurrency`
    rounded up) minus its running activity jobs, share jobs included, and never more
    than its free activity slots. The option holds no slot empty. Its default is a user
    decision; do not change it without a request.
  - **The lease batch.** The advisory locks of the chosen activity jobs' instances
    come first, in ascending id. The count against `MaxPerInstance` is a condition of
    the lease update, under that lock. Each attempt statement names the round's new
    lease token, so an attempt row is written only for a job its update took. The
    reader steps over statements that return no rows, and each lease update returns
    its job id, which the round checks.
  - **The ranking statement** (`QueuedCandidatesSql`) ranks a frontier, the first due
    jobs of a class in queue order (64, or eight for each candidate asked for), and
    ranks every due job, in the same statement, only when the frontier is full and
    holds fewer fairness keys than asked for. It must return what ranking everything
    returns. The frontier is read one priority at a time, found by a probe of the
    queue index: one ordered scan over all priorities has no bound on the due time and
    read every queued job of the class when none was due. Flowbit creates every job
    with priority 0; a feature that adds priorities must keep them few.
  - **Its plan.** It finds the instances at `MaxPerInstance` once (`busy`), never
    with a check for each candidate, which rescanned every running activity job about
    70 times a round. The batch runs it between `SET LOCAL enable_sort = off` and
    `SET LOCAL enable_sort TO DEFAULT`: the queue's partial indexes keep the pages of
    past backlogs (38 jobs over 2,147 pages), and with statistics of a small queue
    PostgreSQL otherwise read every queued job of both classes through
    `IX_workflow_jobs_status_updated_id` and sorted them. Keep both when changing it,
    and time a change with `sql/lease-ranking.sql` on a database a load run has used.
  - **Dead entries a scan can skip.** The five changes of a leased job's state (stage,
    result ready, complete, retry, incident) lock the row with `FindFencedTrackedAsync`
    and save without EF's automatic savepoint, as every save has since phase 5 (below).
    Inside the savepoint the update ran under a subtransaction id, the replaced row
    version got a multixact as its xmax, and PostgreSQL never marks the index entry of
    such a version dead during a scan: the round's expired-lease statements and its
    `busy` set read the entry of every job that had left `running` until the next
    vacuum, 2–8 ms a statement late in a day of load runs.
    `JobStateChangesSaveInTheLockingTransactionWithoutASavepoint` checks each change
    through the row's `xmin` and `xmax`.
  - **Tests.** `LeaseRoundComparisonTests` runs `ReferenceLeaseRound`, the round as it
    was before this phase, beside the repository's round over generated queues and
    expects the same jobs, order, and job and attempt rows. Retire the reference with
    the next change of a lease rule; do not maintain it. The load test's
    `sql/lease-ranking.sql` carries a copy of the ranking statement, which a test keeps
    equal. `LeaseRoundGuaranteedShareTests` covers the share.
  - **Telemetry.** `flowbit.worker.queue.lag` carries a `queue` tag, and `/metrics`
    exports the lag and the runnable depth of each class and
    `flowbit_worker_acquisition_empty_total`; share jobs stay out of every lag series.
- **Statements for each transition (PERF-01 phase 5).** Two tests guard what a
  transition sends and writes; the phase's later steps change the engine's transaction
  code behind them.
  - **Budgets.** `PurchaseRequestBudgetTests` sends the load test's purchase request,
    plain and with the board vote, and holds each request to its connections taken from
    the pool and its round trips (`DatabaseRoundTripCounter`: EF commands, savepoint
    statements, commits, rollbacks). A change that needs more must raise the budget in
    the same commit; a change that needs less lowers it to what it reached. The
    characterization harness counts the same for each Worker job it processes
    (`CharacterizationRun.Jobs`), and `VerifyAsync` holds every job to its kind's
    connections (`AssertJobConnections`); `FLOWBIT_JOB_PROFILE=<file>` lists every job
    of a run with its counts.
  - **Characterization.** `TransitionCharacterizationTests` runs 54 scenarios, each in a
    database cloned from a migrated template, through an API host whose Worker jobs the
    test leases one at a time (`CharacterizationRun`), and compares every response and
    every row with its record under `Flowbit.Tests/Characterization/`. Ids stay as they
    are, times and byte counts of stored JSON become `<time>` and `<size>`, and uuids
    their order of first appearance. Each scenario
    asserts the case it is named for. A difference means a transition wrote something
    else. Record again (`FLOWBIT_RECORD_CHARACTERIZATION=1`) only for an intended change
    of what transitions write, review the diff as that change, and never edit a record by
    hand. Scenario definitions get ids from `900000000 + number * 1000`, because
    `GatewayTopologyCache`, `TimerExpressionPlanCache`, and `DefinitionRuntimeFactsCache`
    are static and keyed by the definition id alone; give a new scenario a number of its own.
  - **No automatic savepoints.** `AppDbContext` turns EF's automatic savepoint off in its
    constructor, for every host, so a save inside a transaction sends its batches and
    nothing else: two round trips fewer for each save, and the rows a transaction locked
    and updated get no multixact. A save that fails fails its transaction, which every
    caller already let roll back. A save that catches a database error and goes on in the
    same transaction must call `AppDbContext.SaveWithSavepointAsync`; three do, each
    reading the existing row after a unique violation: `WorkflowJobRepository.EnqueueAsync`
    for a job that names a timer or conditional-boundary occurrence,
    `TimerSubscriptionRepository.CreateAsync`, and
    `ConditionalBoundarySubscriptionRepository.CreateManyAsync`. Such a save also flushes
    every other pending change inside its savepoint. A missed one is loud: the next
    statement fails with `25P02`. `SavepointSaveTests` covers the three duplicates, a
    failing ordinary save, and the `xmin` of the rows a task action updates.
  - **One connection for a request.** `MapFlowbitApiEndpoints` maps every route inside a
    group with `ScopeConnectionFilter`, which holds the request scope's connection through
    `IScopeConnection` while the handler and its filters run, and releases it before the
    response is written and after a throw. `ScopeConnection` sets
    `AppDbContext.HoldsConnection`, and `HeldConnectionInterceptor` (added in the context's
    `OnConfiguring`) suppresses Entity Framework's closes meanwhile, so the connection opened
    for the first statement serves the rest and a request that never reaches the database
    takes none; the release closes it. A host that registers no `IScopeConnection` passes
    requests through. Inside a request,
    never take a second connection from the runtime pool: read through the context's
    connection, as `WorkflowJobRepository.GetQueueStatisticsAsync` does, or requests that each
    hold one and wait for another can exhaust the pool (`ScopeConnectionTests` runs eight
    requests on a pool of two). Release the connection before anything that waits on
    something other than the database; a route that can run long without it is marked
    `.WithoutScopeConnection()`, as the AI extract and turn routes are. Retention and
    webhooks use pools of their own. A Worker job holds none: most kinds take one
    connection as they are, and a hold for script, REST, call, and signal-delivery jobs
    was measured in step 5 and gave no more jobs a second, so do not add one without a
    new measurement. A durable REST job's call runs with no transaction open.
  - **Statements with nothing to do.** `DefinitionRuntimeFacts`, cached by immutable
    definition id in `DefinitionRuntimeFactsCache` beside `GatewayTopologyCache`, says
    what a definition can never need, and the engine leaves that statement out.
    - **By the definition:** the reads after routing for claim inheritance (the whole
      history, the active tasks, and each task's token), for assignment inheritance, for
      multi-instance user tasks to initialize, and for inclusive merges to release. Each
      fact is built from the node test the engine applies to the rows it reads
      (`InheritsClaim`, `InheritsAssignment`, `IsMultiInstanceUserTask`); change a test
      there, never in the engine's loop alone.
    - **By the task row:** the inbox-visibility statement, when the `UserTaskRecord` the
      request holds has `HasInboxVisibilityCondition == false`. Null means the reader did
      not say, and the statement runs; only `ToRecord(UserTaskEntity)` sets it.
    - **By what is stored:** where a token leaves a node
      (`CancelAttachedBoundaryWaitsAsync`, which takes that node), the cancellation of
      timer subscriptions and timer jobs unless the node is a timer event or hosts a timer
      boundary (`MayOwnTimers`), of conditional-boundary subscriptions unless the
      definition has a conditional boundary, and of signal subscriptions unless it has a
      signal wait. The version-change blockers for open subscriptions
      (`open_timer_node_missing`, `attached_timer_contract_changed`, and the
      conditional-boundary pair) keep these true. Instance cancellation, a cancelled
      gateway scope, terminate and error ends, and a boundary interrupt
      (`CancelDurableWorkForTokensAsync`, `InterruptBoundaryHostAsync`) still send every
      cancellation.
    - **A new kind of row that a token or an instance can own** needs its cancellation
      where a token leaves a node, and a fact with a checked skip if that cancellation is
      to be left out. A new place that creates a timer subscription for a token must make
      `MayOwnTimers` true for the node the token rests on.
    - **Checked skips.** `WorkflowDiagnostics:VerifySkips`, for test hosts only (the API
      and the Worker warn at startup), runs every skipped statement after all and throws
      `SkippedStatementException` when it changes a row or its result would have led to
      work. After changing a skip, run the full suite and both browser suites with
      `WorkflowDiagnostics__VerifySkips=true`; `FLOWBIT_SKIP_PROFILE=<file>` makes the
      test process write how many skips it verified and each one it refuted.
      `SkippedStatementTests` holds each skip's boundary case and provokes two refusals
      on purpose, and `PurchaseRequestBudgetTests` pins its host to the unchecked mode.

- Workflow definitions are immutable/versioned JSONB snapshots in
  `workflow_definitions`. Each row also carries `WorkflowKey`, an indexed string
  stamped from the editor JSON model `id` on every save; it is the same across all
  versions of a workflow, so it acts as a stable cross-version key for instance
  search (see the workflow key search below).
- Runtime state is normalized in `workflow_instances`, `execution_tokens`,
  `user_tasks`, `node_executions`, `instance_variables`,
  `instance_variable_current_values`, `instance_history`,
  `sequence_flow_occurrences`, `sequence_flow_summaries`, and
  `message_delivery_receipts`. An instance row
  owns lifecycle status and timestamps but no longer stores a single current
  step or claim. `execution_tokens` own execution position and its node snapshot;
  `user_tasks` are work items created when a token rests on a `userTask` and own
  roles, claim requirements, claimant, and task lifecycle timestamps. The current
  engine supports multiple active execution tokens per instance; a multi-instance
  user task can own many active or pending work items beneath its parent token.
- `workflow_instances` snapshots the stable `WorkflowKey` and private nullable
  `IdempotencyKey` for keyed starts. Permanent ownership lives in
  `workflow_idempotency_claims`, keyed by `(WorkflowKey, IdempotencyKey)` with
  deterministic `C` collation and a unique, restrictive link to its owning
  instance. Business-key ownership remains separate in
  `workflow_business_key_claims`; transport idempotency and domain identity are
  deliberately independent contracts.
- **Token/task projections.** Instance list node filters and current-node display
  are projected from the latest execution token. Inbox reads query active
  `user_tasks` directly and apply claim/role predicates there; they do not infer
  work from `workflow_instances`. Inbox ordering defaults to task
  `UpdatedAt DESC, Id DESC`, but callers may select the documented task or
  instance fields and direction. Sorting remains in PostgreSQL and is applied
  after one-per-actor representative selection, before paging and enrichment.
  Database membership, count, ordering, and paging remain authoritative. The
  returned page batch-loads latest instance variables and multi-instance state;
  flow roles, claim-bypass roles, and stored-state conditions then refine only
  action visibility and `CanAct`/`CanClaim`. A task with no available action
  stays in its SQL page disabled, and no per-task database reads are performed.
  A user task may additionally define `inboxVisibilityCondition`. This is a
  separate, bounded expression compiled when the immutable definition is saved
  and evaluated by PostgreSQL against latest projected variables plus the
  caller's allowlisted claims, config, workflow settings, and scalar `sys.*`
  context. It supports Boolean composition, scalar comparisons, numeric
  arithmetic, variable-to-variable operands, and `Number(expr)`. Only exact
  `TRUE` is visible; missing/null/wrongly typed values and arithmetic failures
  fail closed. Unlike outgoing sequence-flow conditions, this predicate is
  applied before one-per-actor selection, exact count, ordering, and paging.
  Personal detail, flow discovery, claim/unclaim, take-flow, legacy actions,
  and multi-instance interrupts re-check the same database predicate under
  their normal locks and return 404 when hidden. Management, distribution,
  assignment, and administrative batch surfaces bypass it; configured recovery
  unclaim roles may bypass it only for unclaim.
  Entering a user task creates an active work item, leaving completes it, and
  cancellation cancels it. Claim/unclaim updates the work item. The migration
  backfills one token and (where applicable) one active user task for existing
  instances before dropping the old `CurrentStepId`, `CurrentNode*`,
  `CurrentRequiresClaim`, and `ClaimedBy` instance columns.
  Summary/detail DTOs expose a grouped `UserTasks` work summary (`IsMultiInstance`,
  active/pending/claimed/assigned counts, and sole claimant/assignee). Top-level
  instance DTOs do not expose `ClaimedBy`; claim ownership belongs to task DTOs.
  Progress and work-summary projections use bounded grouped queries rather than
  loading every child item.
- **Claim events and selected JWT audit.** Every actual explicit, recovery,
  delegated, or inherited claim/unclaim change writes one `taskClaim` history row
  in its existing transaction. Unchanged retries write nothing. Payload retains
  `operation`, `previousClaimedBy`, `newClaimedBy`, and `authority`; inherited
  claims also identify `claimMode`, `sourceHistoryId`, and `sourceNodeId`, with
  system attribution and no JWT claims. Ownership rows keep a null ActionId and
  cannot become a prior flow-action actor for inheritance. Assignment clearing
  remains covered by its single `taskAssignment` event.
  `WorkflowAudit:AllowedClaims` defaults to `[]` and is independent of expression
  allowlisting. Selected actual-caller claims are immutable JSON objects of
  string arrays, preserving repeated values: history `ActorClaims` and node
  detail `StartedByClaims`/`CompletedByClaims`. Null means not recorded; `{}`
  means capture was enabled without matching claims. Claim changes do not
  overwrite visit snapshots. Preserve delegation attribution and captured
  causal claims through durable work; do not reconstruct claims for system-only
  work or older rows/jobs. Apply the additive migration before upgraded writers.
  Claims retain the owning read authorization and retention policy. See
  [audit configuration](docs/deployment.md#selected-claim-audit).
- **Current-variable projection and advanced search.** `instance_variables`
  remains the authoritative append-only history. The migration backfills the
  greatest history ID for every `(InstanceId, VariableName)`, and an
  `AFTER INSERT` PostgreSQL trigger upserts that row into
  `instance_variable_current_values` only when its source ID is newer. The
  projection has a composite primary key, variable-name lookup, default
  `jsonb_ops` GIN, root case-insensitive-string, and root-numeric indexes. The
  string index holds `md5(lower(value))`, never the value: a B-tree entry is
  limited to 2,704 bytes, and a whole-value index made every longer string write
  fail. Keep any new value index bounded the same way, and keep the compiler's
  hash predicate followed by its exact comparison.
  Latest-value enrichment and all five advanced variable searches read this
  projection; audit and execution-attributed-change reads continue to use
  history. One validated service-layer AST and one infrastructure SQL compiler
  serve runtime and node-execution queries. The compiler emits whitelisted SQL
  shapes with bound variable names, paths, and values; membership, exact count,
  ordering, and paging all remain PostgreSQL-authoritative with no in-memory
  result filtering.
- **Cross-workflow node execution activity.** `node_executions` is the
  authoritative read-only lifecycle ledger for committed node visits from its
  deployment cutover onward. One normal visit is correlated to an execution
  token; parallel forks therefore produce one row per spawned branch token. A
  normal `userTask` shares a visit with its work item, while a multi-instance
  `userTask` produces one visit per child work item and no duplicate parent row.
  Execution kind is `node` for token visits, `userTaskItem` for MI user-task
  children, and `automaticActivityItem` for automatic MI items.
  Statuses are `pending`, `active`, `completed`, `cancelled`, `faulted`, and
  `merged`. Completion reasons are `normal`, `userAction`, `administrativeAction`,
  `messageDelivery`, `multiInstanceItem`, `multiInstanceCompleted`,
  `multiInstanceInterrupt`, `boundaryCaught`, `normalEnd`, `terminateEnd`,
  `errorEnd`, `instanceCancelled`, `gatewayScopeCancelled`, `gatewayJoinMerged`,
  `parallelFork`, `parallelJoin`, `inclusiveSplit`, `inclusiveMerge`,
  `complexActivation`, `complexReset`, `scopedInterrupt`,
  `scopedInterruptSkipped`, `timerFired`, `conditionalTriggered`,
  `callCompleted`, and `callFailed`. The search filters accept every constant of
  `BpmnFlowNodeTypes`, `NodeExecutionCompletionReasons`, and the record kind and
  status classes, read by reflection; never keep a second hand list. Token `CurrentNodeExecutionId` points to the
  current non-MI visit and remains null at a multi-instance parent. New
  instance-variable writes may carry `NodeExecutionId`, so execution detail
  returns only attributed changes rather than a misleading current or
  historical instance snapshot.
  Committed failure descriptions are bounded to 1,000 Unicode characters so a
  caught runtime diagnostic cannot prevent the execution and boundary records
  from committing.
  Diagram history has its own `IInstanceDiagramHistoryQueryService` and focused
  repository, with instance-detail authorization and consistent-snapshot SQL
  aggregation; do not expand rich node-execution search or the engine for it.
  Normalize the query's fresh local definition with `WorkflowModelMigrator`
  before attribution, matching instance detail for older JSONB snapshots.
  Count ordinary source `node` exits, or target entries for async-after/MI
  sources, deduplicating MI children by execution. Votes are not traversals.
  Counted exits also mark their targets reached. Open visits rebind on version
  switches; completed exits retain their version, while a target-side count can
  move with its open target. Counting follows the displayed source definition;
  changing a completed source between ordinary and async-after/MI categories can
  add or omit that rebound entry count without reconstructing another version.
  Async-after/MI-to-MI edges conservatively report
  `multiInstanceEntryUnrecorded`. `NodeActivityFromCreation` and first
  `NodeActivityPrunedAt` survive reactivation and version changes. Actual node
  retention sets the latter and `UpdatedAt` in the deletion transaction; other
  categories never set it. MI fan-out advances the owning instance revision in
  its existing transaction; staged pending-to-active changes need not, because
  they do not change summary evidence. Stop old Workers before the two coverage
  migrations; classify legacy coverage in bounded restartable batches before
  exposing the API. See [rollout](docs/deployment.md#database-migrations).
  `GET /api/node-executions` and `POST /api/node-executions/search` search
  across workflow versions with SQL-backed authorization, exact count, ordering,
  and paging; detail is
  `GET /api/node-executions/{id}`. Repeated status/type/reason filters are
  OR-combined within their group, different groups are AND-combined, date
  `From` bounds are inclusive, and `To` bounds are exclusive. Repeated
  `var=name:value` filters still test the owning instance's latest scalar values
  using exact case-insensitive comparison and are not execution-time snapshots.
  Up to three sorts are accepted; the default is
  `updatedAt DESC, id DESC`, nullable values use `NULLS LAST`, and an ID
  tie-breaker makes pages deterministic.
  Visibility is applied before count/order/page: a caller sees an immutable
  workflow version when one of their roles matches its `taskAssignmentRoles` or
  the comma-separated dynamic engine setting `NodeExecution.RequiredRole`
  (missing/blank defaults to `admin`). This read scope grants no assignment,
  claim, cancellation, or workflow mutation authority. Unauthenticated requests
  return 401; an authenticated caller with no visible versions gets an empty
  page and an out-of-scope detail ID returns 404.
  The migration seeds only active/pending user tasks and active tokens without
  open work, excludes MI parent tokens, uses the cutover time as `StartedAt` for
  seeded active rows, leaves seeded pending rows unstarted, and marks every seed.
  It never fabricates completed visits from `instance_history`. That table
  remains a heterogeneous transition/audit source for legacy detail and
  inheritance, not a complete node-lifecycle ledger. Rolled-back transitions
  create no committed execution; a caught service/script failure commits a
  faulted host visit followed by its boundary visit. Executions are retained
  with their owning instance unless an administrator enables node-activity
  retention. Pruning any instance-owned history permanently blocks reactivation.
- **Multi-instance user tasks.** A `userTask.multiInstance` configuration creates
  parallel or sequential work items while retaining one parent execution token.
  `collection` mode snapshots a declared `string[]` and directly assigns each
  username; `cardinality` mode evaluates an NCalc count and uses the normal
  role/claim pool. An opt-in `onePerActor=true` cardinality execution presents one
  representative inbox item per actor and permits that username to complete at
  most one child item in the execution (case-insensitive); concurrent actors may
  see the same representative, so the first completion wins and a stale action
  returns 409 before the actor refreshes to another item. Fan-out is bounded by `Workflow.MultiInstance.MaxInstances`
  (default 1000). Each item records its selected flow and local submitted values.
  An outcome flow with `isSelectable=false` is engine-only: it remains in the
  diagram and may win aggregate routing, but is omitted from available actions
  and rejected by user action endpoints. Engine-only flows are supported only on
  multi-instance user tasks. Every multi-instance task has exactly one pure
  engine-only default fallback (`isDefault=true`, `isSelectable=false`) with no
  condition or priority; normal user tasks do not support default flows. Older
  selectable multi-instance defaults are normalized into the original selectable
  outcome plus a synthesized hidden fallback to the same target.
  Outcome-flow `completionCondition` expressions use `CountFlow(flowId)`,
  `PercentFlow(flowId)`, and `mi.total/completed/remaining`; the lowest
  `completionPriority` wins. `multiInstance.completionEvaluation` controls when
  these aggregate conditions run: `afterEach` (the default for missing/older
  definitions) evaluates after every completed item and permits an early quorum,
  while `afterAll` evaluates only after every item completes. Interrupting flows
  remain immediate in both modes. Only non-default outcomes participate in
  condition/priority evaluation. A winning condition or interrupt atomically
  cancels unfinished items, writes the ordered JSON result collection, and advances
  the parent token once. Each child result is tagged with `kind: "item"` and snapshots
  the completing actor's normalized JWT roles in `userRoles`; cancelled/non-action
  rows use `null`, while an actor with no roles uses `[]`. A direct parent-level
  interrupt appends one final `kind: "parentInterrupt"` result carrying the interrupt
  flow, actor, roles, timestamp, and submitted values after the index-ordered child
  rows. If all items finish without a match, the required default
  outcome wins. Task-specific operations use `/api/user-tasks/{taskId}`; legacy
  instance-addressed actions return 409 when multiple active tasks are ambiguous.
  An authorized actor can also discover and take parent-level interrupt flows through
  `/api/multi-instance-executions/{executionId}/flows`; these actions require both
  the node and flow roles but deliberately do not require an active assigned child
  item or claim. The execution row is locked so concurrent interrupts advance the
  parent exactly once, while later attempts return 409.
- Multi-instance definition enum values (`mode`, `source`, and
  `completionEvaluation`) canonicalize recognized casing but reject null,
  unknown, or misspelled values. Definition validation rejects duplicate node/
  flow ids and case-insensitive duplicate variable names before any singular
  lookup. Cardinality is range/integrality checked before casting, and collection
  enumeration stops immediately above `Workflow.MultiInstance.MaxInstances`;
  collection usernames share the 300-character assignee limit.
- **Instance-wide flow evidence (`FlowInfo`).** Definitions may inspect a
  sequence flow's lifetime summary with NCalc `FlowInfo(flowId, 'path')`; both
  arguments must be literals and the flow id must exist. Canonical paths are
  `all`; `actions.count`; `actions.last.user`, `userRoles`, `occurredAt`, `kind`,
  `values`, or `administrativeAction`; and the equivalent `traversals.*` paths.
  `all` and JavaScript
  `execution.getFlowInfo(flowId)` return
  `{ flowId, actions: { count, last }, traversals: { count, last } }`; each
  non-null `last` contains `user`, `userRoles`, `occurredAt`, `kind`, flow-local
  `values`, and an optional `administrativeAction` object. That object correlates
  an administrative selection with its batch, exact workflow definition and
  flow, direct/timer action kind, optional boundary/subscription and
  multi-instance mode, and optional reason. Known unused flows return zero/null
  summaries.
  `actions` are explicit actor selections, while `traversals` are token movement:
  a normal user-task action and parent MI interrupt are both; an MI child vote is
  action-only; the aggregate outcome/default is traversal-only; and automatic
  routing is traversal-only. An `asyncAfter` user task records that traversal
  exactly once, in its durable continuation, with the task/MI-execution
  correlation. Evidence snapshots the validated actor and all roles
  at action time, and staged evidence is visible to a downstream gateway/script
  in the same transaction. `FlowInfo` is allowed in non-default Exclusive,
  Inclusive, and Complex outgoing conditions, MI completion conditions, NCalc
  script assignments, and JavaScript scripts; Complex activation conditions,
  user-action visibility, assignee/cardinality, and variable/output/header
  validation expressions reject it. Existing `CountFlow`/`PercentFlow` semantics
  remain current-MI-execution scoped.
  For definitions using the feature, each event appends an audit occurrence and
  upserts a fixed-size instance/flow summary in the locked transaction.
  Administrative actions force this evidence write even when the definition
  does not otherwise reference `FlowInfo`, so their action/traversal audit is
  never optimized away. Runtime
  evaluation loads summaries once rather than scanning detailed history, so its
  read cost does not grow with loops or MI fan-out. A durable script task stages
  the summaries in its job snapshot, and an automatic multi-instance body in its
  input snapshot; read a stored snapshot only with
  `SequenceFlowInfoSnapshot.FromStoredJson`, because the type's constructor
  cannot bind the stored shape. Definitions without a
  `FlowInfo` reference skip normal-event summary queries and writes. The additive
  migration has no historical backfill: existing instances expose only
  post-deployment evidence.
- Instance transitions run in a database transaction and lock the instance row
  with `SELECT ... FOR UPDATE`; there is no in-memory run engine state. Mutations
  use a consistent instance -> active gateway execution/state/branch ->
  active execution token -> active multi-instance execution -> active/pending
  user-task lock order, ordered by ID within each group.
  Instance cancellation locks the instance before discovering/cancelling active
  executions and open tasks, and child activity touches the parent `UpdatedAt` in
  the same transaction.
- **Call activities.** A `callActivity` starts a child instance of another
  workflow family and rests until a durable result is delivered; see the
  [runtime reference](Flowbit/README.md#call-activities). Preserve these
  invariants:
  - A transaction locks the runtime rows of at most one existing instance; the
    only second instance it may touch is a child it is creating. `callResume`
    belongs to the child's rows and `callCancel` to the parent's, and processing
    one locks only the receiver. No row written by one side holds a foreign key
    to the other side's instance or token, so `CallRootInstanceId` is a plain
    column.
  - `call_activity_executions` rows are written only under the parent's lock and
    `call_activity_results` once under the child's. States are `queued`,
    `running`, `completed`, `failed`, and `cancelled`; `resultReady` is only a
    projection of `running` plus a result row. Never store JWTs, keys, exception
    dumps, or all child variables there, and never log mapped values.
  - One visit owns at most one child, and a fresh activation ID is the ownership
    fence. Retries, duplicate leases, and replays must not create a second child
    or deliver twice. The invocation row survives history retention; only its
    captured values can be cleared, after settlement.
  - Admission counts reserved unsettled calls under the entering instance's lock,
    including its own transaction's. A blocked call has `CapacityReserved = false`
    and an incident; an admitted retry reuses its slot. Each entry counts against
    the automatic-activation guard, including one a boundary catches, which at the
    limit falls through to that guard's incident instead of taking the boundary.
  - `GetInstanceForUpdateAsync` reads the complete incoming chain without locks,
    following persisted `CallDepth`, never the configured limit. A cancelled link
    throws `WorkflowCallFenceException` (409, or a stale job); an invalid chain
    throws `WorkflowCallChainException` and fails closed. `callCancel` and instance
    cancellation bypass it, and roots skip the query.
  - Every terminal status goes through `SetInstanceTerminalStatusAsync`, and every
    token cancellation through `CancelDurableWorkForTokensAsync`, which reaches
    `AbandonCallsForTokensAsync`. A new path must use them rather than
    `SetInstanceStatusAsync` or `CancelOtherJobsByTokenIdsAsync` directly.
  - An incident on a call message closes when its work is gone: abandoning a call
    closes its `callResume` incident, and a child's terminal commit closes its
    `callCancel` incident. `CancelCallMessageIncidentAsync` writes only job, attempt,
    and incident rows, and `CallTargetInstanceId` names the instance such a message
    acts on, because `InstanceId` is the sender, which may have ended.
  - Mapping sources are instance values, so capture uses `LoadInstanceVariablesAsync`.
    Output validation does not: a target's rule may read a shared alias, so it uses
    the effective values, and the access plan lists that read without locking it.
  - Reads that only describe a call leave its captured contract and values in the
    database (`WithoutSnapshots`, `GetSummaryByChildAsync`). Call and job failure text
    goes through `UnicodeText.Limit`, never a UTF-16 slice: a split surrogate pair is
    refused by the driver and would wedge the call.
  - The child and the parent's continuation run as the fixed actor `callActivity`.
    Never rebuild authority from a job payload. Unsettled calls block version
    changes on both sides, and a linked child cannot be reactivated.
- **Lifecycle webhooks.** Committed instance, task, delegation, incident, and
  signal broadcast transitions are delivered to external receivers; see the
  [runtime reference](Flowbit/README.md#lifecycle-webhooks). Preserve these
  invariants:
  - Capture lives only in the deferred constraint triggers on `workflow_instances`,
    `user_tasks`, `workflow_incidents`, `user_delegations`, and `signal_broadcasts`
    (`capture_*_lifecycle()`), gated by the canonical `Webhooks.CaptureEnabled` row
    in `engine_settings`
    and the transaction-local `flowbit.lifecycle_events = 'off'` setting. Never add
    application-level event emission. A new lifecycle status, source column, or
    source table must update the capture functions and `LifecycleEventCatalog`
    together; `LifecycleEventCaptureTests` pins the rules. A new `WorkflowJobKinds`
    value must be classified in `LifecycleEventCaptureTests.JobKindReportsNode` and,
    when no authored node applies, listed in `capture_workflow_incident_lifecycle()`.
    Every string copied into a body must be bounded by a column limit; report a value
    that can exceed it as JSON null rather than truncating it.
  - A signal broadcast raises `signalBroadcast.completed`, `.completedWithIssues`,
    `.cancelled` (EVENT-04D), or `.expired` (EVENT-04E) for each committed change of
    its `Status` to that value, whoever writes it; never add an event call beside a
    status write. Only the `expired` body adds `expiredCount`; the three earlier
    bodies stay byte for byte as they were.
    `capture_signal_broadcast_lifecycle()` reads the row again at commit, never its
    `PayloadJson`, so the counts are those the transaction commits; the envelope's
    family and instance are the scope's, so a broadcast to all workflows matches only
    subscriptions without a family. A new broadcast status must extend that function,
    `LifecycleEventCatalog`, and `SignalBroadcastLifecycleEventTests` together; until
    then the function ignores it.
  - Capture runs at commit after every runtime lock and takes none; a transition
    that matches no active subscription revision writes nothing. Event bodies are
    built once by the triggers as compact UTF-8 bytes in catalog order and reused
    for every attempt. Events and deliveries hold immutable runtime ids, never
    foreign keys to runtime rows, and never variables, business keys, actors,
    claims, or diagnostics in external bodies.
  - Delivery uses its own queue (`webhook_deliveries`), Worker services
    (`LifecycleEventFanoutService`, `WebhookDispatcher`), send concurrency, and
    PostgreSQL pool (`WebhookDataSource`); never `workflow_jobs`. No connection is
    held during DNS, signing, or HTTP. Prepare-send and finalization are fenced by
    lease token, generation, and expiry, compared with `clock_timestamp()` read after
    the delivery row is locked, never with `now()`, which stays at the transaction's
    start while a lock wait can outlast the lease. Receiver failure never changes
    workflow state or opens workflow incidents.
  - Webhook rows locked together follow subscription, dispatch state, signing key,
    delivery, attempt. Fanout locks its events, then share-locks their subscriptions
    before reading their state. Management, dispatch, and cleanup never lock runtime rows.
  - Signing secrets are protected only by `DataProtectionWebhookSecretProtector`
    (certificate-wrapped `Flowbit.Webhooks` ring in `webhook_data_protection_keys`);
    never log or return them after the one-time create/rotate response, and never
    fall back to machine-local or ephemeral keys; a host whose certificates cannot
    unwrap every ring key is unavailable. Destination URLs are confidential:
    logs, metrics, audit, and errors use `WebhookDestinationPolicy.Origin` only.
- **Generic gateways and scoped interrupts.** `execution_tokens` are the
  authoritative execution positions and an instance may have several active
  tokens. Gateway direction is inferred strictly from topology: a split has one
  incoming and at least two outgoing flows; a merge has at least two incoming
  and one outgoing flow. One-in/one-out and many-in/many-out gateway shapes are
  rejected, and split/merge gateway types are independent.
  `parallelGateway` splits select every outgoing flow and merges synchronize one
  token from every static incoming flow. `inclusiveGateway` splits select every
  true condition (or the required default); merges use cached graph reachability
  and active token positions to apply the unpaired BPMN enabling rule and drain
  surplus batches deterministically. `complexGateway` persists a phase/cycle and
  evaluates its `activationCondition` with `IncomingCount(flowId)`,
  `TotalIncomingCount()`, and outgoing `[gateway.waitingForStart]` context during
  start/reset routing. Every firing is recorded in `gateway_executions`, while
  `gateway_branches` provide generic scope lineage; diverging Inclusive/Complex
  firings create a scope even when only one flow is selected.
  Any Exclusive, Parallel, Inclusive, or Complex merge may opt into the Flowbit
  `joinCancellation` extension with `{ "gatewayRef": splitNodeId }`. The
  reference must identify a structurally upstream Parallel, Inclusive, or
  Complex split whose activation contains every merge input. The option never
  changes the gateway's enabling rule: Exclusive becomes explicit
  first-arrival-wins, Parallel still waits for every static input, Inclusive
  keeps its unpaired enabling rule, and Complex keeps its activation condition.
  After firing, the lowest-id contributing token survives and is promoted to the
  referenced scope's parent; every other active descendant of that split
  activation is cancelled atomically, including nested scopes, user and
  multi-instance work, message/timer waits, and durable jobs. Unrelated work is
  preserved. A cancelling Complex merge closes the activation without reset
  output. If all contributing tokens do not share a nearest active referenced
  activation, the transition fails with `409 Conflict` and rolls back. Joined
  Parallel, Inclusive, and Complex merge executions record `joinCancellation`;
  an Exclusive merge retains its normal `gateway` history and has no merge
  execution. A referenced split interrupted with unfinished work records
  `interruptingJoin` plus the survivor token and merge node identifiers.
  Enabling, disabling, or changing this policy is a gateway
  contract change and blocks in-place workflow-version switching while gateway
  or branch state is active.
  `scopedInterruptEvent` is a Flowbit extension with a required `gatewayRef`.
  On entry it resolves the nearest active activation of the referenced Parallel,
  Inclusive, or Complex split in the token's generic branch ancestry, cancels
  sibling and nested work, promotes the trigger to the scope parent, and follows
  its authored continuation. A stale reference records
  `scopedInterruptSkipped`. Interrupted Complex reset phases drain pre-interrupt
  token provenance without affecting newer cycles.
  `terminateEndEvent` completes its triggering token, cancels every other active
  token and gateway scope, and completes the instance; `errorEndEvent` faults
  the instance and cancels sibling work. APIs expose generic gateway execution
  and Complex-state DTOs alongside `ExecutionPositions` and `Completion`.
- **Pass-through routing** (`ResolvePassThroughAsync`): `startEvent`,
  `messageStartEvent`, automatic `task`, `serviceTask`, `scriptTask`,
  `exclusiveGateway`, `parallelGateway`, `inclusiveGateway`, `complexGateway`,
  `scopedInterruptEvent`, `intermediateLinkThrowEvent`,
  `intermediateLinkCatchEvent`, `intermediateSignalThrowEvent`, and
  `errorBoundaryEvent` nodes are resolved in the same
  transaction until the instance rests on a `userTask`, `callActivity`,
  `intermediateMessageCatchEvent`, `intermediateTimerCatchEvent`,
  `intermediateConditionalCatchEvent`, or `intermediateSignalCatchEvent`, or
  reaches an end event. A per-token hop
  limit (`flowNodes.Count + 1`) guards against cycles. History rows are
  written with a `start`, `messageStart`, `automatic`, `service`, `script`,
  `gateway`, `parallelFork`, `parallelJoin`, `inclusiveSplit`, `inclusiveMerge`,
  `complexActivation`, `complexReset`, `scopedInterrupt`,
  `scopedInterruptSkipped`, `linkThrow`, `linkCatch`, `signalThrown`, `boundary`,
  `error`, or `message` note. Gateway history also stores
  the selected sequence-flow id; automatic gateway rows are excluded from
  previous-actor claim inheritance even though that audit id is populated.
- **Link events.** `intermediateLinkThrowEvent` and `intermediateLinkCatchEvent`
  pair by `name` (trimmed as .NET `Trim()` does, then exact and case-sensitive;
  catch names unique under `OrdinalIgnoreCase`; several throws per catch; a throw
  resolves to the first catch in node order with its exact name). A throw has
  incoming flows and no outgoing flow; a catch has no incoming flow, one
  unconditional outgoing flow, and at least one throw. `LinkEventRules`
  (`Flowbit.Shared`) is the one source of pairing; never compare link names
  elsewhere. In `ResolvePassThroughAsync` a throw takes one routing step to its
  catch on the same token and gateway branch (`linkThrow` history row with no
  flow or action; throw visit `normal` with no exit flow, catch visit with no
  entry flow), then the catch takes the generic step (`linkCatch`, traversal kind
  `linkCatch`). The hop has no flow evidence or `FlowInfo`. Every graph analysis
  must add `LinkEventRules` edges as if they were flows:
  `BuildStructuralAdjacency`, `GatewayTopologyIndex` (also `LinkCatchOf` for
  routing), `FindUnsafeReactivationTopology`, the lock-order proof's
  `RouteChoices` (link events acquire no keys), `ValidateExactTopology`
  (`link_event_contract_changed`), and `WorkflowAiProposalChecks.Reachable`.
  Diagram history and assistant layout need no edge. No JSON property,
  migration, job, completion reason, or route exists for links; every replica
  must be upgraded before a link is saved, because an older one strands a token
  on a throw.
- **Signal events (EVENT-04, EVENT-04B, EVENT-04C).** An `intermediateSignalCatchEvent`
  (`signal: { name, outputMappings }`) rests until a broadcast with its name is
  delivered, and a `signalBoundaryEvent` (the same `signal`, plus `attachedToRef`
  and `cancelActivity`) listens while its host is active; see the
  [runtime reference](Flowbit/README.md#signal-events). A signal is thrown
  through `POST /api/signal-broadcasts`, by a pass-through
  `intermediateSignalThrowEvent`, or by a `signalEndEvent`
  (`signal: { name, scope, payload }`; see
  [throw and end events](Flowbit/README.md#signal-throw-and-end-events)). A
  `signalStartEvent` (`signal: { name, outputMappings }`) starts its family each
  time a signal with its name is thrown to the family or to all workflows, while
  its version is the published default (see
  [signal starts](Flowbit/README.md#signal-start-events)). Preserve these invariants:
  - A signal is a broadcast, not a queue: it reaches the waits that exist when
    it is thrown and is never kept. The throw freezes its recipients in one
    `INSERT ... SELECT` over active `signal_subscriptions`, takes no runtime
    lock, and rejects (never truncates) more than
    `Signals.MaxSubscriptionsPerBroadcast` recipients.
  - A throw states one `SignalBroadcastScope`: a family, the instance with one
    business key in a family, one instance, or every family. Keep one literal
    freeze statement per scope kind; the business-key statement joins
    `workflow_instances` without a locking clause, and
    `signal_broadcasts.InstanceId` stays a plain column. `BusinessKeyRules`
    (`Flowbit.Shared`) is the one normalization of a business key, for starts
    and throws alike. A family or all-workflows request must keep hashing as it
    did, so stored idempotency keys replay. Never log a business key.
  - `SignalEventRules` (`Flowbit.Shared`) owns the lowercase name rule, the
    mapping limit, `HasSignalWaits`, `HasSignalStarts`, `SignalStarts`, the
    five-type `Label`, `StartProblems`, and `ThrowProblems` (scope kinds, payload
    rules and `PayloadNamePattern`, the 100-entry limit, and last the self-start
    rule); the throw endpoint and the validator use it, and the editor mirrors it
    (`SignalEventFixtures`, `SignalThrowFixtures`, `SignalStartFixtures`). Two
    meanings of "signal event" stay apart: `BpmnFlowNodeTypes.IsSignalWait` (catch, boundary) and
    `HasSignalWaits` gate every subscription statement, the single-outgoing rule
    of the waits, the open-subscription version rule, and **Waiting for
    signals**; `IsSignalEvent` (all five types) gates `signal` on a node, the
    migrator's clearing of `signal`, and `RequiresDurableProcessing`.
    `IsSignalThrow`, `IsSignalEnd`, and `ThrowsSignal` name the two that throw,
    and `IsSignalStart` the start, which is an entry (`IsEntry`, pass-through)
    but not `IsStart`, a wait, or a thrower.
  - A subscription lives exactly as long as its wait. Its rows are written only
    under the instance lock: `EnsureSignalSubscriptionsAsync` runs in routing
    after the conditional-boundary activation re-check, and
    `CancelSignalSubscriptionsAsync` runs wherever conditional boundary
    subscriptions are cancelled (`CancelAttachedBoundaryWaitsAsync`,
    `CancelDurableWorkForTokensAsync`, `InterruptBoundaryHostAsync`, timer
    boundary and timer catch firing, the administrative timer-boundary override,
    and error capture). Pass the instance's definition so a
    definition without signal waits (`HasSignalWaits`) runs no subscription
    statement, also when its only signal events throw; only instance
    cancellation, which has no definition at hand, runs it unconditionally. A new path that ends a wait must cancel signal
    subscriptions too.
  - Delivery rows (`signal_deliveries`) hold plain IDs, never foreign keys to an
    instance, token, or subscription, so a throw never waits on a recipient's
    `FOR UPDATE` locks. One delivery per broadcast and subscription; its final
    status commits with the instance change it describes.
  - A delivery (`DeliverSignalAsync`, one scope and transaction each, from paged
    `signalBroadcastDeliver` jobs) locks the instance hierarchy, then the
    subscription, then the delivery row, takes no shared-variable row, and runs
    as the fixed actor `signal` with no roles or claims. Values first, then
    conditional events, then the catch's exit; routing continues with
    `forceDurableActivities`. Cancel and retry lock the broadcast row before
    delivery rows; a delivery never locks the broadcast. Every recount
    (`RefreshCountsAsync`) runs in a transaction that already holds the
    broadcast row, so it reads the status a cancel or retry committed; a
    one-statement recount would wait for the lock and then write a status from
    its older snapshot. Only a delivering broadcast has pending deliveries, so
    pending-delivery queries start from the open broadcasts. A retry moves each
    delivery to the version its instance runs now. A broadcast's status is written
    by `SignalBroadcastRepository` (throw, recount, cancel, reopen) and by the
    raw-SQL `ReconcileExhaustedSignalBroadcastsAsync` of a lost lease; the
    `signal_broadcasts` capture triggers announce every finish, so a new writer needs
    no event code. `RefreshCountsAsync` and that reconciliation are the only two
    statements that derive a status from the delivery rows (`expired` when any
    delivery is `skipped` with `broadcast_expired`, else `completedWithIssues` when
    any failed, else `completed`), and they change together.
  - Parallel delivery (EVENT-04G): a definition with at least twice
    `Signals.MinDeliveriesPerJob` recipients gets up to
    `Signals.MaxDeliveryJobsPerDefinition` jobs with the phase `deliverShare`, decided
    once at the throw or retry by `SignalBroadcastWriter.EnqueueDeliveryJobsAsync`
    (`SignalDeliveryShares.JobCount`), which reads the two settings in one query and
    only when a definition has two or more recipients. A definition with one job
    keeps phase `deliver` and a payload without a share. A delivery's share is a hash
    of its instance ID, computed in SQL and never stored, so every delivery to one
    instance is in one job; `SignalDeliveryShareSql.Condition` is the one expression,
    and the share page query and the lost-lease statement both use it. The split
    never carries correctness: the delivery's own row lock and pending check still
    decide. A lost lease of a share job fails only its share. Only share jobs count
    against `WorkflowJobLeaseRequest.MaxSignalShareCount` (the Worker's
    `SignalShareConcurrency` minus its running share jobs; unbounded by default): the
    three candidate statements of a class leave them out before the fairness ranking
    when none is allowed, and the round's choice stops at the bound. Share jobs are
    activity jobs for the guaranteed share of PERF-01 phase 4. `GetQueueStatisticsAsync`,
    retention's overload check, the `flowbit.worker.queue.lag` histogram, and
    `GetNextWakeAtAsync(includeSignalShares: false)` leave share jobs out, because a
    Worker holds them back on purpose. A share job recounts at most every two seconds
    and at its end. The two defaults are a user decision from the recorded runs and
    stay equal: `Signals.MaxDeliveryJobsPerDefinition` is 2, and an unset
    `SignalShareConcurrency` is that same constant, lowered only for a Worker with
    fewer than four activity slots (`WorkerOptions.EffectiveSignalShareConcurrency`),
    so a Worker at its defaults runs one split definition at a time. Do not raise
    either default without a request.
  - Expiry (EVENT-04E): one clock. The database computes `ExpiresAt` at the throw
    (`clock_timestamp()`, read once in `AddAsync`) and it never changes; every
    decision that ends or refuses a delivery compares it with `clock_timestamp()`,
    never a host clock and never `now()`, except the soft open-broadcast count
    (`CountOpenAsync`), which leaves out a broadcast past `now()`. Each delivery
    checks `IsExpiredAsync` after its locks (wait: instance, subscription, delivery
    row; start: family lock, delivery row) and before any other outcome, and ends
    an expired row with `ExpireDeliveryAsync` without counting an attempt.
    `SignalBroadcastExpirer` settles under the broadcast's row lock: one `UPDATE`
    with the expiry condition inside it, then the recount; it locks no instance.
    The delivery job calls it before a page once the broadcast expired, or when a
    delivery reports `broadcast_expired`; the Worker's
    `SignalBroadcastExpiryService` claims due broadcasts with `SKIP LOCKED`,
    comparing with a time read once per pass (PostgreSQL never uses
    `clock_timestamp()` as an index condition). The lost-lease reconciliation
    reads the clock once and ends an expired broadcast's pending deliveries as
    expired, not failed. A retry past the expiry returns `409`. An expiry writes
    nothing to an instance; the wait stays open.
  - Signal mappings write instance variables only and read no shared alias.
    Every signal event, throw and end events included, requires the Worker
    (`RequiresDurableProcessing`).
  - One writer for both throwers: `SignalBroadcastWriter` inserts the broadcast,
    freezes its recipients, checks the recipient limit, stores the counts, and
    enqueues the delivery jobs, only inside an ambient transaction. `ThrowAsync`
    calls it in its own transaction; the engine calls it inside the throwing
    step's transaction. The throw locks no existing row. At the recipient limit
    the writer deletes the broadcast and its frozen deliveries before reporting
    it, so no caller can commit part of a broadcast. Never add a second insert
    or freeze path.
  - A throw from a workflow (`ThrowSignalFromNodeAsync`) checks the chain count,
    flushes, reads stored instance variables only (never the routing overlay or a
    shared alias), builds the scope and the payload, counts open `instance`
    broadcasts against `Signals.MaxOpenWorkflowBroadcasts` (the API's
    `Signals.MaxOpenBroadcasts` counts only `user` and `client`), and writes with
    thrower kind `instance`, `ThrownBy` the instance ID, roles `[]`, and no
    idempotency key. A refused throw is a `WorkflowDomainException` that fails its
    step; it is never caught to continue. Messages, logs, metrics, and the
    `signalThrown` history payload never hold a business key or a payload value.
    The broadcast metric and information line go through
    `IUnitOfWork.AfterCommit`, so a step that rolls back records nothing; use it
    for any observation of work that its transaction may still undo.
    A broadcast outlives its thrower: `ThrowerInstanceId` is a plain column.
  - The intermediate throw runs in its own `ResolvePassThroughAsync` step and
    advances with note `signalThrown`. A signal end event throws where its token
    enters it, through `ThrowSignalAtEndAsync`, called at the five places that
    complete a token at an end event (`TakeFlowCoreAsync`,
    `CloseAndAdvanceMultiInstanceAsync`, `DeliverMessageAsync`,
    `AdvanceAutomaticTokenAsync`, `AdvanceFromSignalEventAsync`), after the
    token's update and before the instance's completion is decided. A new path
    that completes a token at an end event must call it, passing the token as its
    update left it, never a count of its own.
  - Loop guard: a broadcast thrown by a workflow stores the throwing token's
    `AutomaticActivationCount` plus one (an API throw stores 0), a throw at
    `Workflow.Async.MaxConsecutiveAutomaticActivations` is refused, and a
    delivery gives the receiving token the broadcast's count at the three places
    it used to reset it. The count follows the work for every definition: a
    conditional boundary's branch or interrupted host continues the count of the
    step whose values woke it, a released conditional catch takes the greater of
    its own and that count, a call's child starts at the calling token's count,
    and a call's result gives the parent the greater of its own and the child's.
    A person, a message, a timer, an administrative update, and an API throw
    start a new chain. Every caller of `TriggerConditionalEventsAsync` passes a
    count: the routing drains, a boundary already true on host entry
    (`EnsureAttachedConditionalBoundarySubscriptionsAsync`, the entering token's),
    and an automatic multi-instance body's drain (the body token's); a
    multi-instance call item's result raises the body token as a single call's
    does. `chainCount` defaults to 0, so a forgotten caller silently restarts
    the chain. A new way to create or wake a token must hand the count over, or
    a loop through it is never counted.
  - Signal boundaries attach to the hosts of timer and conditional boundaries and
    share their combined limit of eight (`BpmnFlowNodeTypes.IsObservableBoundary`,
    `BoundaryEventRules.MaxObservableBoundariesPerHost`), except that
    `ValidateObservableBoundary(allowAutomaticBodies: false)` refuses every
    multi-instance body; `SignalEventRules.BoundaryNameProblems` refuses one name
    twice on a host and a boundary repeating its host catch's name.
    `EnsureSignalSubscriptionsAsync` subscribes each signal boundary when its host
    is entered and `IsBoundaryHostEligibleAsync` accepts it (before an
    `asyncBefore` job), and every host exit cancels them.
  - An interrupting boundary delivery completes its subscription, then calls
    `InterruptBoundaryHostAsync`, the one cancel sequence shared with
    `CaptureConditionalBoundaryAsync` (body, user tasks, multi-instance
    children, timer/conditional/signal subscriptions, jobs, calls; host visit
    cancelled with the given reason, token moved to the boundary). Change that
    helper, never a copy of it. A non-interrupting delivery checks
    `Workflow.Gateway.MaxActiveTokens` first (`signal_token_limit`, boundary still
    subscribed), then increases `Occurrence` on the active subscription and adds a
    sibling token on the boundary in the host's gateway branch. Mapped values are
    written on the visit of the token that continues.
  - Version changes: `open_signal_subscription_node_missing` and
    `open_signal_subscription_contract_changed` block, and
    `signal_mapping_contract_changed` warns; the switch rebinds open
    subscriptions. `attached_signal_boundary_contract_changed` blocks an active
    node that gains, loses, or changes a signal boundary (mappings excepted), and
    `DurableNodeContract` includes signal boundaries for hosts with open jobs.
    Reactivation blocks an active subscription (`unresolved_durable_work`).
  - A managed API client (`signals.throw`, `signals.read`) sees and changes only
    the broadcasts it threw and never receives `resultDescription`; a broadcast
    thrown by an instance is never its own.
  - Publication and set-default require every family that a `workflow`,
    `businessKey`, or `ownBusinessKey` scope names, other than the definition's
    own key, to have a definition (`FindSignalTargetProblemsAsync`); drafts save
    without it, and the AI assistant reports it as a publication blocker only.
  - A family listens for a signal start through `signal_start_subscriptions`, one
    row per family and name while its published default has a signal start with
    that name. Only `WorkflowDefinitionRepository` writes it, in the four
    operations that change a default (`AddAsync` of a first version saved as
    published, `SetPublishedAsync` on the default, `SetDefaultAsync`, and
    `DeleteAsync` of the default): each locks the family's rows `FOR UPDATE` right
    after the exclusive family lock (`LockSignalStartsAsync`), then makes them
    equal the new default's starts (`SyncSignalStartsAsync`), updating a
    persisting name's row in place, and a deletion syncs before it deletes the
    version the rows reference. A new operation that changes a default must do the
    same; no Worker reconciles the table.
  - A family or all-workflows throw freezes its waits, then, with the allowance
    left, one `start` delivery per listening family in a second `INSERT ... SELECT`
    that share-locks the rows it reads (`FOR SHARE OF s`), so a default change
    waits for a throw in flight and then sees its pending delivery. Business-key
    and instance scopes freeze no start. `FreezeDeliveriesAsync` returns
    `SignalFreezeResult`, the recipient limit counts both, and the broadcast
    stores `StartDeliveryCount` and a per-family `startCount`. A start delivery
    has no subscription, token, or activation (`CK_signal_deliveries_kind_shape`,
    one per broadcast and family through `IX_signal_deliveries_start`).
  - A start delivery (`StartFromSignalAsync`) takes the shared family lock, then
    its delivery row, reads the family's current published default and its start
    on the name (none: `skipped` `subscription_ended`), runs the entry checks,
    resolves the mappings through `ResolveStartMappings` without an instance (a
    failure is `SignalPayloadException`), and creates the instance through
    `CreateStartedInstanceAsync`, which the message start shares, as the actor
    `signal` at the broadcast's `AutomaticActivationCount`, with a
    `signalReceived` history row (`eventKind` `start`) and
    `forceDurableActivities`. The step leaving the start records note and
    traversal kind `signalStart` and visit reason `signalReceived`. Once the start
    has read its family's default, every outcome without an instance (a payload
    that fails a mapping, a duplicate business key, a conflict, a refused start)
    throws `SignalStartOutcomeException` with that version and start event, and
    the processor records it after the start's transaction rolls back through
    `CompleteStartWithoutInstanceAsync`, so the row names what its description is
    about. Routing from a start runs script and service tasks as Worker jobs
    (`forceDurableActivities`), so no task's own failure text, which can quote a
    value, reaches a start delivery. A start locks no existing instance and never
    the broadcast. A retry moves a failed start to
    its family's subscription, share-locking it, or skips it when the family no
    longer listens.
  - `EntryEventRules` (`Flowbit.Shared`) is the one place that knows where an
    entry declares its start variables (`variables`, `message.outputMappings`,
    or `signal.outputMappings`) and its noun; validation and the engine read it
    rather than branching on the entry's type. A signal start may set
    `businessKey` but not `idempotency`, and `ThrowProblems` refuses a throw
    whose scope includes the definition's own family when the definition starts
    on the name it throws.
  - Signal catalog (EVENT-04F): `signal_catalog_entries` gives a name a closed
    payload contract, `throwRoles`, `allowClients`, and `allowWorkflows`.
    `SignalCatalogEntryRules` (`Flowbit.Shared`) owns the entry rules and
    messages, `SignalCatalogContract` the payload and definition checks (stages
    `Draft`, `Publication`, `Reactivation`, with the compatible-type table and
    field lists), and `SignalCatalogAccess` who may throw, cancel, or retry. Every
    live version (published, or with a running instance) fits its entries, so
    **runtime never reads the catalog**: no delivery, start, workflow throw,
    timer, job, or Worker pass touches its tables. Keep it that way; a new
    runtime check of a cataloged name belongs at save, publication, or
    reactivation instead.
  - One transaction advisory lock per name,
    `pg_advisory_xact_lock(hashtext('signal-name'), hashtext(name))`
    (`SignalCatalogRepository.LockNamesAsync`), always in ordinal order and
    before any runtime row. Definition saves and publications take it shared for
    each name after the family lock and before `LockSignalStartsAsync`
    (`WorkflowDefinitionRepository.EnforceSignalCatalogAsync`, called by
    `AddAsync` with the stage `isPublished` gives and by
    `SetPublishedAsync(true)`); a reactivation commit takes it shared for the
    expected version's names before `GetInstanceForUpdateAsync`; an API throw
    takes it shared for its one name inside its transaction, after the
    idempotency replay and before `CountOpenAsync`; a catalog write takes it
    exclusively, then the entry row `FOR UPDATE`, and reads definitions,
    instances, subscriptions, and broadcasts without locks. `SetDefaultAsync`
    takes no name lock: it accepts only published versions, which passed the
    locked check. A new path that saves, publishes, or reactivates a version
    with signal events must take the same locks and run the same check.
  - `workflow_definition_signal_names` records one row per signal event with a
    valid name, cataloged or not, written by `AddAsync`
    (`PersistSignalNamesAsync`) and backfilled by `AddSignalCatalog`; it has no
    foreign key to entries. Catalog writes find live versions through it, check
    only the nodes that use their name, read pages of 50, and stop once a sixth
    problem shows there are more than the five they list; the unlocked preview
    lists up to 200. Definitions inserted directly
    into the database have no rows, so tests create live versions through the
    API. Reactivation adds the blocker `signal_catalog_mismatch`
    (`AddSignalCatalogReactivationBlockerAsync`, mode `optional`). A definition
    without signal events runs no catalog statement anywhere.
  - A catalog `403` is `WorkflowForbiddenException` with code
    `signal_catalog_forbidden` (`{"code","error"}` body); a policy refusal has no
    body, and the **Signals** page branches on the code, never the text.
    `Signals.CatalogMode` (`SignalCatalogModes.ParseMode`) decides only at
    publication or an API throw when a name has no entry; the list and
    uncataloged-name routes also read it to report the mode.
  - No catalog field holds JSON null, because a receiver's mapping refuses null
    unless its target is nullable: `SignalCatalogContract.PayloadProblem`
    refuses a null field in an API throw, and at publication an optional payload
    entry whose variable can be null (`CallSourceDeclaration.MayBeNull`) must set
    `required`. A change (`PUT`) must state `fields`, `throwRoles`,
    `allowClients`, and `allowWorkflows` (`[property: JsonRequired]`), so an
    omission cannot widen who may throw. A managed client reads entries without
    `createdBy`, `updatedBy`, or `signalRoles`.
  Every replica must be upgraded before a signal definition is saved: an older
  API routes a token onto a catch, or into a boundary's host, without a
  subscription, strands a token on a throw or signal end event, and changes a
  default without moving its start subscriptions. Signal boundaries need no
  migration beyond `AddSignalEvents` and `ValidateSignalEventConstraints`; throw
  and end events need `AddSignalThrowEvents`, whose down migration refuses while
  an `instance` broadcast remains; start events need `AddSignalStartEvents` and
  then `ValidateSignalStartConstraints` (outside a transaction), and the down
  migration refuses while a start delivery or a definition with a signal start
  remains. The catalog needs `AddSignalCatalog`, whose down migration refuses
  while any entry exists; mixed API replicas would publish, reactivate, and
  throw without it. The recipient cap of 250,000
  (`SignalSettings.MaxSubscriptionsPerBroadcastCap`) needs
  `RaiseSignalBroadcastRecipientCap` first, which widens `CK_signal_broadcasts_counts`
  to the same number (a test compares them) and whose down migration refuses while
  a broadcast has more than 100,000 deliveries. Change the constant only with a
  migration of the check, after measuring the whole-broadcast statements at the new
  size as EVENT-04G did.
- **Intermediate conditional catch events.** An
  `intermediateConditionalCatchEvent` is a persisted resting position with at
  least one incoming flow and exactly one unconditional outgoing flow. Its
  node-level configuration is:
  ```json
  {
    "conditional": {
      "condition": "approved == true",
      "deliveryMode": "durableAsync"
    }
  }
  ```
  `condition` is an NCalc expression (maximum 4,000 Unicode scalar values) over
  declared, persisted instance variables. It must reference at least one and at
  most 64 instance variables. A top-level `scope: "shared"` alias is rejected for
  both delivery modes. Definition analysis extracts dependencies from NCalc's
  parsed AST and rejects undeclared variables, unknown functions, and
  non-observable `sys.*`, `config.*`, `setting.*`, `mi.*`, and `gateway.*`
  context. Saving also rejects names NCalc never resolves
  (`ConditionalEventDefinitionAnalyzer.RejectUnresolvableNames`): a bracketed
  name with spaces inside its brackets (`[ approved ]`) and a built-in function
  in another casing (`If`, `max`); runtime analysis still accepts definitions
  saved earlier. Built-in NCalc functions, in the spellings of
  `SequenceFlowConditionEvaluator.BuiltInFunctionSpellings`, and Flowbit's pure
  string helpers, in any casing, are available; `FlowInfo` and
  gateway/multi-instance helpers are not.
  The condition is evaluated against the transaction's complete PostgreSQL
  current-variable snapshot when the token enters the event, and thereafter only
  when a complete transactional variable-write batch changes one of its
  extracted dependencies. All runtime variable producers use the same mutation
  tracker; administrative single/batch updates explicitly invoke the same
  coordinator.
  Evaluation and wake selection occur while the writer still holds the instance
  row lock and transaction, so competing API replicas cannot advance the same
  activation twice.
  A missing `deliveryMode` means `atomic`; the editor omits the field for that
  default.
  `atomic` evaluates and advances the token in the writer's transaction.
  `durableAsync` evaluates and atomically persists both a `conditionalWake` job
  and the token's exact job/activation wait fence; a PostgreSQL-leased worker later
  advances the already-latched flow without re-evaluating truth, even if a later
  write makes the expression false. The token, latch, job, history, and immutable
  workflow-definition id are database state; per-definition dependency plans are
  bounded rebuildable caches keyed by immutable definition id. Consequently API
  or worker restarts, cache eviction, and multiple replicas do not lose a wait or
  a latched wake. Active version changes require an identical normalized
  condition, effective delivery mode, and outgoing-flow contract; compatible
  open jobs are rebound to the target immutable definition in the locked switch.
  Deployment is additive but ordered: apply the migration, upgrade every API and
  Worker replica, then allow conditional definitions to be published or started.
  Mixed conditional-aware and legacy replicas are unsupported.
- **Conditional boundary events.** A `conditionalBoundaryEvent` has no incoming
  flow, one unconditional outgoing flow, and an `attachedToRef` pointing to a
  normal or multi-instance user task, an intermediate message/timer wait, an
  automatic task with `asyncBefore: true`, or a multi-instance call activity.
  Missing `cancelActivity` means
  interrupting and missing `conditional.deliveryMode` means `atomic`. A host may
  have eight timer, conditional, and signal boundaries combined; its error
  boundary is separate. Conditions use the same limits and instance-only dependency rules as
  intermediate conditional catches.
  Each host activation persists subscription state fenced by instance, host
  token, activation, and boundary node. Initial state is false, so initial truth
  captures immediately. Non-interrupting boundaries create sibling tokens and
  rearm after false; true-to-true does nothing, while every later false-to-true
  edge is captured even if an earlier durable occurrence is queued. A matching
  interrupting boundary cancels the host's work and waits at capture time. For a
  simultaneous batch, all non-interrupting boundaries are captured in node-id
  order, then the lowest-id interrupting boundary wins.
  One post-batch current-variable snapshot and one evaluation per affected
  authored node feed both catch tokens and targeted subscription rows. Durable
  occurrences are all latched before atomic continuations and carry unique
  subscription/occurrence job fences. The instance lock serializes writers,
  host completion, timer firing, cancellation, and workers. Successful user,
  message, service, and script outputs are evaluated before normal host exit;
  service/script error boundaries keep failure precedence, because a resumed
  failure holds the conditional drain until selection has cancelled the host's
  subscriptions. An already-running external call cannot be physically preempted,
  but its fenced late result is rejected after interruption. Exact active boundary
  contracts are required for version switching. The additive migration must precede all API, Worker, and
  editor upgrades; mixed legacy replicas are unsupported and no backfill runs.
- **Service tasks** select a connector through `service.type`; `rest` is the only
  connector implemented today, while the explicit discriminator keeps the model
  and editor dropdown extensible. REST calls run during the pass-through hop
  (`IServiceTaskInvoker` / `HttpServiceTaskInvoker`, a typed `HttpClient`). The
  URL, header values, and JSON body are built by substituting `${var}`
  placeholders from instance variables (`ServiceTaskTemplating`); on a `2xx`
  response the configured typed `outputMappings` extract dotted-path values,
  apply ordered defaults, strictly validate their declared JSON types and NCalc
  rules, then write the complete batch to instance variables (latest write wins).
  A target matching a process variable must use its type/array contract and runs
  both validations; undeclared targets are created by the mapping. No output is
  written until every mapping succeeds. A synchronous call runs inside
  the locked transaction with a bounded `timeoutSeconds`; an `asyncBefore`
  service task executes through durable Worker jobs, retries, and incidents,
  with the external call between staging and finalization transactions. The
  deployment-wide `WorkflowServiceTasks.MaxTimeoutSeconds` caps authored timeouts,
  `MaxResponseBodyBytes` bounds buffered responses, and the typed client's global
  timeout is disabled so the node timeout is authoritative. Missing URL/header
  placeholders fail strictly; missing body placeholders retain the permissive
  empty-string/`null` behavior. On a
  non-2xx/timeout/network failure the engine looks up an attached
  `errorBoundaryEvent` (see Error events). If one exists the token routes out the
  boundary's single error flow (and an optional `statusVariable` still receives
  the HTTP status, 0 before a response exists, so the error path can branch); if none
  is attached the transition fails with a `WorkflowDomainException` (rollback +
  400). Definitions are validated (`ValidateDefinition`) for a URL, allowed
  method, positive timeout, and complete output mappings.
- **Script tasks** mutate process variables during the pass-through hop in one of
  two authoring modes (`scriptFormat`), never both at once:
  - `ncalc` (default): `assignments` are NCalc expressions evaluated **in order**
    against a running overlay, so a later assignment sees an earlier one's write
    within the same node.
  - `javascript`: the `script` body runs in a sandboxed Jint `Engine` (no
    `AllowClr()` - no filesystem/network/reflection) with a single bound
     `execution` host object: `execution.getVariable(name)`,
     `execution.setVariable(name, value)`, `execution.getVariables()`,
     `execution.hasVariable(name)`, `execution.getFlowInfo(flowId)`. JavaScript
     definitions explicitly opt into the last capability with `usesFlowInfo=true`;
     older definitions with a direct `execution.getFlowInfo(...)` call are inferred
     during compatibility normalization. A script reads its own writes within the
     same execution (an in-memory overlay, same as the ncalc path). Dynamic
     `eval`/`Function` compilation is disabled and both author-time parsing and
     runtime execution use strict mode. `ScriptOptions` (`WorkflowScript`) bounds
     elapsed time, statements, memory, recursion, execution stack, regex duration,
     array size, and the depth/item/UTF-8 size of values crossing the JavaScript/JSON
     bridge. Caller cancellation is propagated instead of being converted into a
     task failure. These in-process Jint constraints are cooperative safeguards for
     trusted workflow administrators, not an out-of-process hostile-code boundary.
  In both modes, every write is coerced to the target's declared `dataType`/
  `isArray` (`CoerceScriptValue`) and must target a **declared process variable**
  (`model.variables`) - an undeclared `setVariable`/assignment target throws
  `WorkflowDomainException`, rolling back the transition. Each distinct target
  variable's `validation` rule is re-checked against the in-memory overlay
  (before persistence) so an error-boundary catch leaves nothing half-written.
  A script/assignment/validation failure routes out an attached
  `errorBoundaryEvent` like a service-task failure; with no boundary the
  transition fails (rollback + 400). NCalc division by zero and a result that
  is not a finite number are such failures: `EvaluateValue` maps
  `ArithmeticException` and `SerializeScriptValue` a non-finite value to a
  `WorkflowDomainException`, never an unexpected exception. `IScriptEvaluator`
  (`JintScriptEvaluator` in the infrastructure layer) also parse-checks a
  `javascript` body at author time (`Engine.PrepareScript`, no execution) via
  `ValidateDefinition`.
- **Exclusive gateways** evaluate non-default outgoing flows in ascending
  positive `conditionPriority`; the first flow whose `condition` is true wins,
  otherwise the required `isDefault` flow is taken. New and updated definitions
  require exactly one default, a nonblank condition and unique positive priority
  on every other outgoing flow, and at least two outgoing flows. Older immutable
  definitions with no authored priorities derive `1..n` from their existing
  `sequenceFlows` array order; older definitions without a default remain
  executable and fail at runtime only when no condition matches. Conditions are evaluated by
  `SequenceFlowConditionEvaluator` using [NCalc](https://github.com/ncalc/ncalc):
  instance variables are exposed as parameters and the full NCalc grammar is
  supported (comparisons `== != < <= > >=`, boolean `and`/`or`, arithmetic,
  parentheses, quoted string literals). String comparisons are case-insensitive;
  the result is coerced to a boolean so a bare variable name still works as a
  truthiness check (finite non-zero numbers / nonblank strings are truthy;
  non-finite numeric results are false). Large finite numbers do not overflow
  truthiness conversion. An optional
  `${ ... }` wrapper is stripped, and invalid or unresolvable expressions
  evaluate to `false`. Conditions are also parse-checked when a definition is
  created/updated. Beyond NCalc's built-ins (`Min`, `Max`, `if`, `in`, math
  helpers, which resolve only in that exact spelling,
  `BuiltInFunctionSpellings`), `SequenceFlowConditionEvaluator` registers **custom helper functions**
  (case-insensitive names, wired once in `CreateExpression` so evaluation and
  parse-checking agree): `Length(s)` / `Len(s)`, `IsNullOrEmpty(s)`,
  `IsNullOrWhiteSpace(s)`, `Contains(s, sub)`, `StartsWith(s, prefix)`,
  `EndsWith(s, suffix)`, `Lower(s)`, `Upper(s)`, `Trim(s)`, and
  `IsMatch(s, pattern)` (regex match, case-insensitive and culture-invariant,
  with bounded execution time as a ReDoS guard). Substring/regex matching is
  case-insensitive. These helpers work
  anywhere NCalc runs (gateway/flow conditions, assignee expressions, and
  variable `validation` rules). A
  helper called with too few arguments (or a mistyped name) is treated as unknown;
  since author-time `IsValid` only parse-checks grammar, such typos are not flagged
  and the expression simply evaluates to `false` at runtime.
- `requiresClaim` **is** enforced at runtime: such a `userTask` must be claimed
  (`POST /claim`) before its flows are available or can be taken, only the
  claiming user may act, and the claim is released on transition. `unclaim`
  clears it. Claim ownership is tracked on `user_tasks.ClaimedBy`
  (users default to `anonymous` when unspecified).
- **Claim inheritance** (`claimMode` on a `requiresClaim` `userTask`) lets a
  resting task auto-claim to a prior actor instead of re-prompting, resolved from
  `instance_history` (each taken flow logs `PerformedBy`):
  `fresh` (default) leaves it unclaimed; `previous` inherits the actor of the
  most recent user action anywhere in the instance; `fromNode` inherits the actor
  of the most recent user action taken from `inheritClaimFromNodeId` (another
  user-task node). If no matching history exists yet (e.g. the first time the
  task is reached) it falls back to unclaimed, so a retry loop claims once then
  stays claimed. Applied by `ApplyClaimInheritanceAsync` after the pass-through
  resolves in `StartInstanceAsync`/`TakeFlowAsync`, inside the locked
  transaction. Inheritance does not re-check roles (history stores no roles); the
  inherited user still passes the normal role check when they act.
  `ValidateDefinition` requires `requiresClaim` for a non-`fresh` mode and a valid
  `userTask` reference for `fromNode`.
- **Position-first administrative actions and batches.** There are no
  `isAdministrative` or `isBatchable` flow properties. Every administrative HTTP
  route and public service/engine entry point requires a nonblank actor and the
  shared `WorkflowAdministratorPolicy`, including discovery, audit reads, and
  retries of completed commands. It reads the current `Workflow.RequiredRole`:
  comma-separated, case-insensitive role matching, `admin` for missing/blank,
  and a custom value replacing the default. An authorized administrator
  selects one exact immutable workflow definition and an ordinary or
  multi-instance `userTask`, searches its active execution positions, freezes an
  explicit selection or an `allMatching` result with exclusions, and then chooses
  one authored action. Actions are either a selectable, non-default sequence flow
  from the task or the sole outgoing flow of an attached `timerBoundaryEvent`.
  Discovery and batch execution deliberately ignore node/flow roles, assignment,
  claim ownership, and the selected direct flow's condition. Direct-flow inputs
  still obey their declared required/type/array/validation contracts, downstream
  gateway conditions and automatic routing behave normally, and no workflow
  version is changed. A direct flow may reach any valid authored target. Parallel
  branches remain eligible and only the selected execution position moves unless
  the authored continuation has broader cancellation semantics.
  Multi-instance candidates represent the parent execution rather than individual
  child work items. `forceParent` cancels unfinished children without fabricating
  votes and traverses the selected flow once; `completeAllChildren` records an
  administrative completion and selected-flow count for every unfinished child,
  suppresses aggregate routing until they are closed, and then traverses the
  selected flow once. Administratively completed pending sequential children
  receive a node-visit start equal to their completion timestamp and the
  administrator as trigger; active start times remain unchanged, while cancelled
  pending children stay unstarted. Timer-boundary actions require the activation's exact
  `active` or `paused` subscription fence and ignore its due time. They always
  interrupt the host, even when authored with `cancelActivity=false`: the host
  task or unfinished multi-instance children and sibling timer jobs are cancelled,
  paused-job incidents are resolved, the existing token enters the boundary, and
  its unconditional, variable-free flow continues through normal routing. A
  concurrent natural timer wins exactly once and makes the administrative item
  stale rather than creating a duplicate traversal.
  A batch stores the exact definition, source node, action/flow/boundary, optional
  multi-instance mode, common payload, optional 1-1,000-character reason, actor
  snapshot, and frozen task/token/activation/timestamp/subscription identities.
  The `WorkflowBatchActions.MaxAffectedTasks` setting defaults to 10,000 and
  counts each ordinary task plus every multi-instance child the selection would
  complete or cancel; both freezing and preparation enforce the combined limit.
  Durable `administrativeBatchPrepare` and `administrativeBatchExecute` activity
  jobs process bounded pages with a fresh scope and transaction per item.
  Each preparation item rechecks the setting against the saved preparer roles;
  each execution item checks the saved confirmer roles. Unauthorized preparation
  becomes `ineligible`; unauthorized execution becomes `skipped` with
  `authentication_changed`. These are stored role snapshots, not live identity-
  provider queries. Setting changes affect subsequent checks, not an authorized
  transaction already executing or already committed asynchronous continuations.
  Preparation exposes eligible/ineligible rows, confirmation is optimistic and
  idempotent, execution revalidates every fence, cancellation stops only unstarted
  rows, and committed successes are never reversed. Stale or newly incompatible
  positions become `skipped`; a deterministic failure after downstream routing
  begins rolls the item transaction back and becomes `failed`. A successful
  item's generic result snapshots the actual post-route instance status,
  zero/one/many execution positions, and completion rather than merely echoing
  the authored target. Transition state, that result, history, node-execution
  metadata, and FlowInfo action and traversal evidence commit together as
  `administrativeAction`, correlated by batch and exact action identity.
  `asyncAfter` jobs retain the administrative context so their later traversal
  evidence and history remain correlated. Administrative operators are excluded from
  claim and assignment inheritance. The dedicated `/administrative-actions` UI
  groups direct and timer actions, displays ignored authorization/condition and
  forced-interruption warnings, reviews affected-task counts and blockers, and
  monitors paged results. All batch controls and data are cleared on authorization
  failure. Individual task actions continue through the ordinary task UI with
  their normal authorization and behavior.
  GET/POST `/api/instances/{id}/administrative-actions` additionally expose
  immediate direct-flow overrides on instance detail. Discovery uses a database
  instance filter before count/order/page; the internal candidate query permits
  an absent source-node filter only with an explicit positive instance ID.
  Positions include ordinary tasks and each multi-instance parent once, with
  selectable direct actions, typed inputs, and affected counts. POST accepts
  exact workflow/token/activation/position-timestamp/count fences; actor and
  audit identifiers remain server-owned. Missing/cross-instance positions return
  404 and stale same-instance positions return 409. The service locks the full
  runtime hierarchy before inserting the one-item batch audit, then routes via
  the scoped `IAdministrativeActionExecutor` in that same transaction. Ordinary,
  multi-instance, conditional-boundary, and `asyncAfter` paths commit only an
  owned transaction. The direct service completes the batch and commits execution
  plus audit once; failures leave neither. No administrative Worker jobs are
  created, while authored asynchronous continuations remain Worker-driven.
  The UI requires reviewing the exact action/destination/count and an explicit
  multi-instance mode before confirmation; it refreshes after success/conflict
  without automatic resubmission and clears restricted data on identity change
  or authorization failure. Timer overrides remain on the batch page. Ordinary
  task/inbox/claim/assignment/delegation/MI-interrupt APIs keep their existing
  permissions and immutable task-role policies; no caller override flag exists.
  This change reuses existing audit tables/settings without a migration. Pause
  administrative submissions and Workers and upgrade every API/Worker replica
  together so legacy replicas cannot retain the older bearer-only access.
- **Batch instance version changes.** The dedicated
  `/instance-version-changes` management page and
  `/api/instance-version-change-batches` API move a frozen population of running
  instances from one exact immutable source definition to one distinct published
  target definition in the same workflow family. Candidate search supports
  instance id, business key, active node, and the shared advanced current-variable
  filter. A selection is either explicit instance ids or an `allMatching` filter
  snapshot with exclusions. Creation materializes that selection once, rejects an
  explicit id that is no longer running on the exact source, and reads at most
  `WorkflowVersionChanges.MaxBatchInstances + 1`; the setting defaults to and is
  hard-capped at 10,000, so overflow is rejected rather than truncated. The
  trimmed audit reason is required and contains 1-1,000 Unicode characters.

  Creation only queues durable `instanceVersionChangeBatchPrepare` work. Its
  per-instance compatibility preview uses the same evaluator as a direct version
  change and mutates no instance. Warnings remain eligible; blockers and a changed
  source/timestamp fence become ineligible and stay visible on the frozen item.
  Confirmation requires the displayed eligible, ineligible, and warning counts
  plus the batch `UpdatedAt` fence, rechecks the dynamic
  `Workflow.RequiredRole` administrator policy and target publication, snapshots
  the confirmer's identity, roles, and allowed claims, and queues only eligible
  rows. The prepare and execute jobs have four attempts with delays of 10 seconds,
  one minute, and five minutes.

  `instanceVersionChangeBatchExecute` processes items independently. Under the
  normal workflow-family and instance locks it rechecks running status, exact
  source and timestamp, target publication/family, and full compatibility using
  the confirmer snapshot. Business drift is `skipped`; unexpected processing or
  exhausted-retry failures are `failed`. The durable stale count is an overlapping
  classification covering both preparation-time stale/ineligible items and
  execution-time `stale_since_preparation` skips; the separate blocked count is
  limited to non-stale preparation blockers. A success atomically changes the
  instance definition, updates target-owned open runtime snapshots, writes the
  immutable `workflow_instance_version_changes` audit with its nullable batch and
  batch-item correlation, and marks the item successful. There is no cross-item
  transaction or rollback of earlier successes. Paged item detail exposes the
  stored blockers, warnings, error, execution-result JSON, and correlated audit.
  Cancellation marks only unstarted
  preparing/eligible/queued items; an already-started item settles normally. The
  parent batch is reconciled from durable item counts after normal completion,
  cancellation, an expired final lease, or retry exhaustion. Successful audit
  entries link back to their originating batch; legacy and direct-change audits
  keep null batch correlations.
- Required `variables` are validated when starting an instance (chosen start
  event variables) and when taking a sequence flow (flow variables); missing
  required values are rejected.
- Instances move through `Running`, `Completed` (when the last active token
  reaches a normal `endEvent` or a `signalEndEvent`, or immediately on
  `terminateEndEvent`), `Faulted`
  (on entering an `errorEndEvent`), and `Cancelled` (`POST /cancel`) statuses.
- **Terminal reactivation.** Workflow administrators (the dynamic
  `Workflow.RequiredRole`) can preview `GET /api/instances/{id}/reactivation`
  and commit `POST /api/instances/{id}/reactivation` for completed or cancelled
  instances. Reactivation targets a previously completed/cancelled, current-
  version, top-level ordinary user task and creates a fresh root token, active
  work item, node execution, and activation fence. Async-before,
  multi-instance/branch-scoped, unsafe gateway, currently-triggered conditional
  boundary, dirty durable/runtime, and retained Complex Gateway state are
  rejected. Commit is fenced by workflow definition and `UpdatedAt`, reacquires
  released business-key ownership under lock, applies normal boundary and task-
  ownership initialization, and must leave exactly one stable active task at
  the requested node. Variables, FlowInfo summaries, history, receipts, and all
  old terminal runtime rows are retained; no authored sequence flow is recorded.
  The required 1-1,000-character reason and operator/role/new-activation details
  are appended in `instanceReactivated` history. The new root token is also
  stored as `workflow_instances.LastReactivationTokenId` (instance detail
  `lastReactivationTokenId`): tokens from it onward form the current run, and it
  survives history retention. Its additive migration backfills it from existing
  reactivation history. Faulted instances remain terminal and unsupported.
- **Error events.** An `errorBoundaryEvent` is attached to a `serviceTask`,
  `scriptTask`, or `callActivity` (`attachedToRef`) and catches that task's runtime
  failures (HTTP non-2xx/timeout/network, a script/assignment/validation error, or a
  call failure with its stable `call_*` code): the
  token routes out the boundary's single outgoing **error** flow instead of
  failing the transition, with an optional `errorVariable` capturing the failure
  reason. With no boundary attached, a failure throws a
  `WorkflowDomainException` (rollback + 400) - the historical no-boundary
  default. A boundary is pass-through (it auto-advances its one unconditional
  error flow, history note `error` then `boundary`) and may have no incoming
  flows. A script or call host has at most one boundary. A REST service host has at
  most eight, each with an optional `errorMatch` of HTTP statuses and inclusive
  ranges (`ErrorBoundaryMatchRules`), and at most one catch-all. Selection uses
  the failed invocation's status (`TaskExecutionOutcome.HttpStatusCode`): exact,
  then range, then catch-all; status `0`, statuses outside `100..599`, and
  scripts reach only the catch-all, and no match behaves like no boundary. A
  durable host's job policy applies to the result of each attempt, and its
  snapshot and output fence cover every boundary's error variable. An
  `errorEndEvent` must have at least
  one incoming flow and no outgoing flows. Newly authored definitions give it a
  required stable `errorCode` (case-sensitive, up to 300 characters, matching
  `[A-Za-z0-9][A-Za-z0-9._-]*`) and an optional `errorDescription` (up to 1000
  characters, falling back to the node name). Entering it ends the instance with
  `Faulted`; the code and resolved description are snapshotted on the execution
  token and exposed as `fault` by instance and transition DTOs. Legacy faulted
  tokens keep a nullable code and use the terminal node name as their description.
  It is typically reached via a boundary's error path, directly or through a
  handler task. The legacy
  `serviceTask.onError` (fail|continue) field has been removed in favor of
  boundary events (old definitions load tolerantly; the dropped `onError` value
  is ignored, and behavior is the no-boundary default = fail).
- **Intermediate message catch events.** An `intermediateMessageCatchEvent` is a
  resting node (like a `userTask`) that waits for an external system to deliver a
  message via `POST /api/instances/{id}/message`; it then maps the message payload
  into instance variables and advances down its single outgoing flow. Correlation
  is by instance id only (the instance must be `Running` and currently resting on
  the catch node); there is no cross-instance message-name/signal matching. The
  delivery caller authenticates against the catch node's expected `clientId` /
  `clientSecret` (sent as `X-Client-Id` / `X-Client-Secret` headers) and a required
  custom header named by `headerName` whose value must equal `headerValue`; an
  optional `headerValidation` NCalc rule is evaluated with the incoming header
  value bound as `header` (plus instance variables + `sys.*`/`config.*`/`setting.*`
  context) and must be truthy. All credential/header fields are `${var}`-templatable
  (`ServiceTaskTemplating.SubstituteScalar`), so a secret can be sourced from
  `${config.*}` / `${setting.*}` to stay out of the versioned definition JSON.
  Typed `outputMappings` extract dotted-path values from the inbound JSON,
  resolve ordered defaults, enforce strict scalar/array types, and evaluate NCalc
  rules against the final overlay. A required mapping must resolve from the
  current delivery or its mapping default; an older stored value cannot satisfy
  it. All mappings are staged before any write, so a failure returns 400 and
  leaves the instance waiting with no partial output. The
  message endpoint is `AllowAnonymous` (it does not use the user JWT); a client
  id/secret mismatch throws `WorkflowUnauthorizedException` (401), while a header
  problem (missing/mismatch/validation failure) or a not-running / not-waiting
  instance throws `WorkflowDomainException` (400). The resolved client id is
  recorded as `performedBy`/`sys.user` for attribution.
  **Credential/header resolution context.** The `clientId`/`clientSecret`/
  `headerName`/`headerValue` templates are resolved against stored instance
  variables overlaid with `config.*`/`setting.*` and the `sys.*` entries an
  unverified caller cannot influence (`sys.now`, `sys.today`, `sys.instanceId`,
  `sys.workflowId`, `sys.nodeId`, `sys.nodeName`) - **`sys.user` and `sys.roles`
  are deliberately excluded**, since for an anonymous delivery they come from the
  unverified `X-Client-Id` header and would otherwise let a caller satisfy a
  credential templated as `${sys.user}`. (The `headerValidation` NCalc rule, run
  only after the caller is authenticated, may still reference `sys.user`.) Secrets
  in credential/header fields should be sourced from `${config.*}`/`${setting.*}`,
  never written as literals in the definition JSON.
  **Response shape.** The endpoint returns a slim `MessageDeliveryAckDto`
  (`Id`, `CurrentNodeId`, `CurrentNodeName`, `CurrentNodeExternalId`, `Status`,
  `UpdatedAt`) - not the full `InstanceDetailDto` - so a node-credentialed webhook
  caller cannot read the workflow definition (which may contain other nodes'
  literal secrets) or the instance's stored variables/history.
  **Idempotency.** A catch may opt in with `message.deliveryIdempotency=true` and
  select its transport header with `message.deliveryIdempotencyHeaderName`
  (default `Idempotency-Key`). The `X-Idempotency-Key` alias is accepted only
  when the configured name is `Idempotency-Key`; custom names have no alias.
  The endpoint permanently reserves the trimmed,
  exact key for that instance in `message_delivery_receipts`. The first committed
  delivery returns 200; every authenticated reuse returns 409 and cannot consume a
  later catch. A receipt also owns the exact catch wait-history occurrence, so
  concurrent requests for one wait have one winner. Failed/rolled-back deliveries
  reserve nothing. Unconfigured catches retain the legacy behavior.
  Non-empty bodies must use a JSON media type, malformed JSON returns 400, and
  `WorkflowMessageDelivery.MaxPayloadBytes` bounds the request (default 1 MiB).
  A timer boundary can attach to a message wait to model reminders or an
  interrupting timeout; timer processing requires the Worker.
- **Message start events.** A `messageStartEvent` is an entry point (like a
  `startEvent`) that is started by an external system via
  `POST /api/workflows/{workflowKey}/message-start` rather than by a user. It is
  **system-only**: `IsStart` is intentionally false, so the user `POST /api/instances`
  path rejects it and the Blazor "pick a start event" page does not list it. It
  carries a `message` config whose typed `outputMappings` are its start-variable
  declarations (there is no separate node `variables` section). The remaining
  config is shared with an intermediate catch:
  `clientId`/`clientSecret`/`headerName`/`headerValue`/`headerValidation`/
  `outputMappings`. The caller addresses
  the workflow by its stable cross-version `workflowKey` (the published default
  version is resolved); an optional, single-valued `?startEvent={externalId}`
  selects a specific message-start event when the workflow has more than one.
  Multiple message starts must have nonblank, case-sensitive unique external ids;
  missing, repeated, ambiguous, or unknown selectors return 400. Auth mirrors the
  intermediate catch: exactly one client id/secret via
  `X-Client-Id`/`X-Client-Secret` (401 on mismatch) + required header (400 on
  missing/mismatch/validation failure), all `${var}`-templatable against an
  instance-less context (`config.*`/`setting.*` + non-caller-influenced `sys.*`;
  no `sys.user`/`sys.roles`/`sys.instanceId` since there is no caller/instance
  yet). Credential and correlation templates are resolved from fresh settings and
  fail closed when a required placeholder is missing. Each mapping declares
  `variable`, optional `path`, `dataType`, `isArray`,
  `required`, optional `defaultValue`, and optional NCalc `validation`. Supplied
  values are strictly typed; a missing path uses its default before the final
  required check. It is pass-through: after
  creating the instance the engine auto-advances off it (history note
  `messageStart`), like a `startEvent`. Entry-level transport idempotency uses the
  generic `flowNode.idempotency` contract described below; it is no longer part
  of `message`.
  Non-empty request bodies must use a JSON media type, malformed JSON returns 400,
  and `WorkflowMessageDelivery.MaxPayloadBytes` bounds the request (default 1 MiB).
  A slim `MessageStartAckDto` (`InstanceId`, `CurrentNodeId`, `CurrentNodeName`,
  `CurrentNodeExternalId`, `Status`, `CreatedAt`, and an optional `Fault`) is
  returned (never the full
  definition/variables/history, since the endpoint is `AllowAnonymous`). Its
  node type fits the 32-character execution-token `NodeType` column.
- **Generic start idempotency.** A `startEvent` or `messageStartEvent` may
  optionally configure
  `idempotency: { headerName, variable }`. An unconfigured entry ignores
  idempotency headers and retains unlimited-start behavior. A configured entry
  requires exactly one value in its configured HTTP header; the value is
  trimmed, must be nonblank, is limited to 300 Unicode scalar values, and is
  compared exactly and case-sensitively without Unicode normalization. When
  `headerName` is `Idempotency-Key`, `X-Idempotency-Key` is accepted as an alias;
  if both appear their trimmed values must be equal. Custom names have no alias.
  The key is permanently unique for the stable `WorkflowKey`, spanning all
  versions, configured entries, and both start routes; another workflow family
  may reuse it. `variable` is an implicit required scalar string populated only
  from that header and persisted as an instance variable. It must not collide
  case-insensitively with an entry variable/output mapping or the business-key
  variable. Authentication, framing, message-client, and the configured message
  correlation headers cannot be used as idempotency headers.

  Reservation uses `workflow_idempotency_claims` with the composite primary key
  `(WorkflowKey, IdempotencyKey)` and row locking inside the start transaction.
  Idempotency is reserved before the business key. A committed owner returns
  `409`, `Location: /api/instances/{id}`, and
  `{ "code": "idempotency_conflict", "instanceId": id }` from either start
  route. Completed, faulted, and cancelled owners remain permanent. Any later
  validation, mapping, business-key, script/service, or routing failure rolls
  back the new claim with the instance. External side effects made before a
  later rollback still need their own downstream idempotency contract. Raw keys
  are never returned or logged. Legacy `message.idempotencyVariable` definitions
  normalize in memory to this node-level shape; the migration backfills valid
  historical owners and fails rather than guessing malformed or colliding keys.
- **Generic start business keys.** A `startEvent` or `messageStartEvent` may
  configure `businessKey: { variable, uniqueness }`, where `variable` is an
  exactly named required scalar `string` start variable with no default (a typed
  mapping with a nonblank path on a message start) and
  `uniqueness` is `active` or `all`. Once any entry enables the feature, every
  entry in that definition must configure it. Values are explicit JSON
  strings, trimmed, nonblank, limited to 300 characters, and compared exactly
  and case-sensitively. Claims are scoped by stable `WorkflowKey` across all
  definition versions. `active` releases when the instance becomes completed,
  faulted, or cancelled; `all` remains permanent. Normal duplicate starts return
  409 (`business_key_conflict`, `existingInstanceId`, and `Location`). A
  message-start duplicate also returns 409, but its slim anonymous response uses
  `code: "business_key_conflict"`, `instanceId`, and `Location`. Message
  Entry idempotency may coexist only on a different variable: idempotency identifies a
  transport retry, while the business key identifies the domain instance;
  idempotency is checked first and therefore determines the conflict when both
  keys already exist.
  Enablement is prospective and irreversible for a workflow key: existing
  instances stay unkeyed/non-blocking, and older unkeyed versions cannot start.
- **Node roles are enforced** at runtime for `userTask` and user-initiated
  `startEvent` nodes. The caller's identity and roles come from a validated JWT
  (name + role claims), not from request fields.
  - A `userTask` with a non-empty `roles` list can only be claimed/acted on by a
    caller holding one of those roles; an empty `roles` list is open to anyone.
    `GetAvailableFlowsAsync` hides flows when the role does not match;
    `ClaimAsync`/`TakeFlowAsync` reject with a `WorkflowDomainException`.
  - A user-initiated `startEvent` with a non-empty `roles` list can only be
    started by a caller holding one of those roles; an empty `roles` list is
    open to anyone. `StartInstanceAsync` rejects unauthorized starts with a
    `WorkflowDomainException`.
  Sequence-flow `roles` are enforced at runtime for `userTask` flows (against
  JWT role claims, same semantics as node roles: empty list = open to anyone).
  `GetAvailableFlowsAsync` hides a flow whose roles the actor doesn't hold, and
  `TakeFlowAsync` rejects an attempt with a `WorkflowDomainException`. This
  stacks on top of the task's own node roles and claim ownership. `userTask`
  flows can also carry a `condition` (NCalc): the engine filters visible actions
  using values already stored on the instance and re-checks the same stored-state
  guard under lock before applying submitted action variables. A flow with
  `canActWithoutClaim=true` may additionally declare `canActWithoutClaimRoles`;
  these roles stack with node/flow roles only when the caller does not own the
  claim. Empty bypass roles preserve unrestricted bypass for otherwise-authorized
  actors, including when another actor owns the claim. Direct assignment is never
  bypassed.
- **Direct user-task assignment.** A normal (non-multi-instance) `userTask` may
  carry an `assignee` NCalc expression. The expression is evaluated once when
  the work item is created against the latest instance variables plus the normal
  `sys.*`/configuration context; a valid non-empty string (maximum 300 characters)
  is snapshotted to `user_tasks.Assignee`. Assigned tasks require no claim, but
  node and flow roles still apply. Missing/unresolvable/non-string results log a
  warning and create a shared-pool task using the node's `requiresClaim` setting,
  unless the node also uses `requiresAssignment`, in which case the unassigned
  task remains hidden pending assignment.
  Assignment matching is case-insensitive and is enforced by inbox, flow, claim,
  and task action endpoints. Existing collection multi-instance assignment is
  unchanged; assignee expressions are rejected on every multi-instance task.
- **User-task due dates and priorities.** A `userTask`, including a
  multi-instance one, may carry `dueDate` (a fixed ISO-8601 duration counted
  from work-item creation, a fixed offset date-time, or an NCalc expression
  giving either as text; `UserTaskDueRules`) and `priority` (NCalc giving an
  `int`). `ToSnapshot` resolves them with the assignee context for a normal
  task and once per multi-instance execution, gated like role-policy capture;
  the repository saves `user_tasks.DueAt` (duration added to the row's
  `CreatedAt`) and `Priority` in `NewUserTask` and the bulk child insert.
  Unusable results log a warning and leave the value null; transitions never
  fail, values are never recomputed, and version contracts ignore both
  properties. Inbox, task, task-history, management, and distribution DTOs add
  `DueAt`, `Priority`, and a read-time `DueStatus` (`overdue`, `dueSoon`,
  `upcoming`) from `UserTaskDueClock`, using one request instant and the
  `UserTasks.DueSoonThreshold` engine setting (default `P1D`), read lazily at
  most once per scope so requests without due dates keep their query counts.
  The inbox sorts by `dueAt`/`priority` with NULLS LAST and filters by
  `dueStatus`, `dueFrom`/`dueTo`, and `minPriority`/`maxPriority` in
  `BuildInboxWhere`, before visibility, one-per-actor selection, count, order,
  and paging.
- **Business calendars.** A timer `timeDuration` (`timer.calendar`) and a
  user-task `dueDate` duration (`dueDateCalendar`) can name a calendar in
  `business_calendars`: weekly working periods, holidays with optional hours,
  and an IANA time zone, read with `TimeZoneInfo` and the host's data.
  - **Counting.** `BusinessCalendar.TryAdd` counts days as working days at the
    same time of day, then hours as working time. A local time maps to the first
    instant the clock shows it or later. Weeks and fractional days are rejected
    with a calendar (`TimerDefinitionRules.TryParseWorkingDuration`), and so is
    a duration longer than the 36,525 days the calculation searches
    (`BusinessCalendarRules.CountableDurationProblem`). Duration, date, and
    working-period patterns read ASCII digits only, as the editor does.
  - **Resolution.** The scoped `BusinessCalendarResolver` loads each calendar
    once per scope without locks.
  - **Timers.** Activation (`ResolveTimerScheduleAsync`, timer-start
    reconciliation) computes and saves `NextDueAt` plus
    `timer_subscriptions.ScheduleCalendar`. A missing calendar fails the
    activation. A timer start that cannot be scheduled keeps a paused
    subscription and a `timer_schedule_failed` incident job with no
    `ScheduledOccurrenceAt`; retrying it cancels that subscription, and the next
    reconciliation schedules the timer start again.
  - **Due dates.** `ResolveUserTaskDueAndPriority` produces a working
    `UserTaskDueValue` that `WorkflowRuntimeRepository` resolves at the work
    item's `CreatedAt`. An uncountable due date is left null with a warning.
  - **References and deletion.** Saving and publishing a version replaces its
    `workflow_definition_business_calendars` rows, with calendar rows locked
    `FOR KEY SHARE` in name order. Deleting a calendar locks it `FOR UPDATE` and
    is refused while a published version, a running instance, or an open job
    uses it. `WorkflowDefinitionReadinessChecker` requires named calendars to
    exist with exact casing.
  - **Versions and edits.** Timer contracts include the calendar;
    `dueDateCalendar` is left out like `dueDate`. Editing a calendar never moves
    a saved due time.
- **Expression timers.** On an `intermediateTimerCatchEvent` or
  `timerBoundaryEvent`, a `timeDate` or `timeDuration` that is not a fixed value
  is an NCalc expression (optional whole-value `${...}` wrapper) over declared,
  persisted instance variables; timer starts and `timeCycle` stay fixed.
  - **Classification.** `TimerDefinitionRules.ClassifyScheduleValue` shares
    UI-04's intended-fixed rule and `QuotedLiteral`; text that is evidently a
    fixed value, the other property's value, recurrence text, or `${...}` inside
    text is rejected rather than read as an expression. The editor's
    `classifyTimerScheduleValue` must give the same results.
  - **Analysis.** `TimerExpressionDefinitionAnalyzer` runs last in
    `ValidateNormalized`, only for expression values. It rejects undeclared
    references, ambiguous casing of referenced names, shared aliases, `sys.*`,
    `config.*`, `setting.*`, `mi.*`, `gateway.*`, and functions evaluation
    would not resolve, including a built-in in another casing (`If`, `max`;
    `SequenceFlowConditionEvaluator.IsGeneralFunction`), then bracketed names
    with spaces inside the brackets (`FindPaddedParameter`, shared with
    conditional events), and evaluates a variable-free expression at once.
    Unlike conditional events, which shipped earlier, these rules also apply
    when the plan cache analyzes a definition at activation.
  - **Activation.** `ResolveTimerScheduleAsync` evaluates once per activation
    from the activation's stored instance values and one shared `activatedAt`.
    Staged service/script jobs read instance variables before their boundaries
    and merge shared values after them. Results must be text in the property's
    fixed grammar; a `datetime` without an offset fails.
  - **Failures.** Every evaluation or arithmetic failure becomes a value-free
    `WorkflowDomainException` naming the node, property, and cause, plus one
    value-free warning log. Never copy an NCalc message (it can contain values)
    or throw `WorkflowConflictException` (the Worker completes such a job as
    stale). Synchronous requests roll back with `400`; Worker jobs retry, then
    open an incident.
  - **Persistence and versions.** `ScheduleExpression` keeps the authored text
    and `NextDueAt` the result; nothing re-evaluates a saved schedule. Version
    contracts compare authored text, wrapper included.
  - **Reactivation.** The preview blocks a target whose expression boundary
    cannot be scheduled (`timer_boundary_unresolvable`) and warns about an
    already-due timer boundary (`timer_boundary_already_due`).
- **Cron timer starts.** A `timerStartEvent` may set `timer.cron` (a Flowbit
  extension) with a required IANA `timer.timeZone`; catches and boundaries
  reject both, and `calendar` is rejected with cron.
  - **Grammar.** `CronScheduleRules` (Shared) owns the five-field dialect,
    field limits, and the 400-year Gregorian feasibility check; its problems are
    worded to follow the property name. The editor's `parseCronSchedule`, inside
    the save validator markers, must give the same results and messages
    (`CronScheduleFixtures` feeds both). Only a timer start names cron in the
    exactly-one-schedule message.
  - **Calculator.** `CronTimerSchedule` is the only code that reads the pinned
    Cronos 0.13.0 package (Service only). It resolves the zone through
    `IanaTimeZones`, returns UTC instants strictly after its reference, accepts a
    result only within 36,525 days, and returns null for no result or the end of
    the representable range. Pass the expression exactly as authored: a range and
    an equivalent list differ in a repeated daylight-saving hour.
    `CronTimerScheduleTests` pins the calculator; an upgrade must pass it.
  - **Dispatch.** Never model cron as a `WorkflowTimerSchedule` with a null
    interval (`Resolve` throws for it). Use `ResolveFirstCronOccurrence` (first
    after activation; more than one minute late skips to the first after now)
    and `ResolveNextCronOccurrence` (after the nominal time and at or after
    `notBefore`; one lookup after any outage). `TimerScheduleKinds.IsRecurring`
    covers cron for misfires.
  - **Persistence.** `timer_subscriptions.ScheduleTimeZone` holds the zone and
    `ScheduleExpression` the trimmed text; `Occurrence` starts at 0 and is a
    fencing generation. `CK_timer_subscriptions_cron_shape` and
    `CK_timer_subscriptions_cron_not_completed` keep cron rows timer-start shaped
    and never completed. `AddCronTimerSchedules` adds them `NOT VALID` in one
    transaction, and `ValidateCronTimerScheduleConstraints` validates them outside
    one: keep statements that run outside a transaction in a migration of their
    own, which a stopped run can apply again. A cron subscription is only
    advanced or cancelled; a missing successor throws so the firing, its
    instance included, rolls back. Never recompute a saved `NextDueAt`.
  - **Preview.** `TimerSchedulePreviewService` backs
    `POST /api/workflows/timer-schedules/preview` and
    `GET /api/workflows/timer-schedules/time-zones` inside the
    `Workflow.RequiredRole` group, not behind `Settings.RequiredRole`. It reads no
    definition and writes nothing.
- **Required assignment and assignment inheritance.** A normal `userTask` may set
  `requiresAssignment=true`. While its active work item has no `Assignee`, regular
  inbox and actor-scoped task reads omit it and claim/action endpoints reject it;
  assignment managers and, when configured, the external distributor can still
  list and assign it. Unassigning hides it again and does not rerun automatic
  ownership resolution. This mode is separate from claiming and cannot be
  combined with `requiresClaim`, non-fresh `claimMode`, or a multi-instance
  target. The workflow must configure at least one top-level
  `taskAssignmentRoles` entry after trimming, blank removal, and case-insensitive
  deduplication, or complete `taskDistribution` credentials. A configured
  `taskDistribution` always requires both fields, even when manager roles exist.
  Assignee expressions and inheritance do not satisfy that definition-level
  assignment-channel requirement.
  `assignmentMode` is `fresh` (default), `previous`, or `fromNode` with
  `inheritAssignmentFromNodeId`. Fresh mode may use the normal `assignee`
  expression. Previous/fromNode mode evaluates once on entry and selects the most
  recent completed source work item (including a multi-instance child); its
  recorded `Assignee` wins, otherwise `CompletedBy` is used. If that one selected
  row has neither, the task remains hidden rather than scanning older rows.
  Successful inheritance writes a `taskAssignment` audit row performed by
  `system` with `authority=assignmentInheritance` and source/candidate metadata.
  Manager-enabled definitions can start without family distributor credentials.
  For distributor-only definitions, starts require credentials on the current
  published default; default changes and default deletion are guarded while
  running distributor-dependent instances would otherwise be stranded.
- **Manager-controlled task assignment.** A workflow definition may declare
  top-level `taskAssignmentRoles`. An authenticated actor holding at least one
  configured role on the immutable workflow version that owns a task can list
  its active work items through the task-management API and directly assign,
  reassign, or unassign them. This applies to normal user tasks and active
  multi-instance children. Assigning snapshots a case-insensitive actor id in
  `user_tasks.Assignee`, clears any claim, and makes the item directly assigned;
  the manager does not need the task's node role.
  Unassigning clears both assignee and claimant and restores the authored node's
  `requiresClaim` behavior without re-evaluating an assignee expression, claim
  inheritance, or assignment inheritance. A required-assignment task therefore
  returns to the hidden assignment queue. Mutations require the task's expected
  `UpdatedAt`; stale writes return 409, while an exact desired-state retry is an
  unchanged 200 response.
  Each real change writes a `taskAssignment` instance-history row with the
  manager, previous/new ownership, and optional reason. A missing or empty
  `taskAssignmentRoles` list disables management for that workflow version.
- **Standing user delegation.** Delegation is a runtime/worklist extension, not
  workflow-definition data or a BPMN node. An authenticated delegator may grant
  another canonical user access to tasks assigned to or claimed by the
  delegator for selected stable workflow keys and a finite UTC validity window
  `[ValidFrom, ValidUntil)`. Original `Assignee`/`ClaimedBy` ownership is retained
  and both users may act concurrently. Grants are direct-only (never
  transitive), retained after rejection/revocation/expiry, and may optionally
  require delegate acceptance according to a per-workflow policy snapshotted at
  grant creation. `Delegation.AdminRoles` is a comma-separated engine setting
  for cross-user administration and defaults to `admin`.
  Delegated access is resolved in the authoritative inbox query before count,
  sort, and paging, then rechecked under the task mutation transaction. It
  permits task visibility, flow inspection/action, and unclaiming the
  delegator's claim; it does not permit claiming a pool task on another user's
  behalf, assignment management, instance cancellation, parent multi-instance
  interrupts, or creating a further grant as the represented user. Node/flow
  authorization and expression context still use the real delegate's JWT:
  `sys.user`, `sys.roles`, and `sys.claim.*` identify the delegate, while
  `sys.actingFor` identifies the represented owner. Audit records retain the
  real performer and add nullable `ActingFor`/`DelegationId` attribution.
  Multi-instance `onePerActor` and later claim/assignment inheritance use the
  represented identity (`ActingFor ?? actual user`).
- **External task distribution.** A workflow definition may optionally declare
  top-level `taskDistribution: { clientId, clientSecret }`. These values may be
  literals or `${setting.*}` / `${config.*}` templates; literal secrets are
  retained in the immutable definition JSON and should be avoided in production.
  The anonymous `/api/task-distribution/workflows/{workflowKey}/tasks` API validates
  `X-Client-Id` / `X-Client-Secret` against the current published default
  definition, then lists or mutates active tasks from every version sharing that
  stable workflow key. This family-wide, current-default authority is independent
  of manager authority, which remains tied to each task's immutable version.
  Credential templates resolve only against trusted
  configuration/settings, never caller data, instance variables, or `sys.*`.
  The external client needs neither `taskAssignmentRoles` nor node roles.
  Assignment mutations reuse the manager transaction, stale-write protection,
  desired-state retry behavior, and multi-instance ownership checks. Real
  changes record the client id as `PerformedBy` and `authority=taskDistribution`
  in the audit payload. Missing configuration disables this machine API for the
  workflow family. Settings are freshly read during machine authentication so
  credential rotation takes effect on the next request. Its task list includes
  unassigned `requiresAssignment` work even though regular inboxes omit it.
  Instance-facing workflow details redact `taskDistribution.clientSecret`.
- Authentication: `Authentication:Mode=OpenIdConnect` uses a confidential
  client; alternatively `Local` provides production-supported database-backed
  password login and HS256 tokens with exact-case `Username` as the default
  identity claim. `LocalIdentityService` owns users, attributes, lockout and
  rotating hashed refresh sessions through `ILocalIdentityRepository`; only
  the API holds the signing key. External tokens are validated without a
  directory lookup and retain their own roles/claims. Deactivation/password
  changes revoke refresh/UI sessions, while issued access tokens remain valid
  until expiry. Directory writes use an independent PostgreSQL transaction
  advisory lock, including bootstrap and last-administrator checks. Apply the
  additive migration before selecting Local. See [Local authentication](docs/local-authentication.md).
  OpenIdConnect uses a confidential
  authorization-code UI client with S256 PKCE by default; `UsePkce=false` is an
  explicit confidential-client compatibility option. The API validates JWT
  access tokens using trusted discovery/JWKS, audience and lifetime, and
  requires the configured API scope while preserving workflow permissions and
  machine credential routes. The UI owns protected in-memory tickets/tokens per
  login; the browser receives only a session identifier cookie. One UI process
  is supported and restart signs users out. Per-session token refresh is
  serialized; API mutations and AI streams are never replayed automatically.
  Cookie and circuit validation both reject expired/revoked/missing sessions.
  Token refresh must not resurrect a removed session or change actor identity.
  `DevelopmentToken` is accepted only in Development and retains the shared
  process-wide `/token` utility (`DevTokenFactory` + `TokenState`) with matching
  symmetric `Jwt:*` API/UI settings. OIDC never falls back to that key or exposes
  the token utility. Custom test claims cannot replace identity, role, or JWT
  protocol claims; `WorkflowContext:AllowedClaims` independently controls
  expression access. See [OIDC configuration and operations](docs/openid-connect.md).
  The canonical workflow actor may be selected with the process-latched
  `flowbit.engine_settings` row `Authentication.UserIdentityClaim` (namespace
  `Authentication`, key `UserIdentityClaim`, value such as `sub` or `oid`). The
  setting is loaded at API startup and is a strict override. A non-default OIDC
  name-claim setting is the next strict override; otherwise every mode uses
  `Username`, then the literal `ClaimTypes.Name` URI, then `sub`/mapped
  `NameIdentifier`. Only absent claims fall through, never invalid present values.
  Bare JWT `name`, `preferred_username` and `flowbit_user` are not default aliases.
  Development and Local issuers emit exact-case `Username`. Preserve actor strings at provider
  provisioning; no automatic ownership migration changes them. When configured, the token must
  contain one nonblank, unambiguous value no longer than 300 characters or the
  request fails with 401. That identity drives `sys.user`, inbox/assignee matching,
  claims, completions, and actor audit fields. Roles and allowlisted `sys.claim.*`
  values remain independent. `GET /api/auth/context` returns the resolved actor to
  the Blazor UI. Changing the claim requires restarting every API replica and must
  be treated as an identity migration for active work.
- **Settings management.** Authenticated administrators can manage deployment-wide
  string settings at `/engine-settings` and typed JSON workflow context settings at
  `/workflow-settings`. Both tables carry an optional 1,000-character description;
  namespaces and key/name identifiers are immutable after creation, while values and
  descriptions use `UpdatedAt` optimistic concurrency. The corresponding
  `/api/engine-settings` and `/api/workflow-settings` CRUD groups require any role in
  the comma-separated `Settings.RequiredRole` engine setting (missing/blank defaults
  to `admin`). Workflow setting rows are read from PostgreSQL for each new request or
  worker scope, then snapshotted within that scope, so committed edits are visible
  across processes without a process-local expiration delay. The reserved
  `AiAuthoring.Models` engine setting (matched ignoring case) holds the AI assistant's
  models and keys; the generic engine-settings service never lists it and refuses to
  create, update or delete it. It is managed only through `/ai-models` and
  `/api/ai-models` with the same `Settings.RequiredRole` authorization. Business
  calendars (`/business-calendars`, `/api/business-calendars`) use the same role
  and `UpdatedAt` concurrency, and so do signal catalog writes, usage, preview,
  and uncataloged names (`/signal-catalog`, `/api/signal-catalog`); reading the
  catalog also accepts `Signals.RequiredRole`, `Workflow.RequiredRole`, and
  clients with `signals.read` or `signals.throw` (`SignalCatalog.Read`).
  `Signals.CatalogMode` (`optional` or `required`) is an ordinary engine-setting
  row, seeded by `AddSignalCatalog`. Engine-setting create/update paths require an explicit
  authenticated actor, including AI-model create/update/delete writes to their
  containing row. `CreatedBy` and `UpdatedBy` are nullable 300-character strings;
  null preserves unknown historical attribution, creation sets both, and updates
  preserve the creator. Never accept these fields from request bodies.
  `Webhooks.CaptureEnabled` is the protected canonical `Webhooks`/`CaptureEnabled`
  row: generic management normalizes Boolean strings, rejects aliases and deletion,
  and retains ordinary optimistic-save timestamps. Database guard/audit triggers
  enforce the row and record one webhook audit entry per actual toggle. The SQL
  helper `set_lifecycle_event_capture` retains unchanged-call no-ops and advances
  timestamps monotonically on changes. Capture DTO metadata means the latest
  setting edit, including description-only saves. The consolidation migration
  removes the old singleton table with no compatibility view: coordinate API/UI/
  Worker upgrades and stop old writers first.

- **History and audit retention.** `/retention` manages ten deployment-wide
  categories through `/api/retention`, authorized by `Settings.RequiredRole`,
  including the `webhookDeliveries` and `lifecycleEvents` webhook categories and
  `signalBroadcasts` (finished broadcasts, `expired` included, aged from
  `CompletedAt`, with their deliveries and job links; pending work, and a
  broadcast past its expiry that no Worker has settled yet, is protected).
  New history, webhook, and signal categories default to keep forever; the Worker initializes job
  and incident periods from its existing configuration once. `Flowbit.Worker`
  performs hourly and durable manually requested cleanup using the same
  coordinator, limits, and database load protections. The UI never executes a
  cleanup worker. Retention uses a separate two-connection pool, small batches,
  short transactions, and skips locked instances. Workflow-owned rows age from
  `workflow_instances.FinishedAt`, not `UpdatedAt`; global shared revisions age
  from creation. Existing job/incident clocks and protections remain in effect.
  Preserve current-value source history, lifetime FlowInfo summaries, permanent
  idempotency/message receipts and their referenced rows, and all batch audit
  structures. Shared revisions additionally preserve catalog current/value
  revisions and request references. History deletion and `HistoryPrunedAt`
  commit together under the instance lock; both reactivation preview and commit
  reject pruned instances. A policy change cannot restore deleted data or
  reactivation. Apply the migration and upgrade all API/Worker replicas before
  enabling retention; mixed legacy cleanup workers are unsupported.
  - **Finish-order scan (PERF-01 phase 3).** The six tables of the four instance
    history categories are read in `("FinishedAt", "Id")` order from a position
    per table in `retention_coordinator."ScanPositionsJson"`
    (`RetentionRepository.InstanceScan.cs`). Only an instance whose rows were all
    read moves a position; one with more rows than a batch keeps a row position,
    and the position waits before it. Each run takes a fresh cutoff; a position
    never lies after a cutoff, so it never passes an instance that can still
    finish before one. Never reintroduce a scan from the lowest instance id.
  - **Lock order of a batch.** Coordinator, policy (`FOR SHARE`), then the
    instances that own a row to delete, by id, `FOR UPDATE SKIP LOCKED` and
    checked again under the lock; then, for shared revisions, catalog rows in
    ordinal key order. Retention never waits for an instance, rows, deletion,
    markers, positions, and the queue commit in one transaction, and a pruned
    instance's `UpdatedAt` moves (its revision for reactivation and the diagram).
  - **Revisit queue.** `retention_revisits` (`TableName`, `InstanceId`, no foreign
    key) holds instances behind a position that still need a visit: one that was
    locked when its scan reached it, and one whose row another category's
    deletion released (`QueueReleasedAsync`: a deleted variable row's node visit
    and update audit, a deleted shared revision's node visit). Each run takes a
    table's queue first. **A new protection that can end later must queue a
    revisit in the same transaction that ends it**, or the released row stays
    forever. `RetentionRulesComparisonTests` compares what retention leaves with
    a fixpoint of the rules; extend its rules and data with any new protection.
  - **Turns.** A category's turn ends after 30 seconds of database work
    (`RetentionExecutionOptions.CategoryTurnMilliseconds`); a run that ends with a
    category at its turn makes the next run due at once. The Worker waits the
    longer of `RetentionBatchDelayMilliseconds` and three times the batch's work
    (`RetentionTickResult.WorkMilliseconds`). The preview answers within 3 seconds
    and counts from the positions; a statement it runs out of time on, or a lock
    wait, ends it with `isLowerBound`, never a `500`.

Definitions are versioned: `POST /api/workflows` creates v1, `PUT
/api/workflows/{id}` creates a new immutable version, and only a *published*
definition can start instances. Each version row gets a fresh `Id`, but they
share the JSON model `id` via the denormalized `WorkflowKey` column
(`WorkflowSummaryDto`/`WorkflowDetailDto` expose it as `workflowKey`), which is
what the cross-version `workflowKey` instance search matches.

### HTTP API

- `WorkflowDefinitionEndpoints` (`/api/workflows`): `GET /` (latest per
  definition), `GET /{id}`, `POST /` (create), `PUT /{id}` (new version),
  `POST /{id}/publish`, `DELETE /{id}`,
  `GET /{workflowKey}/callers?candidateId=&deletingId=&page=&pageSize=` (published
  callers and their compatibility with the current default, a candidate, or what would
  remain after a deletion; an advisory `CallersPreviewDto`),
  `POST /timer-schedules/preview` (the next 1-10 occurrences of an unsaved cron
  schedule, in its zone and UTC; `TimerSchedulePreviewDto`; writes nothing),
  `GET /timer-schedules/time-zones` (the host's IANA ids),
  `POST /{workflowKey}/message-start` (start a new instance via a messageStartEvent;
  `AllowAnonymous` — auth is the node's client id/secret + required header, not
  the user JWT; returns a slim `MessageStartAckDto`; a configured idempotency or
  business-key duplicate returns `StartConflictDto` with 409 and `Location`).
- `WorkflowInstanceEndpoints` (`/api/instances`): `POST /` (start; optional
  `startEventId`; a configured idempotency value is accepted only through its
  HTTP header and a duplicate returns `StartConflictDto` with 409/`Location`),
  `GET /?status=&instanceId=&workflowId=&workflowKey=&businessKey=&nodeId=&nodeExternalId=&var=&includeVariables=&sort=&page=&pageSize=` (paged),
  `POST /search` (same native selectors/defaults plus an advanced JSON
  `variableFilter` and structured sort),
  `GET /inbox?instanceId=&workflowId=&workflowKey=&businessKey=&nodeId=&nodeExternalId=&dueStatus=&dueFrom=&dueTo=&minPriority=&maxPriority=&var=&includeVariables=&sort=&page=&pageSize=` (paged, actor-scoped),
  `POST /inbox/search` (advanced actor-scoped search), `GET /{id}`,
  `GET /{id}/diagram-history` (instance-detail read access; grouped retained
  nodes and traversal counts for the current exact version across all runs,
  with coverage metadata; execution-detail permission remains separate),
  `GET /{id}/calls?page=&pageSize=` (paged direct outgoing calls, newest first; never
  captured values), `GET /{id}/flows` (available sequence flows), `POST /{id}/claim`,
  `POST /{id}/unclaim`, `POST /{id}/flows/{flowId}` (take a flow),
  `POST /{id}/message` (deliver a message to an `intermediateMessageCatchEvent`;
  `AllowAnonymous` - auth is the node's client id/secret + required header, not
  the user JWT; body is the raw JSON message payload; returns a slim
  `MessageDeliveryAckDto` (no definition/variables/history), 401 on a client
  id/secret mismatch, 400 on a header problem or when not running/waiting),
  `POST /{id}/cancel`. The instance-list and inbox GET/POST searches return
  `PagedResult<T>` (`Items`, `Page`, `PageSize`, `TotalCount`); `pageSize`
  defaults to 50 and is clamped to a max of 200. The inbox uses offset paging;
  the instance list uses its documented opaque cursor contract. GET accepts up
  to three repeated `sort=field:direction` clauses and POST uses the equivalent
  structured objects, with case-insensitive `asc` or `desc` directions.
  Instance sortable fields are `id`, `createdAt`, and `updatedAt`; inbox sortable fields are
  `userTaskId`, `instanceId`, `taskCreatedAt`, `taskUpdatedAt`,
  `instanceCreatedAt`, `instanceUpdatedAt`, `dueAt`, and `priority` (the last
  two sort tasks without a value last in both directions). Instance ordering defaults to
  `updatedAt:desc`; inbox ordering defaults to `taskUpdatedAt:desc`. Unknown,
  malformed, blank, or duplicate clauses and more than three clauses return 400.
  If instance `id` or inbox `userTaskId` is not an explicit clause, the
  repository appends it in the final clause's direction as a deterministic
  paging tie-breaker. Composite timestamp/id indexes support the default and
  common single-field timestamp order paths; other multi-field combinations may
  still require PostgreSQL to sort the filtered result.
  `includeVariables=true` adds a compact `variables` dictionary with only the
  latest JSON value per name; otherwise that property is omitted. The instance
  list loads variables in one page-bounded query only when requested. The inbox
  always projects page-bounded latest variables to evaluate stored-state action
  visibility, so returning them adds no database query.
  `InboxItemDto` exposes `TaskCreatedAt`, `TaskUpdatedAt`, `InstanceCreatedAt`,
  and `InstanceUpdatedAt`; its legacy `CreatedAt` and `UpdatedAt` properties remain
  aliases for the task timestamps.
  Inbox role/assignment/claim filtering, counting, ordering, and paging all run
  in PostgreSQL. The service loads definitions only for the returned page to
  calculate outgoing-flow `CanAct`/`CanClaim` flags.
- `UserTaskEndpoints` (`/api/user-tasks`):
  `GET /manage?taskId=&instanceId=&workflowId=&workflowKey=&businessKey=&nodeId=&nodeExternalId=&owner=&ownership=&var=&page=&pageSize=`
  and `POST /manage/search` return role-scoped pages of active work items for
  assignment managers; the POST body preserves the native selectors/paging and
  adds `variableFilter`;
  `POST /{taskId}/assign` accepts `actorId`, `expectedUpdatedAt`, and an optional
  `reason`; `POST /{taskId}/unassign` accepts `expectedUpdatedAt` and an optional
  `reason`. Unauthorized workflow managers receive 403 and stale mutations
  receive 409.
- `UserDelegationEndpoints` (`/api/user-delegations`): `GET
  /?direction=outgoing|incoming&workflowKey=&state=&page=&pageSize=` returns the
  caller's retained grants; `POST /` atomically creates one grant per supplied
  workflow key; `POST /{id}/accept`, `POST /{id}/reject`, and `POST
  /{id}/revoke` apply optimistic lifecycle changes using `expectedUpdatedAt`
  plus an optional reason. Administrative `GET /manage?delegator=&delegate=&
  workflowKey=&state=&page=&pageSize=`, `POST /manage`, and `POST
  /manage/{id}/revoke` require a configured delegation administrator role.
  `WorkflowDelegationPolicyEndpoints`
  (`/api/user-delegation-policies/{workflowKey}`) exposes authenticated
  administrator `GET`/`PUT` operations for the new-grant acceptance policy.
- `SettingsEndpoints` (`/api/engine-settings` and `/api/workflow-settings`):
  authenticated settings administrators can `GET /`, `POST /`, `PUT /{id}`, and
  `DELETE /{id}?expectedUpdatedAt=...`. Logical identifiers are fixed after create;
  updates change only the value/description, and stale update/delete requests return
  409. Workflow values preserve every valid JSON root type.
- `AiModelEndpoints` (`/api/ai-models`): settings administrators can `GET /`,
  `POST /` (201), `PUT /{id}`, and `DELETE /{id}?expectedRevision=...` the editor
  assistant's models. Requests may carry a write-only `apiKey` (blank on update keeps
  the stored key); responses never do. Stale revisions and duplicate names return 409.
  The assistant reads only ids and names through `GET /api/workflows/ai/models`.
- `BusinessCalendarEndpoints` (`/api/business-calendars`): settings administrators can
  `GET /`, `POST /` (201), `PUT /{id}`, and `DELETE /{id}?expectedUpdatedAt=...`
  business calendars, `POST /preview` a due time for an unsaved calendar, and
  `GET /time-zones` the host's IANA ids. Duplicate names, stale timestamps, and
  calendars in use return 409.
- `WebhookEndpoints` (`/api/webhook-event-types`, `/api/webhook-subscriptions`,
  `/api/webhook-deliveries`): settings administrators read the event catalog and
  capture switch; create (paused, one-time `whsec_` secret, `no-store`), list, read,
  replace, pause, resume, test (202, delivered while paused), rotate, revoke the
  previous key, and archive (202) subscriptions; and search, read, and retry or
  discard deliveries singly or in bulk (at most 1,000 per request). Revisions are
  optimistic (`409`); unusable key protection returns `503`.
- `SignalEndpoints` (`/api/signal-broadcasts`, `/api/signal-subscriptions/summary`):
  throw (`202`, or `200` replaying an `idempotencyKey`), list, read, list
  deliveries, cancel, and retry failed (`expectedUpdatedAt`) broadcasts. A throw
  states one scope: `workflowKey`, `workflowKey` with `businessKey`, `instanceId`
  alone, or `allWorkflows`; any other combination, a `businessKey` for a family
  without business keys, and an unknown instance are `400`. The summary takes
  `businessKey` (with `workflowKey`) or `instanceId` as filters. JWT users
  need `Signals.RequiredRole` (`SignalAuthorizationPolicies`), managed clients the
  `signals.throw`/`signals.read` scopes and see only their own broadcasts (others
  `404`). The summary is JWT-only. Over the recipient limit is `400`; a reused
  key with a different request, the open-broadcast limit (API throwers only), a
  finished broadcast's cancel, and a stale retry are `409`. The list takes a
  repeatable `thrownByKind` (`user`, `client`, `instance`; another value is
  `400`), and broadcasts thrown by instances carry `thrownByInstanceId`,
  `thrownByNodeId`, and `thrownByNodeName`. `SharedVariableCredentialSourceMiddleware`
  rejects bearer plus client headers. A cataloged name is checked against its
  entry: a payload that does not fit, an archived name, or, in `required` mode, a
  name without an entry is `400`, and a caller the entry does not allow is `403`
  with `code` `signal_catalog_forbidden`. Retry follows the throw rules for
  everyone; cancel skips them for the broadcast's thrower.
- `SignalCatalogEndpoints` (`/api/signal-catalog`): catalog readers
  (`SignalCatalog.Read`: `Settings.RequiredRole`, `Signals.RequiredRole`, or
  `Workflow.RequiredRole` users, and clients with `signals.read` or
  `signals.throw`) `GET /entries` (name prefix, status, paging, the mode, and the
  roles of `Signals.RequiredRole`) and `GET /entries/{name}` (`canThrow` per
  caller); settings administrators `POST /entries` (201), `PUT /entries/{name}`,
  `POST /entries/{name}/archive` and `/reactivate` (`expectedUpdatedAt`),
  `GET /entries/{name}/usage` (404 without an entry; versions newest first,
  drafts included), `POST /preview` (up to 200 problems, no lock, no write), and
  `GET /uncataloged-names` (live versions only, at most 200). Taken names, stale
  timestamps, changing an archived entry, live versions that would not fit, and
  archive blockers are `409`; archiving an archived entry or reactivating an
  active one returns it unchanged.
- `TaskDistributionEndpoints`
  (`/api/task-distribution/workflows/{workflowKey}/tasks`): `GET /` returns a
  paged family-scoped list using the same task/instance/workflow-version,
  business-key, node, owner, ownership, and repeated `var=` filters as task
  management. `POST /search` accepts the same native selectors plus advanced
  `variableFilter`; the workflow key remains in the route and credentials remain
  in `X-Client-Id` / `X-Client-Secret` headers. `includeVariables=true` adds the
  latest instance variables only
  for the bounded page; the property is otherwise omitted. `POST
  /{taskId}/assign` and `POST /{taskId}/unassign` reuse the manager request and
  acknowledgement DTOs. All four endpoints authenticate through
  `X-Client-Id` / `X-Client-Secret`, return 401 for invalid credentials, 404 for
  unknown or cross-family targets, and 409 for stale/inactive task conflicts.
- `NodeExecutionEndpoints` (`/api/node-executions`): `GET /` keeps the repeated
  query-parameter contract and `POST /search` accepts every existing execution
  selector/range plus structured sort, paging, and advanced `variableFilter`.
  Both list paths apply the immutable-version visibility predicate before exact
  count, ordering, and paging. `GET /{id}` remains the execution detail route.
- `MultiInstanceExecutionEndpoints` (`/api/multi-instance-executions`):
  `GET /{executionId}/flows` returns the current actor's selectable parent-level
  interrupt flows for an active execution; `POST /{executionId}/flows/{flowId}`
  validates roles/condition/variables, atomically cancels unfinished child items,
  and advances the parent token through the interrupting flow.
- **Advanced variable search.** The additive POST routes are
  `/api/instances/search`, `/api/instances/inbox/search`,
  `/api/user-tasks/manage/search`,
  `/api/task-distribution/workflows/{workflowKey}/tasks/search`, and
  `/api/node-executions/search`. Their endpoint-specific request DTOs preserve
  native selectors, paging/cursor behavior, `includeVariables`, and structured
  `{ field, direction }` sorting where supported. `{}` preserves the matching
  unfiltered GET defaults and every response remains `PagedResult<T>`.
  `variableFilter` uses Mongo-inspired dot notation: the first segment is the
  variable name and later segments are JSON object keys. Numeric array indexes
  are rejected; use `$contains`, `$containsAny`, `$containsAll`, or `$elemMatch`.
  The `$field` escape hatch supplies an exact `$var`, a string-array `$path`, and
  comparison operators when variable names or keys contain dots. Within
  `$elemMatch`, an element-relative `$field` omits `$var` and requires `$path`,
  so dotted keys on array elements remain addressable.
  Logical operators are `$and`, `$or`, and `$not`; comparisons are `$eq`,
  `$eqIgnoreCase`, `$ne`, `$in`, `$nin`, `$gt`, `$gte`, `$lt`, `$lte`, `$exists`,
  `$contains`, `$containsAny`, `$containsAll`, and `$elemMatch`. Ordinary fields
  and multiple operators on one field imply AND. `$eq` is typed/case-sensitive,
  `$eqIgnoreCase` is string-only, numeric ranges require JSON numbers, and
  `$elemMatch` binds its nested predicate to one array element. Missing paths do
  not satisfy comparisons (`$exists:false` is the missing-path test), while JSON
  null remains a concrete value. Unknown/mixed/executable/regex/JSONPath shapes
  return 400. Limits are 64 KiB per search body, five logical levels, 20
  comparisons, 100 membership values per operator, and 16 path segments.
  Each repository constructs `(mandatory authorization) AND (compiled variable
  filter)` before count/order/page, so a caller-controlled `$or` or `$not` cannot
  weaken actor, role, assignment, claim, delegation, workflow-family, or
  node-execution visibility. Filters are additional search predicates, not
  authorization; trusted identity must supply tenant/medical-center constraints,
  and user-task flow conditions remain action guards.
  Existing GET `var=name:value` contracts remain unchanged and are internally
  translated to the shared compiler as exact case-insensitive latest-scalar-text
  comparisons. Repeated GET filters are AND-combined, including the
  node-execution route's existing ten-filter maximum. The Blazor search pages use
  the POST contracts on every load; dashboard summary reads retain GET.
- **Instance id / workflow id search.** Both list endpoints accept optional
  integer `instanceId=` and `workflowId=` query params: exact matches on the
  instance primary key (`w."Id" = @instanceId`) and the owning definition
  (`w."WorkflowDefinitionId" = @workflowId`), both values bound as parameters. A
  null / absent value applies no filter, and they AND-combine with the other
  filters (and the inbox actor scope). `instanceId` overlaps with `GET /{id}` but
  is convenient inside the shared filter/paging UI; `workflowId` scopes the list
  to a single workflow definition version. Both are backed by existing indexes
  (the primary key and the `WorkflowDefinitionId` foreign-key index).
- **Workflow key search.** Both list endpoints accept an optional string
  `workflowKey=` query param that matches the stable, cross-version workflow key
  (`workflow_definitions.WorkflowKey`, stamped from the editor JSON model `id`).
  It is compiled to a correlated `EXISTS` joining each instance to its definition
  (`d."Id" = w."WorkflowDefinitionId" AND d."WorkflowKey" = @workflowKey`, value
  bound as a parameter). Unlike `workflowId` (a single version's row id), the key
  is the same on every version, so `workflowKey` returns instances across ALL
  versions of a workflow. A null / absent value applies no filter, and it
  AND-combines with the other filters (and the inbox actor scope). The key is
  stored as-is from the JSON `id` on every save and is not validated for
  uniqueness, so if two definitions share a JSON `id` the search spans both. A
  `WorkflowKey` index on `workflow_definitions` backs the lookup.
- **Current-node id search.** Both list endpoints accept an optional integer
  `nodeId=` query param. The instance list matches the projected execution-token
  `NodeId`; the inbox matches the active user-task `NodeId`. A null / absent value
  applies no filter. It AND-combines with `status` / `nodeExternalId` / `var`
  (and the inbox actor scope). Because the node id is version-scoped, it is most
  meaningful combined with a specific workflow. Token/task node indexes back the
  lookup.
- **Current-node externalId search.** Both list endpoints accept an optional
  `nodeExternalId=` query param, an exact, case-insensitive match on the execution
  token (instance list) or active user task (inbox). Empty/whitespace input applies
  no filter. It AND-combines with `status` / `var` (and the inbox actor scope).
  Because externalId is a version-stable integration key it survives definition
  re-versioning (unlike the integer node id). Token/task external-id indexes back
  the lookup.
- `WorkflowDomainException` maps to problem responses for invalid operations
  (unpublished workflow, missing variable, bad claim, unavailable flow,
  gateway with no matching/default flow, etc.).
- A request that cannot be bound returns its status with `{"error": ...}` in every
  environment: `RouteHandlerOptions.ThrowOnBadRequest` is on, the error-mapping
  middleware catches `BadHttpRequestException`, and `JsonReadError` words a
  JSON failure with its cause and path, naming no .NET type.
- That one error-mapping middleware in `Program.cs` sits inside
  `UseSerilogRequestLogging()`, so the request log records the status each mapped
  exception returns: a mapped `4xx` at Information after the mapping's warning, and
  `503` at Error. Only an exception nothing maps reaches the request log, which logs
  it as a `500` error. Map a new exception type in that middleware, never outside
  the request log.
- The one database error that middleware maps is PostgreSQL refusing a null
  character (U+0000): SQLSTATE `22021` naming the byte `0x00` (a text value) or
  `22P05` (a `jsonb` value), found anywhere in the exception chain by
  `PostgresNullCharacter.FindSqlState`. It answers `400` with the fixed
  `PostgresNullCharacter.Message` and a warning naming only the SQLSTATE; never
  log that exception, because a `22P05` context line quotes the JSON. Stored data
  cannot hold the character, so it comes from the request or from a synchronous
  script or service response, and the failed transaction has rolled back. Every
  other database error stays an unmapped `500`. Workers keep their own retries and
  incidents.

### Blazor UI pages

- `/workflows` (`Workflows.razor`) - list definitions, create workflows, import
  editor JSON, open an exact version for editing, and download the portable AI
  skill through the shared `AiSkillDownload` component, which the editor's
  `WorkflowAiPanel` also renders.
- `/workflows/new` and `/workflows/{id}/edit` (`WorkflowEditor.razor`) - host the
  canonical editor inline in the available workspace. API saves create unpublished versions
  through the existing typed client; saved-version keys are read-only. JSON uses
  bounded streaming interop (2 MiB for hosted saves), while the server owns
  authentication. Unsaved-state guards include pending JavaScript modal drafts.
- `/workflows/{id}/start` (`StartInstance.razor`) - pick a start event (a `callOnly` start is hidden), fill its
  variables with typed controls, and launch an instance.
- `/instances` (`Instances.razor`) - list instances, filterable by status, by
  instance id, workflow id, workflow key, node id, node external id, and an
  advanced JSON `variableFilter`. It always calls `POST /api/instances/search`;
  a reusable sort toolbar emits up to three structured sort clauses, instance
  cursors are preserved, and an optional result column expands returned variables.
- `/activity` (`NodeActivity.razor`) - read-only, role-authorized search across
  node executions, with lifecycle status tabs, advanced context/node/actor/flow/
  variable/time filters, exact totals, up to three sort clauses, and stable
  paging. Global reader role names are never hard-coded in the UI; the API is
  authoritative.
- `/node-executions/{id}` (`NodeExecutionDetail.razor`) - read-only execution
  detail with immutable role and node snapshots, task/MI/result/failure context,
  flow and branch correlations, a visible cutover-seed warning, and only
  execution-attributed variable writes. It links to the related instance and
  user task when applicable.
- `/inbox` (`Inbox.razor`) - actor-scoped inbox, with the same instance id,
  workflow id, workflow key, node id, node external id, due status, priority
  range, and advanced JSON variable filters. It always calls the actor-scoped
  POST search route; its sort toolbar exposes the eight inbox sort fields, a
  **Due** column (`TaskDueDate`) shows the due time, the API's overdue or
  due-soon badge, and the priority, returned variables are optionally
  expandable, and delegated rows show an `Acting for ...` badge. Overview's My
  work list, task detail, and `/task-management` show the same due values.
- `/delegations` (`MyDelegations.razor`) - self-service outgoing/incoming grant
  lists, finite-window batch creation by workflow key, acceptance/rejection, and
  withdrawal/revocation with optimistic concurrency.
- `/task-management` (`TaskManagement.razor`) - workflow-role-scoped manager
  view using the POST search route and advanced JSON variable filters, plus
  assigning, reassigning, or unassigning an item with optimistic concurrency and
  an optional audit reason.
- `/task-distribution` (`TaskDistribution.razor`) - Development-environment-only,
  read-only tester for the credential-authenticated workflow-family POST search.
  Its Developer navigation entry is hidden outside Development and direct
  navigation then redirects to the UI home page.
  Workflow key and client credentials remain component state; the client secret
  is sent only in `X-Client-Secret`, never in URLs or browser persistence. It can
  request and expand returned variable values.
- `/delegation-management` (`DelegationManagement.razor`) - administrator
  search, cross-user grant creation/revocation, and per-workflow acceptance
  policy management.
- `/ai-models` (`AiModels.razor`) - settings-administrator list, creation, editing
  and deletion of the editor assistant's AI models with per-model revision
  concurrency. The key input is write-only: never prefilled, cleared after save,
  cancel, identity change and disposal. The editor's `WorkflowAiPanel` offers these
  models by name and has no key field.
- `/business-calendars` (`BusinessCalendars.razor`) - settings-administrator list,
  creation, editing, preview, and deletion of business calendars, with one text line
  of working periods per weekday and holiday rows; `BusinessCalendarText` parses and
  summarizes them. The preview start (`datetime-local`) and the holiday dates
  (`date`) are uncontrolled: each renders a value only when the form loads, under a
  new `@key`, and keeps the text its `@onchange` reports, parsed by
  `Components/Shared/DateTimeLocalText` and `BusinessCalendarText`. `@bind` to a
  nullable date would clear the whole field when a typed leading zero briefly
  empties the value.
- `/webhooks` (`Webhooks.razor`) and `/webhooks/deliveries/{id}`
  (`WebhookDeliveryDetail.razor`) - settings-administrator webhook subscriptions,
  one-time secret panel, test events, rotation, pause/resume, archive, and delivery
  recovery; `WebhookFormatting` owns the pure presentation rules, including when the
  form notes that a signal broadcast to all workflows matches only a subscription
  without a family. Secrets live only
  in transient component state and are cleared on dismissal, identity change,
  permission loss, and disposal.
- `/signals` (`Signals.razor`) - `Signals.RequiredRole` page that reviews and
  throws a signal (one idempotency key per reviewed draft) to one workflow
  family, optionally narrowed by a business key, to all workflows, or to one
  instance. A business-key or instance scope is counted through the filtered
  summary (a request counter drops a late reply), any scope edit ends the
  review, and only the reviewed scope's fields are sent. The page follows the open
  broadcast with a three-second poll while it is delivering, pages deliveries,
  and offers cancel and retry failed; `?broadcastId=` opens one. **Recent
  broadcasts** has a **Thrown by** filter (**People and API clients**, the
  default, **Workflows**, **Everyone**; `SignalFormatting.ThrownByChoices`) that
  goes through the same guard and request counter as the other reloads, and a
  broadcast thrown by an instance shows `Instance #42 · <event name>` linked to
  the instance (`SignalFormatting.ThrowerLabel`). An optional **Expires after**
  amount and unit (`signal-expiry-amount`, `signal-expiry-unit`) becomes the
  `expiresAfter` ISO text through `SignalFormatting.TryBuildExpiry`, which checks
  `SignalExpiryRules` before any request; an edit of either ends the review. The
  amount box is uncontrolled and reports through `typedinput`/`typedcommit`: a
  number box reports text it cannot read (`5-`, `10e`) as empty with `badInput`,
  which `SignalFormatting.ReadExpiryAmount` keeps as `UnreadableExpiryAmount`,
  refused like any other bad amount, never read as no expiry. The
  page injects `TimeProvider` and passes its time to `SignalBroadcastSummary`
  (display-only) for the **Expiry** row's passed-expiry note, and
  `SignalFormatting.CanRetry(broadcast, now)` hides **Retry failed** past the
  expiry with `RetryHiddenReason`; the API's `409` remains the rule. Display-only
  children under `Components/Shared/Signals/` with the pure `SignalFormatting`;
  every call goes through an identity epoch guard, and `401`/`403` or an identity
  change clears all signal data. The exception is a `403` whose `code` is
  `signal_catalog_forbidden` on throw, cancel, or retry: it is shown as that
  request's refusal, then the broadcast list is read once, and only a refusal of
  that read clears the page. The page reads one page of 200 active catalog
  entries for the name datalist and looks up any other typed name; a catalog read
  that fails only hides the display-only `SignalCatalogPanel` (description,
  fields, `canThrow` text, **Insert payload template** into an empty payload box)
  and the review's **Catalog** row.
- `/signal-catalog` (`SignalCatalog.razor`) - settings-administrator list,
  creation, editing, archive, and reactivation of signal catalog entries, after
  **Signals** in the **Manage** group. `SignalCatalogForm` checks the form with
  `SignalCatalogEntryRules` before any request; **Review changes** calls the
  preview, and **Save** is offered only after a clean review of the form's current
  fingerprint, so any edit ends the review; a stale `409` keeps the form and offers
  **Reload latest**. `SignalCatalogFormatting` owns the two warnings (roles with
  clients allowed; no role in `Signals.RequiredRole`), the archive panel's five
  usage counts (**Archive** only when all are zero, after a confirmation), and the
  mode text. **Names in use without an entry** reads `uncataloged-names` and
  offers **Create entry**. An `identityVersion` guard drops late replies, and
  catalog text is rendered through Razor's encoding only.
- `/instances/{id}` (`InstanceDetailRoute.razor`, which keys `InstanceDetail.razor`
  by instance id, so a link between a parent and a child gets fresh state) - claim/unclaim, take available
  sequence flows, take authorized parent-level multi-instance interrupt actions,
  view variables and history (including task-assignment/reactivation audit
  details), and, for authorized administrators, preview and confirm safe
  completed/cancelled instance reactivation. Its read-only **Diagram** marks a
  running instance's active positions or a finished instance's final positions
  (from its last run, after a reactivation). **Show recorded history** adds
  reached nodes and flow counts from all retained runs of the current exact
  version, with coverage notices for missing or uncertain evidence. The summary
  uses instance-detail access; execution records and links retain node-activity
  authorization. Selecting a node keeps current-position links separate from
  recorded executions, paged 50 at a time through the role-scoped search with
  an exact version filter. An async-after wait links the completed visit it
  follows. A selected link event lists its partners, paired through
  `LinkEventRules`, as buttons that select them. **Waiting for signals** lists
  `signalSubscriptions` (waits only), a boundary's row naming its host and
  whether it interrupts, and `signalReceived` and `signalThrown` history rows
  link their broadcast on `/signals`; a selected throw or end event shows its
  scope in words (`SignalFormatting.ThrowScopeLabel`). Identity changes clear the previous instance and its related data
  before reloading; history resets off and stale responses cannot restore it.

Display sections live in shared child components so pages keep their own
coordination. The instance detail sections are under
`Components/Shared/InstanceDetails/` (namespace
`Flowbit.Ui.Components.Shared.InstanceDetails`) with the pure
`InstanceDetailFormatting` helper; `InstanceCallActivities` and its pure
`CallActivityFormatting` show parent and root links and paged calls. The Workflows
page confirms set-default and deleting a default through the display-only
`Components/Shared/WorkflowCallersDialog.razor`. The `/administrative-actions` page renders
its batch audit, item results, and recent-batch history through
`Components/Shared/AdministrativeBatches/` (`AdministrativeBatchAudit`,
`AdministrativeBatchItems`, and `AdministrativeBatchHistory`; the history child
reports a clicked batch through a typed `EventCallback<long> OnOpenBatch`, and
`AdministrativeBatchFormatting` owns the shared pure presentation rules). These
children are display-only: they inject no API client, identity, timers, or
request lifecycle, never sort or mutate the supplied DTOs, and never initiate
mutations. The page keeps fetching, filters, pagination, population selection,
input validation, mutation handlers, identity checks, the three-second poll,
and disposal. Its timer dispatches both the guarded refresh and a render of
the current state (including permission loss); it never renders after disposal.
`Components/Shared/InstanceDiagram.razor` is the exception that owns a
lifecycle: it mounts, updates, and disposes the editor's read-only viewer and
injects only `IJSRuntime`. A failed mount, load, or marker update is shown once
and retried only after the instance changes, so it never re-renders in a loop. The pure `InstanceDiagramOverlay` derives its markers
from `InstanceDetailDto`, and `ExecutionPositionText` holds the position wording
shared with `ExecutionPositionList`. Instance detail keeps the selection, the
node-execution lookup, polling, and identity checks.

Typed start and action inputs render through `Components/Shared/VariableInputField.razor`
on the start page, task detail, instance-detail actions and interrupts, and the
instance administrative panel. It injects nothing and stores, through the page's
own `ValueChanged`, exactly the text `StartVariableInputParser` already accepts, so
payload code is unchanged; every one of those forms parses with that parser. The
pure `VariableInputConversion` chooses the control, formats options, composes
date-times with the browser's offset (`Z` for zero), and owns the internal
`Invalid` sentinel that the parser refuses explicitly. Number, date, and
date-time pickers use the custom `typedinput` event: `wwwroot/typed-inputs.js`,
loaded right after `blazor.web.js`, registers it, and its args carry the browser's
`badInput`, offset, time zone, and skipped-time flag synchronously with the
`input` event, so no click can overtake a pending value. A second event,
`typedcommit`, carries the same args on `focusout`: a date or date-time started
from empty and left partly filled raises no `input` event in Chromium. The script
also blurs a focused `data-typed-input` number box on wheel so the wheel cannot
step its value. The `[EventHandler]` attributes must stay on a class named
`EventHandlers`, the only name the Razor compiler scans. Pickers are uncontrolled
(`@key` generation) and are rewritten only after an outside value change.

Flowbit.Ui renders on the server, so `ToLocalTime()`, `LocalDateTime`,
`DateTimeKind.Local`, and `DateTimeOffset.Now` mean the UI server's zone and
must not be used for anything a user sees or types. Every time goes through
`Components/Shared/BrowserTimeZone`. `Routes` asks the browser once per circuit,
after its first interactive render, through `flowbit.timeZone` (defined by
`typed-inputs.js`), and the scoped `BrowserTimeZoneProvider` cascades the result
as a root-level `CascadingValueSource`, re-rendering every subscriber. Prerender,
a missing answer, and a zone `TimeZoneInfo` cannot find all fall back to UTC,
and `Format` then ends each time with `UTC`.
Markup shows times with `LocalTime` (a `<time>` whose tooltip keeps the exact
instant); text built in code declares
`[CascadingParameter] private BrowserTimeZone TimeZone { get; set; } = BrowserTimeZone.Pending;`
and calls `TimeZone.Format`. A page `datetime-local` names its zone in its label
or with `TimeZoneNote` and is read with `TryReadInput`, which refuses a skipped
local time and gives a repeated one its first occurrence, as `typed-inputs.js`
does, and returns a UTC instant. Delegation windows are the deliberate
exception: they stay in UTC, say so, and are read with `DateTimeLocalText.Parse`.

Every page `datetime-local` (the delegation windows, Activity's time filters, the
Webhooks delivery filters, and the Shared-variable clients expiry) is
uncontrolled, like the typed pickers above. It renders a value only when that
value changes from outside, under a new `@key`, and keeps the text its
`@onchange` reports, parsed by `Components/Shared/DateTimeLocalText`. `@bind` to
`DateTime?` would clear the whole field when a typed leading zero briefly empties
the value, and a minute `@bind:format` rejects the seconds Blazor appends, so
every entry would revert.

The UI talks to the API through `WorkflowApiClient` (a typed `HttpClient`). Its
legacy GET methods remain for dashboard/compatibility reads; all five interactive
search surfaces use endpoint-specific POST request DTOs and the shared
advanced-filter JSON editor performs syntax validation only. Instances, My Work,
and Task Distribution can display returned variables; Task Assignments and
Activity only filter by them. API authorization and semantic validation remain
authoritative.

For isolated local setup in PowerShell or Bash, follow the canonical
[getting-started guide](docs/getting-started.md). It explicitly configures the
database, API, UI development identity, and Worker. The root `compose.yaml`
starts all four services with `docker compose up --build -d --wait`; no host
.NET SDK is needed. PostgreSQL health gates API startup, and the API's
Development-only OpenAPI check gates UI/Worker startup after migrations.
All published ports bind to loopback; API/UI explicitly select DevelopmentToken
and the UI retains its shared development identity. UI health probes use
anonymous `/health/live` plus the Blazor framework asset, independent of auth mode.
The optional `compose.local.yaml` override selects Local username/password login
on API/UI, adds the UI's localhost HTTPS port (15153), and overrides host-specific
Data Protection paths with the container user's writable home. The mounted
development certificate encrypts those container-local keys. It reuses the
database and Worker; `.env` can select both files through `COMPOSE_FILE`. See
[Local Compose login](docs/local-authentication.md#docker-compose-with-password-login).
The alternative `compose.local-http.yaml` override publishes only the UI on all
host IPv4 addresses over plain HTTP. `Authentication:AllowDevelopmentHttp` is
valid only for Local mode in Development. It disables HTTPS redirection and
uses a separate HttpOnly cookie name without the `__Host-` prefix, so HTTP
requests can carry the session cookie. See [Local network access](docs/local-authentication.md#password-login-over-http-on-a-local-network).
Application Dockerfiles use the repository root as build context.
The guide also retains a host .NET setup alternative. See
[Docker deployment guidance](docs/deployment.md#local-docker-compose-stack)
for optional `.env` settings, persistent volume behavior, and deployment limits.

For local instance throughput tests, use DevelopmentToken in Development and
override Serilog to Warning so console/file I/O does not dominate the result.
Development startup applies migrations; use an isolated load-test database.
The `LoadTest` environment does not permit the development signing mode:

```powershell
dotnet run --no-launch-profile --project .\src\Flowbit.Api\Flowbit.Api.csproj -- --environment Development --Authentication:Mode DevelopmentToken --Serilog:MinimumLevel:Default Warning --urls http://localhost:5017
dotnet run --project .\tools\InstanceLoadTest\InstanceLoadTest.csproj -- --count 1000 --concurrency 32
dotnet run --project .\tools\InstanceLoadTest\InstanceLoadTest.csproj -- --count 200000 --concurrency 32
# For an already-started cardinality multi-instance task whose normal outcome is flow 201:
dotnet run --project .\tools\InstanceLoadTest\InstanceLoadTest.csproj -- --multi-instance-id 42 --flow-id 201 --concurrency 64
```

Use the first run as warm-up; short cold runs include JIT, connection-pool, and
database-cache startup costs and are not representative.

To measure complete business processes rather than starts, `tools/LifecycleLoadTest`
runs the purchase-request showcase from submission to order with one actor per
role and, beside it, timer, signal, and REST service-task cases from the example
catalog (`--timer-users`, `--signal-users`, `--rest-users`). It reports completed
cases per second, per-operation latency, how late timers and signals arrived, and,
with `--database`, storage growth, lock waits, and how long Worker jobs waited.
It also covers what a small test database lacks: an in-process stub for REST calls
and signed webhook deliveries (`--stub`, `--webhooks`), several APIs (`--api a,b`
rotates requests), open work (`--park-at`), read probes (`--probe`), months of
history (`sql/copy-history.sql`, checked with `--check-copies`), and one large signal
broadcast (`--broadcast`, with processor use per process and statements per
delivery). Its
[README](Flowbit/tools/LifecycleLoadTest/README.md) has the PowerShell and Bash
steps; the recorded results and the daily-volume estimate are in
[capacity planning](docs/deployment.md#capacity-planning). The tool finds the nodes
and flows of the eight examples it runs (`--setup` lists them) by external id, so
keep those ids when editing those examples. `copy-history.sql` classifies every id
column of the tables it copies and stops on one it does not know, so a migration
that adds an id column to an instance-owned table must also classify it there. Run
the Worker with `--Logging:LogLevel:Default Warning`: it logs through Microsoft
logging, so Serilog overrides do not quiet it, and it otherwise prints every SQL
command.

The API listens on `http://localhost:5017` and the UI on
`http://localhost:5152` by default. In development, the API applies EF
migrations automatically. Migrations seed missing safe engine defaults and the
documented non-secret message-example settings without overwriting existing
values. They do not import example definitions automatically; import them through
the UI or API. `Authentication.UserIdentityClaim` and secrets are intentionally
not seeded.

---

## Data model

The workflow is a plain JSON object. See the [example catalog](examples/README.md)
for current editor-loadable definitions.

```jsonc
{
  "id": "example-purchase-approval",
  "name": "Purchase Request Approval",
  "initialEventId": 1,           // id of the default start event (nullable)
  "variables": [ /* Variable[] */ ], // process-level declarations (see Process variables)
  "lanes": [ /* Lane[] */ ],
  "flowNodes": [ /* FlowNode[] */ ],
  "sequenceFlows": [ /* SequenceFlow[] */ ]
}
```

### Lane
A visual container (swimlane) with position and size. Flow nodes whose center
falls inside a lane are assigned to it (`flowNode.laneId`).

```jsonc
{
  "id": 1,
  "name": "Submission",
  "externalId": "LANE_SUBMISSION", // optional free-form integration key (nullable)
  "x": 29, "y": 95,            // top-left position on canvas
  "w": 1082, "h": 172          // width / height (min 220 x 150)
}
```

### FlowNode
A node in the workflow. `type` is one of `startEvent`, `userTask`, `task`,
`serviceTask`, `scriptTask`, `callActivity`, `exclusiveGateway`, `endEvent`, `errorEndEvent`,
`errorBoundaryEvent`, `conditionalBoundaryEvent`, `intermediateMessageCatchEvent`,
`intermediateConditionalCatchEvent`, `intermediateLinkThrowEvent`,
`intermediateLinkCatchEvent`, `intermediateSignalCatchEvent`, `signalBoundaryEvent`,
`intermediateSignalThrowEvent`, `signalEndEvent`, `messageStartEvent`, or
`signalStartEvent`.

```jsonc
{
  "id": 1,
  "name": "Request Submitted",
  "externalId": "TASK_SUBMIT", // optional free-form integration key (nullable)
  "attributes": [              // ordered, non-secret client metadata
    { "key": "form", "value": "purchase-request" }
  ],
  "type": "startEvent",        // includes intermediateConditionalCatchEvent; see node-type sections below
  "laneId": 1,                 // owning lane id, or null
  "x": 69, "y": 155,           // top-left position on canvas
  "roles": [ "Requester" ],    // free-text candidate roles (userTask / user-initiated startEvent)
  "requiresClaim": false,      // if true, one user must claim before acting (userTask only)
  "claimMode": "fresh",        // userTask + requiresClaim: fresh | previous | fromNode (claim inheritance)
  "inheritClaimFromNodeId": null, // fromNode mode only: user-task node whose claimant is reused
  "requiresAssignment": false, // if true, hide until explicitly/automatically assigned (normal userTask only)
  "assignmentMode": "fresh",   // requiresAssignment: fresh | previous | fromNode
  "inheritAssignmentFromNodeId": null, // assignment fromNode mode only
  "assignee": null,            // normal userTask only: optional NCalc username expression
  "dueDate": null,             // userTask only, e.g. "P2D": fixed duration/offset date-time or NCalc giving one as text
  "dueDateCalendar": null,     // userTask only: business calendar whose working time a dueDate duration counts
  "priority": null,            // userTask only, e.g. "50": NCalc giving a whole number; higher = more urgent
  "variables": [ /* Variable[] */ ], // startEvent / messageStartEvent (data to start) / userTask
  "service": { /* ServiceTaskConfig */ }, // serviceTask only (REST call config)
  "scriptFormat": "ncalc",     // scriptTask only: ncalc | javascript
  "assignments": [ /* Assignment[] */ ], // scriptTask + scriptFormat "ncalc" only (see Assignment)
  "script": null,              // scriptTask + scriptFormat "javascript" only (see below)
  "attachedToRef": null,       // boundary events only: attached host node id
  "cancelActivity": true,      // timer/conditional/signal boundary only; omitted means true
  "errorVariable": null,       // errorBoundaryEvent only, optional: captures the failure reason
  "errorMatch": null,          // errorBoundaryEvent on a REST host only: { httpStatusCodes, httpStatusRanges }; null = catch-all
  "callActivity": { /* CallActivityConfig */ }, // callActivity only (see CallActivityConfig)
  "callOnly": false,           // startEvent selected by initialEventId only; omitted when false
  "message": { /* MessageCatchConfig */ }, // intermediateMessageCatchEvent only (see MessageCatchConfig)
  "conditional": { /* ConditionalDefinition */ }, // conditional catch/boundary only
  "signal": { /* SignalDefinition */ } // the four signal events only (see SignalDefinition)
}
```

### ConditionalDefinition

Configuration for an `intermediateConditionalCatchEvent` or
`conditionalBoundaryEvent`. A missing delivery mode means `atomic`; the editor
serializes the field only for `durableAsync`.

```jsonc
{
  "condition": "approved == true", // required NCalc over declared stored variables
  "deliveryMode": "durableAsync"   // optional: atomic | durableAsync
}
```

An intermediate catch requires at least one incoming flow; a conditional
boundary requires no incoming flow plus `attachedToRef`. Both require exactly
one unconditional outgoing flow. The condition must reference 1-64 declared stored
instance variables and cannot depend on `sys.*`, `config.*`, `setting.*`, `mi.*`,
`gateway.*`, `FlowInfo`, or gateway/multi-instance functions, because only
stored-variable writes can wake it. Write bracketed names without inner spaces
and built-ins in NCalc's spelling: saving rejects `[ approved ]` and `If(...)`.

### SignalDefinition

Configuration for an `intermediateSignalCatchEvent` or a `signalBoundaryEvent`
(`SignalEventModel`).

```jsonc
{
  "name": "claims.policy-changed", // required literal: 1-100 lowercase letters, digits, '.', '_', '-'
  "outputMappings": [              // optional, at most 100; paths read the broadcast's payload
    { "variable": "policyVersion", "path": "version", "dataType": "number", "isArray": false, "required": true }
  ]
}
```

The name is not a template, is not trimmed, and is compared exactly; uppercase is
rejected on save and on throw. Mappings use the typed message-mapping shape with
required `dataType` and `isArray`, write instance variables only, and cannot read
a shared alias in a default or validation. The catch has at least one incoming
flow and one unconditional outgoing flow, and may host timer, conditional, and
signal boundaries. A signal boundary has no incoming flow and one unconditional
outgoing flow, `attachedToRef`, and optional `cancelActivity` (missing means
interrupting). Two signal boundaries on one host cannot share a name, and a
boundary on a signal catch cannot use the catch's name.

An `intermediateSignalThrowEvent` or a `signalEndEvent` names the signal it
throws, a required `scope`, and an optional `payload`, and leaves
`outputMappings` missing or empty; `scope` and `payload` are rejected on a catch
or boundary:

```jsonc
{
  "name": "orders.cancelled",
  "scope": { "kind": "thisInstance" }, // thisInstance | thisWorkflow | workflow | businessKey | ownBusinessKey | allWorkflows
  "payload": [                         // optional, at most 100 entries
    { "name": "reason", "variable": "cancelReason", "required": true },
    { "name": "orderInstance", "source": "instanceId" } // or "businessKey"
  ]
}
```

`workflowKey` is required for `workflow`, `businessKey`, and `ownBusinessKey`,
and `businessKeyVariable` (a declared single `string`, not a shared alias) for
`businessKey`; every other member is rejected, and the scope and payload-entry
models reject unknown members. `ownBusinessKey` and a `businessKey` source need
entry events with `businessKey`, and `thisInstance` needs a catch or boundary of
the same name. Payload names match `^[A-Za-z_][A-Za-z0-9_-]{0,99}$` and are
unique ignoring case; each entry has exactly one of `variable` (a declared or
produced variable, not a shared alias, copied whole) and `source`. A throw has at
least one incoming and one unconditional outgoing flow; a signal end event follows
the end-event rules. Neither takes other settings or boundaries.

### Assignment
An ordered variable write performed by a `scriptTask` node during its pass-through
hop when `scriptFormat` is `"ncalc"` (the default). Each `expression` is NCalc,
evaluated against the current instance variables overlaid with `sys.*` / `config.*`
context (use `[sys.user]` bracket syntax for dotted context names); the typed
result is coerced to the target variable's declared `dataType` and persisted.
Assignments run in list order against a running overlay, so a later one can
reference an earlier one's write in the same list.

```jsonc
{
  "variable": "total",         // must reference a declared process variable name
  "expression": "amount * 1.1" // NCalc expression; parse-checked at author time
}
```

### Script (JavaScript scriptFormat)
When `scriptFormat` is `"javascript"`, `flowNode.script` is a JavaScript body run
by [Jint](https://github.com/sebastienros/jint) in a sandboxed `Engine` (no CLR
access) with a single bound `execution` host object:

```jsonc
{
  "scriptFormat": "javascript",
  "script": "var orderAmount = execution.getVariable('orderAmount');\nvar tax = orderAmount * 0.15;\nvar total = orderAmount + tax;\nexecution.setVariable('tax', tax);\nexecution.setVariable('total', total);"
}
```

- `execution.getVariable(name)` - reads a stored instance variable or `sys.*`/
  `config.*` context value (same map as NCalc assignments), marshalled to a native
  JS value (number/string/boolean/array/object/null). A nullable process variable
  initialized to JSON `null` returns JavaScript `null`.
- `execution.setVariable(name, value)` - writes a **declared process variable**
  (`model.variables`); the JS value is marshalled back to JSON and coerced to the
  target's declared `dataType`/`isArray`, exactly like an NCalc assignment. An
  undeclared target throws (rolls back the transition). A null write is accepted
  only when the target declares `nullable: true`.
- `execution.getVariables()` - a snapshot object of all currently visible
  variables (property access, e.g. `vars.amount`).
- `execution.hasVariable(name)` - existence check. It returns `true` for a
  persisted nullable variable whose current value is JSON `null`.
- `execution.getFlowInfo(flowId)` - returns the read-only instance-lifetime flow
  summary described above; for example,
  `execution.getFlowInfo(201).actions.last.userRoles`.
- A script reads its own writes within the same execution (an in-memory overlay),
  so `execution.getVariable('tax')` after `setVariable('tax', ...)` sees the new
  value even before it is persisted.

`assignments` and `script` are mutually exclusive per `scriptFormat`; the editor
and `ValidateDefinition` both enforce that only the active mode's field is
populated.

Node kinds and their outgoing-flow rules:

- **`startEvent`**: workflow entry; circle on canvas. Carries start `variables`
  and exactly one unconditional outgoing flow, consumed automatically on start.
- **`userTask`**: human step; rounded rectangle with user-task marker. Has
  `roles`, optional `requiresClaim`, and one or more outgoing flows (each a named
  user choice). Taking a flow is the "action".
- **`task`**: automatic pass-through; rounded rectangle with AUTO marker. Exactly
  one unconditional outgoing flow, followed on entry with no user action.
- **`serviceTask`**: automatic REST call; rounded rectangle with SVC marker.
  Carries a `service` config (method, URL, headers, JSON body, timeout, output
  mappings) and exactly one unconditional outgoing flow. On entry the engine
  calls the endpoint, writes response fields into instance variables, then
  follows the flow. No user action.
- **`scriptTask`**: automatic variable mutation; rounded rectangle with SCRIPT
  marker. Carries `scriptFormat` plus either `assignments` (ncalc) or `script`
  (javascript, run by Jint) and exactly one unconditional outgoing flow. On entry
  the engine runs the active mode, coerces each write to the target process
  variable's `dataType`, persists it (append-only; last write wins), then follows
  the flow. No user action. Each target variable's `validation` rule is
  re-checked after the writes; a failure rolls back the transition. The first
  automatic node type that carries authored data (`assignments`/`script`), so
  `ApplyNodeInvariants` has a dedicated case that preserves them.
- **`exclusiveGateway`**: routing node; diamond on canvas. It may have several
  incoming paths and requires two or more outgoing flows: every non-default flow
  has a `condition` and unique positive `conditionPriority`, plus exactly one
  `isDefault` fallback. The engine evaluates lower priorities first. This is a
  merge-then-split XOR; a pure one-outgoing merge is intentionally unsupported.
  No user interaction.
- **`endEvent`**: terminal; thick-ring circle. Requires at least one incoming
  flow and has no outgoing flows.
- **`errorEndEvent`**: terminal throwing event; thick-ring circle with a filled
  error glyph. Requires at least one incoming flow and no outgoing flows. It has
  a required stable `errorCode` and optional `errorDescription`; entering it
  ends the instance with `Faulted` (vs `Completed` for a plain `endEvent`) and
  snapshots the resolved fault metadata for API projections. Typically reached
  via an `errorBoundaryEvent`'s error path, directly or through a handler task.
- **`callActivity`**: a resting call of another workflow family; a rounded
  rectangle with a thick border and call marker. Carries `callActivity`
  (`workflowKey`, omitted default `versionBinding`, typed `inputMappings` and
  `outputMappings`), and exactly one unconditional outgoing flow. A running Worker
  creates the child and delivers its result. It takes one catch-all
  `errorBoundaryEvent`, and no async, job, multi-instance, timer, or conditional
  settings. A start's optional `callOnly` limits the default plain start to calls.
- **`errorBoundaryEvent`**: an error catch attached to a `serviceTask`,
  `scriptTask`, or `callActivity` (`attachedToRef`); a small double-ring circle with an outlined
  catching error glyph drawn on the host's border. When the host fails at runtime (HTTP non-2xx/timeout/network,
  or a script/assignment/validation error) the token routes out the boundary's
  single outgoing **error** flow instead of failing the transition, with an
  optional `errorVariable` capturing the failure reason. With no boundary
  attached, a failure fails the transition (rollback + 400). A boundary is
  pass-through (auto-advances its single unconditional error flow) and may have
  no incoming flows. A script host has at most one; a REST service host has up
  to eight, selected by HTTP status through `errorMatch`, with at most one
  catch-all.
- **`intermediateMessageCatchEvent`**: a resting node (like a `userTask`) that
  waits for an external system to deliver a message via
  `POST /api/instances/{id}/message`; a thin double-ring circle with an envelope
  glyph on canvas. Carries a `message` config (clientId, clientSecret, headerName,
  headerValue, headerValidation, outputMappings) and exactly one unconditional
  outgoing flow. The instance rests on it until a matching message is delivered;
  the caller authenticates against the templated client credentials + required
  header, the payload is mapped into instance variables through atomic typed
  `outputMappings`, and the engine advances down the flow. No user
  action. Correlation is by instance id only (no cross-instance signal/message
  matching). Timer boundaries can provide interrupting timeout or reminder paths.
- **`intermediateConditionalCatchEvent`**: a resting conditional event; a thin
  double-ring circle with the BPMN conditional/document glyph. Carries a required
  `conditional.condition` over declared persisted instance variables and optional
  `conditional.deliveryMode`. It evaluates on entry and after dependency-changing
  variable batches, then follows exactly one unconditional outgoing flow.
  `atomic` (the omitted default) advances in the writer transaction;
  `durableAsync` latches a PostgreSQL job in that transaction and lets a worker
  advance later without re-evaluating the latched truth.
- **`conditionalBoundaryEvent`**: a conditional event attached to a durable host;
  a solid ring is interrupting and a dashed ring is non-interrupting. It uses the
  same conditional expression and delivery modes as the intermediate catch.
  Interrupting capture cancels the host immediately; non-interrupting capture
  creates a concurrent sibling and rearms only after the expression becomes
  false. It has no incoming flow and one fixed unconditional continuation.
- **`intermediateLinkThrowEvent`** / **`intermediateLinkCatchEvent`**: a "go to"
  pair inside one definition; event circles with an intermediate inner ring and a
  filled (throw) or outlined (catch) arrow. A throw has incoming flows and no
  outgoing flow; a token entering it continues at the catch with the same `name`.
  A catch has no incoming flow and one unconditional outgoing flow, drawn dashed.
  Both are pass-through and carry only the common node properties.
- **`intermediateSignalCatchEvent`**: a resting node that waits for a broadcast
  signal with its `signal.name`; an intermediate event circle with an outlined
  triangle. A throw through `POST /api/signal-broadcasts` reaches the waits that
  exist when it is thrown; a Worker job then maps the payload through
  `signal.outputMappings`, lets conditional events observe the values, and
  advances down its one unconditional outgoing flow (solid, because the node
  rests) as the fixed actor `signal`. A payload that fails a mapping leaves the
  wait in place. Timer, conditional, and signal boundaries may attach.
- **`signalBoundaryEvent`**: a signal event attached to a durable host (not a call
  activity or any multi-instance body); an outlined triangle in a boundary
  circle, whose ring is solid when interrupting and dashed when non-interrupting.
  The host subscribes on entry and every host exit cancels the subscription. An
  interrupting delivery cancels the host's work and continues on the boundary's
  one unconditional flow with the mapped values (`interrupted`); a
  non-interrupting one adds a sibling branch each time and keeps listening
  (`branched`), bounded by `Workflow.Gateway.MaxActiveTokens`
  (`signal_token_limit`).
- **`intermediateSignalThrowEvent`**: a pass-through event that throws a signal;
  an intermediate event circle with a filled triangle. In its own routing step it
  writes the broadcast, its frozen recipients, and its delivery jobs in the
  instance's transaction, records the `signalThrown` note on its advance, and
  follows its one unconditional outgoing flow (dashed, no automatic label)
  without waiting for the deliveries. A refused throw fails the step.
- **`signalEndEvent`**: an end event that throws a signal when its token enters
  it, then ends the token as a plain `endEvent` does; the filled triangle in a
  thick end-event ring. At least one incoming flow, none outgoing. It adds a
  `signalThrown` history row from the end event to itself and completes the
  visit as `normalEnd`.
- **`messageStartEvent`**: an entry point (like a `startEvent`) started by an
  external system via `POST /api/workflows/{workflowKey}/message-start`; a thin
  single-ring circle with an envelope glyph on canvas. Its `message.outputMappings`
  are typed start-variable declarations; there is no separate node `variables`
  section. It has exactly one unconditional outgoing flow. System-only: it is not a `startEvent` (`IsStart` is
  false), so it cannot be started via `POST /api/instances` and does not appear in
  the Blazor start picker. The engine creates the instance and auto-advances off
  it (pass-through, history note `messageStart`). The caller authenticates against
  the templated client credentials + required header; mappings strictly type payload
  values, apply ordered defaults, enforce required values, and run NCalc validation.
  Like a normal start event it may independently enable node-level transport
  `idempotency` and/or a domain `businessKey`.
- **`signalStartEvent`**: an entry point started by a broadcast signal; a thin
  single-ring circle with an outlined triangle. Its `signal` holds a literal
  lowercase `name` and typed `outputMappings` that declare its start variables
  from the payload; there is no node `variables` section. It has exactly one
  unconditional outgoing flow, drawn dashed. System-only: `IsStart` is false, so
  no request, call, or message start selects it and `initialEventId` cannot name
  it. While its version is the family's published default, every signal with its
  name thrown to the family or to all workflows starts one instance as the actor
  `signal` (history note `signalStart` on the step leaving it). It may set a
  `businessKey` (a duplicate is skipped as `business_key_conflict`) but not
  `idempotency`; a definition has at most one signal start per name and cannot
  throw that name to a scope that includes its own family.

A workflow may define multiple `startEvent`, `messageStartEvent`, and
`signalStartEvent` nodes.
`initialEventId` is the default **user** start event (optional — a workflow whose
only entry is a `messageStartEvent` leaves it null); it must reference a
`startEvent` when set. `POST /api/instances` accepts optional `startEventId` to
force a different start event; that event's variables are collected.

### SequenceFlow
A first-class directed transition between two nodes (rendered as an edge/arrow).
Ids are integers; the conventional namespacing is `sourceNodeId * 100 + n`
(e.g. node 2 -> 201, 202) but any unique integer is valid.

```jsonc
{
  "id": 201,
  "name": "Approve",           // label; empty for start/auto flows
  "externalId": "FLOW_MGR_APPROVE", // optional free-form integration key (nullable)
  "attributes": [              // ordered, non-secret client metadata
    { "key": "result", "value": "approved" }
  ],
  "sourceRef": 2,              // source node id
  "targetRef": 3,              // target node id
  "roles": [ "Manager" ],      // userTask flow: enforced at runtime (empty = anyone)
  "variables": [ /* Variable[] */ ], // userTask flow: data captured when taken
  "condition": "amount > 1000",// userTask / exclusiveGateway flow only (nullable)
  "conditionPriority": 1,      // exclusiveGateway non-default only; lower runs first
  "isDefault": false,          // gateway fallback or engine-only multi-instance fallback; prohibited on normal userTask flows
  "isSelectable": true         // multi-instance user action; false = engine-only
}
```

### Attributes

Every flow node and sequence flow carries an ordered `attributes` array of
string `{ "key", "value" }` pairs. Attributes are informational, non-secret
metadata for API clients; the engine does not evaluate, search, authorize, or
route on them. Keys are trimmed, nonblank, unique using .NET ordinal
case-insensitive comparison within the owning element, and limited to 300
Unicode characters. Values preserve their
exact text (including empty strings and whitespace) and are limited to 4,000
Unicode characters. Each element may define at most 100 pairs. Missing or null
arrays in older definitions normalize to `[]`.

Full workflow/instance definitions expose node and flow attributes. Available
flow endpoints expose flow attributes directly, while `UserTaskDto`,
`InboxItemDto`, and `ManagedUserTaskDto` expose the current workflow version's
node attributes. They are deliberately absent from slim acknowledgments,
execution/history/job projections, and administrative-action DTOs. Attribute-only
changes are descriptive and do not block an in-place workflow-version change.

### Variable
Typed data attached to a start event (node) or a user-task sequence flow.
These input variables cannot declare `nullable: true`; required inputs reject
null, while optional JSON inputs retain their existing JSON-value behavior.

```jsonc
{
  "id": 1,
  "name": "reqno",
  "dataType": "number",        // "string" | "number" | "boolean" | "date" | "datetime"
  "isArray": false,
  "required": true,
  "defaultValue": null,        // optional vars only: value (or ${...} template) persisted when none supplied
  "validation": null,          // optional NCalc rule checked at start / flow-take (nullable)
  "label": "Request number",   // optional form presentation; omitted when unset
  "helpText": "Printed on the purchase order.",
  "options": [ { "value": 1001, "label": "Office" } ] // single string/number only
}
```

**Form presentation.** Start/action inputs may carry `label` (at most 300
Unicode scalar values), plain-text `helpText` (at most 1,000), and up to 100
fixed `options` (`{ value, label? }`) on a single `string` or `number`. Like
attributes they never affect execution: Flowbit.Ui forms offer only the listed
options, but the engine accepts any value of the declared type,
`WorkflowVersionCompatibilityEvaluator` strips them from node and flow
contracts, and process variables reject them. String option values are
nonblank, have no surrounding whitespace, and are unique ignoring case; number
option values have at most 15 significant digits and 28 decimal places
(`VariablePresentationConstraints.IsExactOptionNumber`, so a JavaScript number
and a `decimal` both hold them exactly), fit `decimal`, and are unique by value. `WorkflowModelMigrator` trims labels and help
text and turns blanks and empty option lists into null, so older documents keep
their exact shape; the editor's `normalizeVariable` keeps the fields (a `label`
on a variable without `name` remains the legacy name fallback) and export omits
blanks. `WorkflowDefinitionValidator.ValidateVariablePresentation` and the
editor's `validateSaveVariablePresentation` phase apply the same rules. See
[form presentation](docs/node-reference.md#form-presentation).

`defaultValue` applies to **optional** variables only (the editor hides it when
`required` is checked). When a value is not supplied at start / flow-take, the
default is coerced to the declared `dataType`/`isArray` and **persisted as an
instance variable** exactly like a supplied value, so gateways, service tasks,
history, and variable search all see it. `CoerceDefaultScalar` turns numeric text
into a number only when it is finite, and `IsValidAuthoredDefault` refuses
non-finite numeric text at save (as the editor does): infinity and NaN have no JSON
number, and serializing one throws. Required variables still must be
supplied. Names beginning with the reserved `sys.` / `config.` prefixes are
rejected by `ValidateDefinition` (see context sources below).

A **string** `defaultValue` (or each string element of an array default) may
contain `${...}` placeholders. They are resolved just before the default is
coerced and persisted, against a map of the other collected values for that scope
overlaid with read-only `sys.*` / `config.*` context (context wins on collision),
so a default of `"${sys.user}"` records the caller and `"${amount}"` copies
another supplied value. Defaults are resolved in list order, so a later default
can reference an earlier one; a missing placeholder resolves to an empty string
(same rule as service-task `SubstituteScalar`). This resolution happens in
`ResolveAndValidateVariables` (`WorkflowEngineService`) at both start and
flow-take, using the same context map as service tasks / gateways.

`validation` is an optional **NCalc** expression (any variable, required or not).
After the required-presence check and after defaults are resolved, each rule is
evaluated against the final collected values overlaid with `sys.*` / `config.*`
context, reusing `SequenceFlowConditionEvaluator.Evaluate` (the gateway
evaluator). A falsy or unresolvable expression rejects the start / flow-take with
a `WorkflowDomainException` (`Variable '<name>' failed validation: '<expr>'`).
Because it shares the gateway grammar, comparisons, boolean/arithmetic operators,
bare-variable truthiness, bracketed context names (e.g. `[sys.user]`), and the
custom helper functions (`Len`, `IsNullOrEmpty`, `Contains`, `StartsWith`,
`EndsWith`, `Lower`, `Upper`, `Trim`, `IsMatch`, etc.) all work -- so a rule like
`Len(name) <= 50` or `IsMatch(email, '^.+@.+$')` is valid. Expressions are
parse-checked at author time in `ValidateDefinition`
(`ValidateVariables` -> `SequenceFlowConditionEvaluator.IsValid`).

### Process variables
In addition to start-event and sequence-flow variables, a workflow may declare
**process-level variables** at the top level (`model.variables`). These are
instance-scoped: never supplied by a user, initialized from a concrete
`defaultValue` or a declared nullable null at instance start, and mutated by
script tasks and typed service/message outputs during pass-through routing.
They are visible to gateways, service-task templates, and validation rules
through the same `WithContext` overlay as any other stored variable.

```jsonc
{
  "id": 1,
  "name": "creditScore",
  "dataType": "number",
  "isArray": false,
  "nullable": true,
  "defaultValue": null,
  "validation": "creditScore > 0"
}
```

Process variables differ from start/flow variables in a few respects:

- `required` is meaningless (the value is computed, not collected) and is hidden
  in the editor. `ValidateDefinition` does not reject it but the engine ignores
  it; the editor forces `required: false`.
- `nullable` is optional and defaults to `false`. Non-nullable process variables
  require a concrete `defaultValue`. For `nullable: true`, an omitted or null
  default initializes and persists JSON `null`; a concrete default is still
  allowed and type-checked. Nullability applies to the whole value, so an array
  may itself be null while a non-null array still enforces its element type.
- Concrete defaults are templated + coerced like start-variable defaults, so
  `${sys.user}` / `${amount}` placeholders work. Every process declaration,
  including a null one, is persisted and readable from hop 0.
- NCalc and JavaScript script writes, plus service-task and intermediate-message
  mappings that target a process variable, enforce its `nullable` and type/array
  contract. An optional mapping may write an explicitly extracted null to a
  nullable target; a missing path still performs no write, and `defaultValue:
  null` remains no operation-specific fallback. `required: true` mappings reject
  null even for nullable targets.
- `validation` runs after start initialization and each mapping/script write when
  the value is concrete. Accepted null values skip both the operation mapping's
  rule and the process-variable rule until a concrete value is written.
- The editor surfaces them in the "Workflow" inspector panel (shown when nothing
  is selected), separate from the per-node / per-flow variable editors.

### Shared variables

A process variable may bind its workflow-local alias to a deployment-wide
catalog value. Shared bindings are supported only in the top-level
`model.variables` collection; start-event and sequence-flow input declarations
must remain instance scoped.

```jsonc
{
  "id": 1,
  "name": "approvalAmount",              // local expression/producer alias
  "scope": "shared",                     // canonical, case-sensitive value
  "sharedKey": "examples.approval.amount", // exact catalog key
  "access": "read",                      // "read" | "readWrite"
  "dataType": "number",
  "isArray": false,
  "nullable": false,
  "validation": null
}
```

The authoring and publication contract is:

- Missing `scope` retains historical instance storage. A shared binding must use
  the canonical string `scope: "shared"`; recognized alternative casing is
  normalized only while loading legacy JSON and new/republished definitions are
  persisted canonically.
- `sharedKey` is required only for shared bindings. Catalog/API lookup is
  case-insensitive, but a saved definition must author the catalog's exact
  canonical casing; runtime then locks those canonical keys in ordinal order.
  `access` is required and must be canonical `read` or `readWrite`. The
  workflow's `name` remains the alias used by the engine's existing
  case-insensitive expression, template, mapping, assignment, and
  `execution.*` script semantics.
- Shared-only fields on a node/flow input variable, or `sharedKey`/`access` on an
  instance variable, are invalid. Shared aliases and keys must be unique within
  a definition under their validated canonical comparison rules.
- The catalog entry must already exist and be active when a definition is saved
  or published. Its `dataType`, `isArray`, `nullable`, and normalized validation
  expression must match exactly. A definition requests access; it cannot change
  the catalog contract or lifecycle.
- A validation expression must write NCalc's built-ins in their own spelling
  (`if`, `Max`). `SharedVariableValueValidator.ValidateNewContract` rejects
  another casing when a catalog entry is created, and the definition validator
  when a binding is saved. `ValidateContract`, which every write repeats, stays
  casing-tolerant, so entries created earlier keep their behavior.
- `read` permits evaluation and templating only. Every authored producer target
  (mapping, assignment, submitted value, service status, or error variable) must
  bind to `readWrite`. JavaScript has a dynamic target name, so any shared alias
  it may mutate must be declared `readWrite`.
- Intermediate conditional catch conditions cannot reference shared aliases,
  regardless of `read`/`readWrite` access or `atomic`/`durableAsync` delivery.
  Copy catalog state into an instance variable for a state snapshot, or use a
  message event for an occurrence that must be delivered.
- Shared values are not copied into `instance_variables`, instance responses,
  ordinary instance history, durable job list rows, or other value-free
  projections. Workflow write correlations carry only alias, key, revision, and
  whether the value changed.

#### Catalog, current value, and revisions

`shared_variables` is the catalog/lifecycle row. The optional current JSON value
is projected separately in `shared_variable_current_values`, while
`shared_variable_revisions` is the immutable audit history. `HasValue`
distinguishes an explicitly stored JSON null from a key which has never been
set. Archiving keeps catalog, current, and history state but prevents new
runtime use; open definition, instance, and durable-job references remain
lifecycle blockers.

Two revisions have deliberately different meanings:

- `Revision` advances for every committed catalog/audit mutation, including
  description and lifecycle changes and identical-value writes. It remains the
  public API compare-and-swap value.
- `ValueRevision` starts at `0` and advances only when effective value state
  changes: a real set/change or unset. Description/lifecycle mutations and an
  identical-value write leave it unchanged.

Revision allocation is PostgreSQL-owned and globally unique:
`flowbit.next_shared_variable_revision()` always calls
`nextval('flowbit.shared_variable_revision_seq')`. Rollbacks may
leave gaps, and revisions belonging to different shared keys are not a
commit-order timestamp. Same-key writes serialize on the catalog/current row.
Migrations backfill `ValueRevision` from each key's latest
`ValueChanged = true` revision and repair the current projection to that same
revision. During the rolling writer replacement, an `AFTER INSERT OR UPDATE OF
Revision` trigger on `shared_variable_current_values` also advances the owning
catalog row's `CurrentRevision` and `ValueRevision`. This makes an effective write from a legacy
binary visible to a new value-fenced worker; new writers' explicit update is
idempotent with the trigger.

Durable job snapshots dual-write the legacy catalog revision map and nullable
`SharedOutputValueVersionsJson`. New workers compare `ValueRevision` for shared
output targets, so a description, lifecycle, or identical-value mutation does
not create an output conflict. A snapshot without the value-version map uses the
legacy conservative catalog-revision check. Keep dual-writing until all legacy
workers have been replaced.

#### Access plans and lock ordering

`SharedVariableAccessPlan` is immutable and cached by immutable workflow-
definition ID. It derives reads and producer targets from actual mappings,
assignments, submitted variables, status variables, and error variables.
Shared conditional dependencies are rejected before a plan is cached. A JavaScript node
with dynamic `setVariable` conservatively includes that node's `readWrite`
bindings; an automatic JavaScript body's item stage is the one wider scope, described
under the script adapter above. Never infer dependencies with substring matching and
never lock every definition-level `readWrite` declaration merely because it exists.

For a transition, compute the exact aliases used by the current node/action.
Acquire normal runtime locks first in the established order (instance; active
gateway execution/state/branch; token; multi-instance execution; active/pending
user task, with IDs ascending inside each group), then lock the selected shared
catalog/current rows by exact key in ordinal key order. Do not hold a shared row
lock while calling an external service. Conditional events have no shared lock
set because their conditions are instance-only.

Across one synchronous transaction segment, every newly acquired shared key
must be nondecreasing under `StringComparer.Ordinal`. The definition-time proof
models the engine's whole FIFO queue (including parallel/inclusive branches),
node and selected-flow producers, error paths, script/service output validation,
and output fences. Its queue must match the engine's step for step: a token the
engine moves along a flow with `AdvanceAutomaticTokenAsync` (routing, a fork or
join, an atomic conditional release) passes a scoped interrupt in that same step
and is queued at the interrupt's continuation, so the proof queues it there too
(`ScopedInterruptContinuations`); a token that a user, message, or administrative
action places on an interrupt takes a queued step there. `asyncBefore` is a pre-node
reset; service/script `asyncAfter` also has the engine's implicit pre-node
durable stage. An `asyncAfter` wait, a user/message/timer/conditional resting
position, or a durable conditional latch resets downstream acquisition. Resume
and finalization start a new segment but include the resumed node/output fence
and its synchronous continuation. New, published, and default definitions that
can descend are rejected with the exact conflicting keys. The bounded plan
cache repeats the proof by immutable definition ID before runtime locking, so an
already-published unsafe definition fails with an operational conflict before
it can acquire a shared row; operators must drain/republish it.

Shared locking follows the exact per-node/per-flow plan in every deployment;
there is no allocator-mode-dependent definition-wide prelock. Nonempty shared
locking calls require an ambient transaction. Preserve catalog-row `FOR UPDATE`
locks, ordinal lock order, and catalog/value revision conflict checks when
changing the allocation implementation.

Any new or republished REST `serviceTask` that reads a shared alias in its URL,
headers, body, output default, mapping validation, or target validation, or
writes one through a node variable, output/status target, or attached boundary
error target, must set `asyncBefore: true`. Shared-bound service invocation uses the existing short
stage/commit, unlocked HTTP invoke, and fenced finalize protocol. Before enabling
this validation in an existing deployment, inventory already-published unsafe
definitions; republish them with `asyncBefore` or drain all affected instances.

#### Validation, authorization, security, and deployment

There is one nullability rule across API, synchronous script, asynchronous
script, worker, and repository paths: when the catalog contract has
`nullable: true`, JSON null is accepted and custom validation is skipped.
Concrete values run the same type/array and validation pipeline everywhere.
Script contract failures are task failures, and validation plus persistence must
sit inside task-failure conversion so an attached error boundary is followed and
no partial batch commits. Because a boundary commits whatever was staged,
`WorkflowVariableStore.WriteAsync` validates the whole batch against its locked
catalog rows before staging any write, and a durable script failure fences its
boundary's error variable (`EnsureScriptErrorVariableCurrentAsync`) before routing
can overwrite it. Database failures, lost durable-job leases, archived
keys, invariants, and optimistic/value-revision conflicts remain operational
conflicts/incidents and must not be converted into authored business errors. In a
job, a conflict is stale only when the job has lost its work: while a token still
waits on it, or its timer boundary still has that occurrence to fire,
`JobStillOwnsItsWorkAsync` opens a `job_conflict` incident instead of completing it.

JWT users follow the existing shared-variable administrator policy. API clients
authenticate separately and require exact `shared-variables.read` and/or
`shared-variables.write` scopes. Production assumes ingress rate limiting for client
authentication and one trusted deployment domain. Per-key ACLs are not part of
this contract.

Shared-variable history is immutable and may contain every previous value. It
is audit data, **not a secret store**: never put passwords, access tokens,
private keys, or other credentials in shared variables.

Production deployment is migration-first:

1. Replace and unpublish every shared-dependent conditional definition and
   finish, migrate, or cancel every affected instance using a separate safe-
   drain release/runbook. The new application has no legacy execution path.
2. Stop every API and Worker replica. Apply the guarded removal migration only
   while they remain stopped. It aborts before dropping the legacy
   dependency, wake, delivery, and incident tables if any legacy rows remain.
   Never delete those rows manually or bypass the guard; return to the safe-
   drain strategy and retry only after it completes.
3. Run `Flowbit/tools/shared-variable-rest-inventory.sql`. Its first result must
   be empty after unsafe REST definitions are republished or their instances are
   drained. Its second result conservatively lists every published multi-key
   shared definition; verify each was saved/republished through the monotonic
   validator. Validation-expression matching is intentionally conservative and
   may require review of false positives.
4. Deploy the API/service, Worker, and UI binaries as one coordinated version,
   then restart the API and Worker replicas. Do not run mixed old/new replicas.
   Every authoring path rejects a shared alias in a conditional condition, and
   shared-value writes no longer create conditional wake work.

`RemoveSharedVariableRevisionState` removes the old allocator table and its
guard/cutover helpers. Stop every API/Worker writer before applying it, deploy
matching binaries, then restart. It preserves shared-variable data and advances
the sequence above the old counter, persisted revisions, and allocated sequence
high-water mark. Fresh installations use sequence allocation automatically after
the full migration chain; no manual cutover is needed. Its `Down` restores the
previous allocator schema in sequence mode while preserving the sequence and
data; rollback also requires stopped writers and matching previous binaries.

The hard-cut order is stop replicas -> guarded migration -> coordinated binary
deployment -> restart. Mixed legacy replicas are unsupported. Per-key ACLs,
key-grammar changes, an explicit public unset API, metadata-query optimization,
and broader editor-validation parity remain follow-up work.

### ServiceTaskConfig
The connector configuration on a `serviceTask` flow node (`flowNode.service`).
The editor currently offers only REST, but persists the connector discriminator
so additional protocols can be added without changing the node shape.

```jsonc
{
  "type": "rest",              // connector type; REST is the only supported value today
  "method": "POST",            // GET | POST | PUT | PATCH | DELETE
  "url": "https://api.example.com/credit/${customerId}", // ${var} templated
  "headers": [                 // ${var} templated values
    { "name": "Authorization", "value": "Bearer ${apiToken}" }
  ],
  "body": "{ \"amount\": ${amount} }", // JSON template; ${var} -> variable's JSON value
  "timeoutSeconds": 30,        // per-call timeout (no retries; deployment-capped)
  "statusVariable": "creditStatus", // optional; receives the HTTP status (0 before a response exists)
  "outputMappings": [          // typed response field -> instance variable (applied on 2xx)
    { "variable": "creditScore", "path": "score", "dataType": "number", "isArray": false, "required": true, "defaultValue": null, "validation": "creditScore >= 0" },
    { "variable": "approved", "path": "decision.approved", "dataType": "boolean", "isArray": false, "required": false, "defaultValue": false, "validation": null }
  ]
}
```

Each mapping declares `variable`, `path`, `dataType`, `isArray`, `required`, an
optional operation-specific `defaultValue`, and optional NCalc `validation`.
External values must strictly match the declared JSON type (`date` is
`YYYY-MM-DD`; `datetime` is ISO-8601). A missing path uses its default; a blank
path is allowed only with a default. Required applies to the current response or
that default, never an older stored value. Defaults resolve in mapping order and
all validations see the final overlay. The complete batch is validated before
any write. A failure routes through an attached error boundary or otherwise
rolls back with 400; `statusVariable` remains available to the error path.

A `serviceTask` may also have an attached `errorBoundaryEvent` (see Error
events); on a non-2xx/timeout/network failure the token routes out the
boundary's error flow instead of failing the transition. The legacy `onError`
field has been removed (old values load tolerantly and are ignored).

In `url` and header values a `${var}` placeholder becomes the variable's scalar
text and a missing variable fails the task before an outbound request is sent.
In `body` substitution is quote-aware: a placeholder inside a JSON string
literal becomes the variable's escaped scalar text with no added quotes (so
`"message": "Hi ${sys.user}"` -> `"message": "Hi alice"`), while a placeholder in
a bare value position becomes the variable's JSON representation (so
`"amount": ${amount}` stays an unquoted number). A missing variable is an empty
string inside a string and `null` in a bare position. Output `path` is dotted
(`a.b.c`), with numeric segments indexing into arrays (`items.0.id`). Response
bodies are read only up to `WorkflowServiceTasks.MaxResponseBodyBytes`.

### CallActivityConfig
The configuration of a `callActivity` flow node (`flowNode.callActivity`). It is
strict: unknown members and wrong JSON types are refused, and null mapping lists are
invalid. Each mapping copies one whole variable, so it has no path, expression,
default, or validation.

```jsonc
{
  "workflowKey": "manager-approval", // literal family key; not this definition's own id
  // "versionBinding": "publishedDefault", // the only accepted value; omitted on export
  "inputMappings": [            // at most 100; into the target's default plain start
    { "sourceVariable": "requestedAmount", "variable": "amount", "dataType": "number", "required": true }
  ],
  "outputMappings": [           // at most 100; into declared instance process variables
    { "sourceVariable": "approved", "variable": "managerApproved", "dataType": "boolean", "isArray": false, "required": true }
  ]
}
```

A target's default plain start must have no `roles` and no `idempotency`, and each of
its required inputs needs a mapping with `required: true`. Drafts save without the
target; publication, set-default, and each child's creation check it. An optional
mapping omits a missing source and passes a present null on. Each snapshot is limited
to 1 MiB. See the [node reference](docs/node-reference.md#callactivity).

### MessageCatchConfig
The delivery configuration on an `intermediateMessageCatchEvent` or
`messageStartEvent` flow node (`flowNode.message`). All scalar fields are
`${var}`-templatable (`ServiceTaskTemplating.SubstituteScalar`) against instance
variables + context, so a secret can be sourced from `${config.*}` /
`${setting.*}` to stay out of the versioned definition JSON.

```jsonc
{
  "clientId": "svc-orders",            // expected X-Client-Id; ${var} templatable
  "clientSecret": "${config.orderSecret}", // expected X-Client-Secret; ${var} templatable
  "headerName": "X-Webhook-Token",     // required custom header name; ${var} templatable
  "headerValue": "${config.webhookToken}", // required custom header value; ${var} templatable
  "headerValidation": "Len(header) >= 16", // optional NCalc; incoming value bound as `header`; must be truthy
  "outputMappings": [
    { "variable": "approved", "path": "decision.approved", "dataType": "boolean", "isArray": false, "required": true, "defaultValue": null, "validation": null },
    { "variable": "reference", "path": "ref", "dataType": "string", "isArray": false, "required": false, "defaultValue": "unknown", "validation": "Len(reference) > 0" }
  ]
}
```

Canonical typed mapping example:

```json
{
  "variable": "violationId",
  "path": "violation.id",
  "dataType": "string",
  "isArray": false,
  "required": true,
  "validation": "StartsWith(violationId, 'V-')"
}
```

Message starts and intermediate catches both declare `dataType`, `isArray`,
optional `defaultValue`, and optional NCalc `validation`. Payload values must
strictly match the declared JSON type (`date` is `YYYY-MM-DD`; `datetime` is
ISO-8601). A missing path uses `defaultValue`, then fails with 400 when the final
current-delivery value is required; an optional unresolved mapping leaves any
older value unchanged. A blank path is valid only for a default-only mapping.
Catch mapping resolution, validation, and persistence are atomic; message-start
mapping resolution remains atomic with instance creation.

Transport idempotency is configured on either entry node, outside `message`:

```json
"idempotency": {
  "headerName": "Idempotency-Key",
  "variable": "requestId"
}
```

The legacy message-only `idempotencyVariable` property is accepted only for
in-memory normalization of historical definitions and is never emitted by new
saves.

**Intermediate catch delivery** (`POST /api/instances/{id}/message`,
`AllowAnonymous`): the engine resolves the templated
`clientId`/`clientSecret`/`headerName`/`headerValue` against the instance
variables overlaid with `config.*`/`setting.*` and the `sys.*` entries an
unverified caller cannot influence (`sys.now`, `sys.today`, `sys.instanceId`,
`sys.workflowId`, `sys.nodeId`, `sys.nodeName`) - `sys.user` and `sys.roles`
are excluded so a caller cannot satisfy a credential templated from `${sys.user}`;
requires the incoming `X-Client-Id`/`X-Client-Secret` to equal the resolved
client credentials (constant-time compare); requires the resolved header to be
present, equal the resolved `headerValue` (constant-time compare), and (when
`headerValidation` is set) satisfy the NCalc rule with the incoming value bound
as `header` against the full context (caller `sys.user` included, since the
caller is by then authenticated); then resolves the typed `outputMappings`
against the JSON message body and final stored/context overlay. Strict type,
required/default, or mapping/process NCalc failures reject the delivery with a
`WorkflowDomainException` (400) before any variables are written. A client
id/secret mismatch throws `WorkflowUnauthorizedException` (401); a header problem
(missing/mismatch/validation failure), a required-mapping failure, or a
not-running / not-waiting instance throws `WorkflowDomainException` (400). The
resolved client id is recorded as `performedBy` / `sys.user` for attribution.
The endpoint returns a slim `MessageDeliveryAckDto` (`Id`, `CurrentNodeId`,
`CurrentNodeName`, `CurrentNodeExternalId`, `Status`, `UpdatedAt`) rather than
the full `InstanceDetailDto`, so a node-credentialed webhook caller cannot read
the workflow definition (which may contain other nodes' literal secrets) or the
instance's stored variables/history. Authenticated instance-detail responses
deep-clone the definition and redact message `clientSecret`/`headerValue`; admin
definition endpoints remain unchanged. A catch may opt in to instance-scoped,
permanent receipts with `message.deliveryIdempotency=true` and a configurable
`message.deliveryIdempotencyHeaderName`; the key remains internal transport
metadata and does not create an implicit workflow variable. Committed key reuse
returns 409. Request bodies are strict JSON and bounded by
`WorkflowMessageDelivery.MaxPayloadBytes` (default 1 MiB).

**Message-start delivery** (`POST /api/workflows/{workflowKey}/message-start`,
`AllowAnonymous`): same auth mechanics, but the credential/header templates are
resolved against an instance-less context (`config.*`/`setting.*` +
non-caller-influenced `sys.*`; no `sys.instanceId`/`sys.user`/`sys.roles` since
there is no caller/instance yet). Typed `outputMappings` declare, resolve, validate,
and persist the message-start variables directly.
When the selected entry has node-level `idempotency`, the engine reserves the
trimmed transport key in `workflow_idempotency_claims` before its business key.
A permanent duplicate returns 409 with `code: "idempotency_conflict"`, its
`instanceId`, and a `Location` header instead of creating another instance. A
duplicate domain business key similarly returns 409 with
`code: "business_key_conflict"` and the owning `instanceId`.
A slim `MessageStartAckDto` (`InstanceId`, `CurrentNodeId`, `CurrentNodeName`,
`CurrentNodeExternalId`, `Status`, `CreatedAt`, and an optional `Fault`) is
returned (never the full
definition/variables/history, since the endpoint is `AllowAnonymous`).
The published default definition is selected. Non-empty bodies require a JSON
media type and are bounded by `WorkflowMessageDelivery.MaxPayloadBytes`.

### Context sources (`sys.*` / `config.*` / `setting.*`)

Beyond stored instance variables, service-task templates, exclusive-gateway
conditions, and variable `defaultValue` templates / `validation` rules can read
**read-only context** resolved at evaluation time and **never persisted** to
`instance_variables`. During pass-through routing (`ResolvePassThroughAsync`) and
at start / flow-take (variable default resolution and validation), `WithContext`
overlays a context map (built by `BuildContextMap` from the `ActorContext`, the
instance, the definition, the current node, an injected `TimeProvider`,
`WorkflowContextOptions`, and the `workflow_settings` table) onto a copy of the
stored variables; context wins on any name collision. Available keys:

- `sys.now` (UTC ISO-8601), `sys.today` (`yyyy-MM-dd`)
- `sys.user`, `sys.roles` (array)
- `sys.instanceId`, `sys.workflowId`, `sys.workflowName`, `sys.nodeId`, `sys.nodeName`
- `sys.claim.<name>` for each allowlisted JWT claim (matched by exact type or the
  last segment of a URI-style claim type)
- `config.<name>` for each server-side config entry (keeps secrets out of the
  versioned definition JSON)
- `setting.<name>` for each row in the `workflow_settings` database table
  (global and read-only to workflow expressions; rows can be managed through the
  settings API/UI, while migrations seed the documented non-secret `examples`
  defaults; loaded once and snapshotted within each request or worker scope).
  When a row has a non-null `Namespace`, the key becomes
  `setting.<namespace>.<name>` (e.g. `setting.finance.taxRate`).

In service-task `url`/`headers`/`body` these are used like any placeholder, e.g.
`${sys.user}`, `${config.apiToken}`, `${setting.taxRate}`. In NCalc gateway
conditions the dotted names need bracket syntax, e.g. `[sys.user] == requester`
or `[sys.now] > deadline` or `[setting.taxRate] > 0`. Configuration binds from
the `WorkflowContext` section (`WorkflowContext:Config:<name>` and
`WorkflowContext:AllowedClaims`). User variable names starting with `sys.` /
`config.` / `setting.` are rejected so context can never be shadowed or spoofed.

---

## BPMN alignment

The model is a deliberately small subset of BPMN 2.0. Names and shapes follow
the standard where practical; runtime semantics are simplified. Use this mapping
when extending the model so new features stay close to BPMN terminology.

### Concept mapping

| This project | BPMN 2.0 concept | Notes / simplifications |
| --- | --- | --- |
| `flowNode` | Flow node | Umbrella term for events, tasks, and gateways. |
| `type: "startEvent"` | None Start Event | Entry marker; thin-ring circle. Carries start `variables` (BPMN would model these as data inputs / form fields). `roles` are enforced at runtime against JWT role claims (empty = open to anyone). May enable the engine's node-level transport-idempotency and domain-business-key extensions. |
| `type: "userTask"` | User Task | Human-performed activity; rounded rectangle with a user marker. |
| `type: "task"` | Abstract/automatic Task | Pass-through activity completed with no user action; closest to a BPMN Task without an implementation. |
| `type: "serviceTask"` | Service Task | Automatic REST call (SVC marker); templated request from variables, response mapped back into variables. REST only; supports synchronous execution or durable asynchronous execution with Worker retries/incidents. |
| `type: "scriptTask"` | Script Task | Automatic variable mutation (SCRIPT marker); either NCalc assignments or a Jint-run JavaScript body (`scriptFormat`) writes process variables during the pass-through hop. Simplified: both run in-process (Jint, sandboxed, no CLR) rather than spawning an external script engine/process. |
| `type: "callActivity"` | Call Activity | Invokes a reusable workflow family's published default through durable jobs, with typed whole-variable mappings. With `multiInstance`, starts one child per collection item from one pinned version. Simplified: no version selection, no boundary besides one catch-all error (a multi-instance call also takes timer and conditional boundaries), and a fixed system actor. |
| `type: "exclusiveGateway"` | Exclusive Gateway (XOR) | X-marked diamond. Split form routes by ascending condition priority, else the required default; merge form passes every arriving token without synchronization. |
| `type: "parallelGateway"` | Parallel Gateway (AND) | Plus-marked diamond. Two or more outgoing flows fork durable tokens; two or more incoming and exactly one outgoing form an all-static-incoming join. Fork and join pairing is inferred from runtime scope ancestry rather than authored references. |
| `type: "inclusiveGateway"` | Inclusive Gateway (OR) | Circle-marked diamond. Split form selects every matching condition or its required default; merge form synchronizes only inputs that can still receive a token according to cached topology and active positions. |
| `type: "complexGateway"` | Complex Gateway | Asterisk-marked diamond with required `activationCondition`; persists start/reset phase and cycle state and supports incoming-count/phase helpers. |
| `joinCancellation` on a merge gateway | Flowbit cancelling-join extension | Cancels unfinished descendants of an explicitly referenced upstream split activation after the merge's normal firing rule succeeds. BPMN would normally model cancellation with an interruptible subprocess scope rather than gateway configuration. |
| `type: "scopedInterruptEvent"` | Flowbit scoped-interrupt extension | Red double-ring event with a scoped-interrupt marker. Cancels the nearest active activation of referenced Parallel, Inclusive, or Complex split `gatewayRef` and follows one fixed authored continuation. Strict BPMN would use an interruptible subprocess scope. |
| `type: "endEvent"` | None End Event | Terminal marker; thick-ring circle. Requires an incoming flow and has no outgoing flow. |
| `type: "terminateEndEvent"` | Terminate End Event | Thick-ring terminate marker. Completes the triggering token, cancels all other instance work and active gateway scopes, and completes the instance with completion kind `terminate`. |
| `type: "errorEndEvent"` | Error End Event | Terminal throwing marker; thick-ring circle with a filled error glyph. Requires an incoming flow, has no outgoing flow, and ends the instance with `Faulted`. Its required static `errorCode` and optional description are operational fault metadata; there is no subprocess propagation, so it is normally reached through an explicitly modeled error path. |
| `type: "errorBoundaryEvent"` | Error Boundary Event (interrupting) | Attached to a `serviceTask`, `scriptTask`, or `callActivity`; catches the host's runtime failures and routes out the boundary's single error flow. Simplified: interrupting only; a REST host selects among up to eight by HTTP status, exact before range before catch-all, and a script or call host has one catch-all; no named error codes. |
| `type: "intermediateMessageCatchEvent"` | Intermediate Message Catch Event | A resting node that waits for a message delivered via `POST /api/instances/{id}/message`; thin double-ring circle with an envelope glyph. Auth is the node-config client id/secret + a required custom header (with optional NCalc validation), not the user JWT. Parallel waits are selected by exact `catchEvent` external ID when instance-only addressing is ambiguous. No cross-instance message-name/signal matching; timer boundaries support timeout or reminder paths. |
| `type: "intermediateConditionalCatchEvent"` | Intermediate Conditional Catch Event | A resting double-ring event with a conditional/document glyph. It observes declared persisted instance variables only; shared aliases are rejected. It evaluates on entry and dependency-changing write batches and follows one fixed unconditional flow. Flowbit adds `atomic` and PostgreSQL-backed `durableAsync` delivery policies for transactionally safe wakeup. |
| `type: "conditionalBoundaryEvent"` | Conditional Boundary Event | Attached to a durable activity and observes declared persisted instance variables. Missing `cancelActivity` is interrupting (solid ring); `false` is non-interrupting (dashed ring) and retriggers on each false-to-true edge. Flowbit applies its `atomic`/`durableAsync` delivery policies and persistent activation/occurrence fencing. |
| `type: "intermediateLinkThrowEvent"` | Intermediate Link Throw Event | Double-ring event with a filled arrow. Has incoming flows and no outgoing flow; continues at the link catch with the same `name` in the same transaction. Simplified: the link name is the event's `name`, compared exactly after trimming; links stay within one definition. |
| `type: "intermediateLinkCatchEvent"` | Intermediate Link Catch Event | Double-ring event with an outlined arrow. No incoming flow; one unconditional outgoing flow. Several throws may share it, and catch names are unique ignoring letter case. |
| `type: "intermediateSignalCatchEvent"` | Intermediate Signal Catch Event | Double-ring event with an outlined triangle. Rests until a signal with its literal lowercase `signal.name` is delivered, maps the payload through typed mappings, and follows one unconditional flow. Simplified: signals are thrown through the API or by signal throw and end events, scoped to one workflow family, the instance with one business key in a family, one instance, or explicitly to all; a throw reaches only the waits that exist when it is thrown, and the Worker delivers each in its own transaction. |
| `type: "signalBoundaryEvent"` | Signal Boundary Event | Attached to a durable host; listens for its `signal.name` while the host is active. Missing `cancelActivity` is interrupting (solid ring); `false` is non-interrupting (dashed ring) and adds a branch for every delivered signal. Simplified: not on call activities or multi-instance bodies, and a non-interrupting delivery that would exceed the instance's active-token limit fails rather than waiting. |
| `type: "intermediateSignalThrowEvent"` | Intermediate Signal Throw Event | Double-ring event with a filled triangle. Throws its `signal.name` in its own step, inside the instance's transaction, and follows one unconditional flow without waiting for the deliveries. Simplified: the scope is one of six explicit kinds that reach one instance, one family, one business key in a family, or all families, not every catcher; the payload copies whole instance variables; a refused throw fails its step; signals thrown by workflows count toward the automatic-activation loop guard. |
| `type: "signalEndEvent"` | Signal End Event | Thick-ring end event with a filled triangle. Throws its signal when the token enters it, then ends the token as a none end event does. Simplified as the throw event; it throws in the step that moves the token there, so behind a fork it reaches no sibling branch. |
| `type: "messageStartEvent"` | Message Start Event | An entry point started by an external system via `POST /api/workflows/{workflowKey}/message-start`; thin single-ring circle with an envelope glyph. Typed `message.outputMappings` declare its start variables. System-only (`IsStart` is false). The engine creates the instance and auto-advances off it (pass-through, history note `messageStart`). Simplified: instance-less credential resolution (no `sys.user`/`sys.roles`/`sys.instanceId` for credentials since there is no caller/instance yet). It shares the same optional node-level, database-claimed transport idempotency as `startEvent`. |
| `type: "signalStartEvent"` | Signal Start Event | Thin single-ring circle with an outlined triangle. Starts an instance of its family each time a signal with its `signal.name` is thrown to the family or to all workflows, mapping the payload into start variables. Simplified: only the family's published default listens, a business-key or instance scope starts nothing, each delivery starts at most one instance per family in its own Worker transaction as the actor `signal`, and a definition cannot throw a name it starts on to a scope that includes itself. |
| Signal catalog entry (`/api/signal-catalog`) | Signal (root element) with its `structureRef` | Deployment-wide, outside the definition: an event names its signal by literal `signal.name`, and an entry gives the name a description, a closed list of typed payload fields, throw roles, and `allowClients`/`allowWorkflows`. Saves, publications, reactivations, and API throws are checked against it; runtime never reads it. Simplified: no versioned contracts, no per-family entries, and no value rules on fields. |
| `sequenceFlow` | Sequence Flow | First-class directed edge with its own id, `sourceRef`, `targetRef`. |
| `sequenceFlow.condition` | Condition Expression | NCalc expression on user-task and gateway flows (comparisons, boolean/arithmetic operators, functions, bare-variable truthiness). |
| `sequenceFlow.conditionPriority` | Engine extension | Unique positive evaluation order for non-default exclusive-gateway flows; lower values run first. Legacy all-missing values derive from JSON array order. |
| `sequenceFlow.isDefault` | Default Flow | A gateway fallback or the required engine-only multi-instance fallback. Normal user-task flows cannot be default flows. |
| `sequenceFlow.isSelectable` | Engine extension | On a multi-instance user-task flow, `false` makes the route engine-only: not a user action, but still eligible for aggregate completion/default routing. Defaults to `true`. |
| `lane` | Lane (within a Pool) | Swimlane-style container; assignment is geometric, not a formal participant/pool model. |
| `roles` | Lane / Performer (Potential Owner) | Free-text candidate roles; not a formal resource/assignment model. |
| `variables` (start/flow) | Data Object / Property | Typed data captured at a start event or on a user-task flow. |
| `variables` (process) | Data Object (process-scoped) | Instance-scoped typed data, initialized at start and mutated by `scriptTask` nodes; closest to a BPMN Data Object owned by the process. |
| `assignment` | Script Task expression / Data Write | NCalc expression whose typed result is coerced to the target variable's `dataType` and persisted. |
| `requiresClaim` | User Task "claim" (assignee) | Runtime-enforced single-owner locking; not a distinct BPMN element. |

### Intentional deviations from BPMN

- **No Event-Based Gateway.** Exclusive, Parallel, Inclusive, and Complex
  gateways are modeled. Split and merge nodes are deliberately separate and
  unpaired; many-in/many-out gateways are rejected. `scopedInterruptEvent` is a
  Flowbit extension rather than a BPMN Event-Based Gateway or subprocess scope.
- **Service tasks are REST only.** A `serviceTask` invokes an HTTP/REST endpoint
  with a bounded timeout, synchronously during a pass-through hop or through
  durable asynchronous jobs with retries and incidents. Other connector
  implementations remain out of scope. See [durable execution](docs/developer-guide.md).
- **A bounded event subset.** Flowbit supports none/message/timer/signal starts,
  message/timer/conditional/signal intermediate catches, link throw/catch pairs within one
  definition, an intermediate signal throw, timer/conditional/signal/error boundaries,
  and none/error/terminate/signal ends. Conditional events observe persisted instance variables
  rather than arbitrary engine context. Message correlation remains instance
  scoped, a thrown signal states an explicit scope, and escalation,
  compensation, and event-based gateways remain out of scope.
- **No pools / collaboration.** Lanes exist without a multi-party pool or message
  flow.
- **NCalc condition language.** Gateway conditions are evaluated with NCalc, so
  comparisons (`== != < <= > >=`), boolean operators (`and`/`or`), arithmetic,
  parentheses, functions, and quoted string literals are all supported (a bare
  variable name is still a truthiness check). DMN-style decision tables remain
  out of scope.
- **Integer ids, JSON (not BPMN XML).** Flow nodes and sequence flows use integer
  ids so runtime tables stay integer-keyed; the definition is JSON, not BPMN XML.
- **Node roles are enforced** at runtime (against JWT role claims) for both
  `userTask` nodes and user-initiated `startEvent` nodes; an empty `roles` list
  means open to anyone. Sequence-flow `roles` are enforced at runtime for
  `userTask` flows (same semantics), stacking on top of the task's own node
  roles and claim ownership; `userTask` flow conditions are stored-state
  visibility rules rechecked at execution time before submitted action values are
  applied. `canActWithoutClaimRoles` optionally restricts which otherwise-authorized
  actors can use a claim-bypass flow. `requiresClaim` ownership is enforced on top
  of the role check unless that explicit bypass succeeds.
- **Standing user delegation is operational, not BPMN model data.** BPMN defines
  User Tasks and potential/actual owners but no process element for a
  time-bounded, cross-task proxy grant. Flowbit therefore keeps delegation out
  of the editor JSON and applies it only in runtime worklist authorization and
  audit.

### If you add BPMN-aligned features later

- Prefer BPMN names for new node types/elements (e.g. `serviceTask`,
  `parallelGateway`, `timerStartEvent`) and add matching shapes.
- Keep the JSON tolerant: extend `loadFromObject()` (editor) and
  `WorkflowModelMigrator` (.NET) so older documents still load.
- Update `BpmnFlowNodeTypes` predicates (`IsStart`, `IsEnd`, `IsErrorEnd`,
  `IsErrorBoundary`, `IsAutomatic`, `IsServiceTask`, `IsScriptTask`, `IsCallActivity`,
  `IsUserTask`, `IsGateway`, `IsMessageCatch`, `IsLinkThrow`, `IsLinkCatch`,
  `IsLinkEvent`, `IsSignalCatch`, `IsSignalBoundary`, `IsSignalWait`,
  `IsSignalThrow`, `IsSignalEnd`, `ThrowsSignal`, `IsSignalStart`, `IsSignalEvent`,
  `IsEntry`, `IsBoundary`, `IsObservableBoundary`, `IsPassThrough`) and
  `ValidateDefinition` together so the engine and editor agree.

---

## Key conventions & invariants

- **Node/lane sizing**: user/automatic/service/script tasks and call activities use `NODE_W` x
  `NODE_H` (190 x 88) rounded rectangles; gateways use a `GATEWAY_D` (76)
  diamond; boundary events use `BOUNDARY_D` (28) circles drawn on their host's
  border, and all other events use `EVENT_D` (64) circles. Lanes have minimums
  `MIN_LANE_W` x `MIN_LANE_H` (220 x 150). The portable authoring guide states
  the same sizes for agents that place nodes themselves; a package test keeps
  them equal.
- **ID generation**: `nextNodeId`, `nextLaneId`, `nextFlowId`, and
  `nextVariableId` derive new ids from existing max ids (`nextFlowId` starts at
  101).
- **Start event**: `model.initialEventId` marks the default start event (must be
  a `startEvent`). Multiple start events are allowed. Deleting the default
  reassigns it to the first remaining start event (or null).
- **Referential cleanup**: deleting a flow node also removes every sequence flow
  whose `sourceRef` or `targetRef` referenced it; deleting a lane nulls out
  `laneId` on its nodes.
- **Call activity editing**: a call keeps every invalid imported value so save
  validation can report it: `node.callActivity` and other node settings
  (`keepImportedCallSettings`, with `applyTypeInvariants` returning early) and its
  flows' settings and count (`keepImportedCallFlowSettings`, with `applyFlowInvariants`
  returning early). That includes a value of the wrong JSON type, which the server's
  binding refuses with only a path, so `validateSaveCallSettingTypes` names it. A
  non-list `variables` is the exception: too much of the editor walks it, so
  `refuseMalformedCallVariables` stops the import. Any node keeps an imported
  `callOnly`, including null, and `renderCallOnlyField` or `renderMisplacedCallOnly`
  offers its removal. Selecting or redrawing never rewrites these; only
  `changeNodeTypeFromInspector` and **Remove these options** clear them
  (`clearUnsupportedCallSettings`, `clearUnsupportedCallFlowSettings`). **Remove these
  options** keeps a valid call body (`isCallBodyNode`) on a host that can run one, and
  disabling multi-instance on a call (`setAutomaticMultiInstance`) refuses while an input
  reads `mi.item`/`mi.index`/`mi.total` or a shared alias, or a result writes one.
  `callInputSourceDeclarations` mirrors `CallActivityRules.InputSourceDeclarations` and
  adds those item sources only on a call body. Only an object `multiInstance` is shown as
  a body; any other imported value stays for save validation to report.
  `EditorCallActivityTests.Import_AgreesWithTheServerOnEveryValueOfACallsOtherSettings`
  compares both sides value by value. `callSourceDeclarations` mirrors
  `CallActivityRules.SourceDeclarations` and lives inside the validator markers,
  because the Jint suites run only that span.
- **Lane assignment is geometric**: on drag end, a node's `laneId` is set based on
  which lane its center lands in (`assignNodeLane`).
- **Load is tolerant**: `loadFromObject()` detects the schema. A document with
  `flowNodes` loads directly; a legacy document with `phases`/`steps`/`actions`
  (and `start`/`end`/`autoAdvance` types or `nextStepId`) is folded into
  `lanes`/`flowNodes`/`sequenceFlows` via `migrateLegacyToNew()`. The .NET side
  mirrors this in `WorkflowModelMigrator` using write-ignored legacy JSON shims.
- **Roles**: nodes and flows carry a free-text `roles` string array (candidate
  roles), normalized by `normalizeRoles()` (a legacy singular `role` string is
  migrated into an array). Shown as small labels on nodes and edges.
- **Attributes**: every node and flow carries an ordered, bounded `attributes`
  list of non-secret string key/value pairs. Keys are canonicalized and unique
  case-insensitively; values and row order round-trip exactly. Attributes are
  client metadata only and never affect execution or version compatibility.
- **Requires claim**: `userTask` nodes carry a boolean `requiresClaim`
  (enforced at runtime in `Flowbit/`). Hidden for other node types.
- **Automatic task / start event flow**: `task` and `startEvent` each own one
  unconditional outgoing flow, drawn as a dashed edge. The engine follows it in
  the pass-through loop with `automatic` / `start` history notes. `serviceTask`
  and `scriptTask` are also pass-through (single unconditional outgoing flow),
  logged with `service` / `script` notes.
- **Message catch flow**: an `intermediateMessageCatchEvent` owns one
  unconditional outgoing flow, drawn as a solid (non-dashed) edge since the node
  rests (it is not pass-through). The engine advances down it on message
  delivery, logged with a `message` history note.
- **Conditional catch flow**: an `intermediateConditionalCatchEvent` owns one
  unconditional solid outgoing flow. It rests while false; an observed true
  condition records `conditionalTriggered`, while `durableAsync` first records
  `conditionalLatched` and persists the job/token wait fence.
- **Conditional boundary flow**: a `conditionalBoundaryEvent` owns one
  unconditional solid outgoing flow. Capture records `conditionalTriggered`, or
  `conditionalLatched` followed by `conditionalTriggered` for `durableAsync`.
  The event ring—not the sequence flow—shows interrupting versus
  non-interrupting behavior.
- **Signal catch flow**: an `intermediateSignalCatchEvent` owns one unconditional
  solid outgoing flow, because the node rests; a delivered signal records
  `signalReceived` (history note, completion reason) and a `signalCatch`
  traversal. In the editor the catch is an event type that is not pass-through
  and a durable boundary host. `renderSignalSection` draws its **Signal**
  section: name suggestions from the diagram, a live status line with the save
  message (plus a lowercase hint the save message leaves out), and payload
  mapping rows whose target suggestions leave out shared aliases; choosing a
  declared variable adopts its type without a redraw, so Tab keeps going.
  `normalizeSignalDefinition` serves the loader, `applyTypeInvariants`, and
  export; the loader drops `signal` on other types except a call, where
  `renderMisplacedSignal` offers its removal. The name rule and its messages
  (`signalNameProblem`, `validateSaveSignalEvents`) must live inside the
  `// BEGIN/END WORKFLOW SAVE VALIDATOR` markers and give the same first error
  as `SignalEventRules` and `WorkflowDefinitionValidator`;
  `SignalEventFixtures` runs each case through both. Signal mappings join the
  editor sites that read `message.outputMappings` as declarations.
  A `signalBoundaryEvent` owns one unconditional outgoing flow, which
  `flowLabel` labels `signal`, and records `signalReceived` and a
  `signalBoundary` traversal. In the editor it is a boundary type
  (`isSignalBoundaryEventType`, so single-outgoing and pass-through), kept out of
  the Type list, and `renderNodes` adds `non-interrupting`, the dashed ring, when
  `cancelActivity` is `false`. `renderBoundaryHostSection` offers
  **+ Add signal boundary event** beside the timer and conditional buttons,
  except on a multi-instance automatic body; `findObservableBoundaries` counts
  all three kinds, so the buttons and the limit note at eight agree.
  `addSignalBoundary` creates `signal: { name: "", outputMappings: [] }` with
  `cancelActivity: true`, selects it, and starts a connection, as the other two
  do. The existing **Attached to** field and **Interrupt attached activity**
  checkbox serve it beside its **Signal** section. A host that stops being
  eligible in `changeNodeTypeFromInspector` loses its signal boundaries with its
  timer and conditional ones. `validateSaveSignalEvents` applies the boundary's
  host, incoming-flow, and name rules (`signalBoundaryNameProblems`) in the
  server's order, inside the validator markers. The combined limit
  (`observableHostLimitProblem`) is reported once, on the host's first timer,
  conditional, or signal boundary in node order, after that boundary's own
  problems, where the server's `ValidateObservableBoundary` reaches it. A shared
  alias read by a signal mapping is the one referenced first
  (`automaticExpressionReadIndex`), as the server's parsed references give it. The boundary's status line also reports a
  duplicate or host-catch name as it is typed, on both boundaries involved.
- **Signal throw and end events**: the editor predicates mirror the server's.
  `isSignalWaitType` (catch, boundary, renamed from the old `isSignalEventType`)
  and `throwsSignalType` (`isSignalThrowEventType` or `isSignalEndEventType`)
  choose the normalizer in the loader and export, the signal kept on a type
  change, and the mode of the **Signal** section; the new `isSignalEventType` is
  true for all four and keeps `signal` in `applyTypeInvariants`, feeds the name
  suggestions, and gates `renderMisplacedSignal`. The throw is an event, single-outgoing,
  and pass-through type, so its flow is dashed, and `flowLabelInfo` adds no label
  of its own; the end event is an `isEndEventType`, which refuses outgoing
  connections, hides **Outgoing flows**, and guards the type change. Both draw
  `icon-signal-throw` (the catch's triangle filled with `currentColor`); the throw
  joins the inner-ring list and the end event the thick-ring end-event CSS groups.
  Options "Signal Throw Event (broadcast a signal)" follows the signal catch, and
  "Signal End Event (end and broadcast a signal)" the error end event; every
  option needs a `NODE_ICON_SYMBOL` entry or it silently draws the task icon.
  `renderSignalThrowSection` is the throw mode of the **Signal** section: name
  field and status line, **Scope** (`SIGNAL_SCOPE_OPTIONS`; choosing a kind
  deletes the other kinds' members and refocuses the select), **Workflow key** and
  **Business key variable** only where `signalScopeMembers` requires them,
  **Payload** cards with **+ Add payload entry**, removal buttons for unknown
  members, imported mappings, and malformed values, and help through
  `attachInspectorHelp`. One `role="status"` region (`signal-throw-notes`) holds
  the first scope problem, the first payload problem, and `signalThrowWaitProblem`.
  `normalizeSignalThrowDefinition` keeps `name`, `scope`, `payload`, and a
  non-empty `outputMappings` as authored for save validation, and drops an empty
  `outputMappings` and the unknown members of `signal`, which the server's binding
  ignores; the loader and `prepareWorkflowExport` choose it by type. A
  type change into a thrower gives `{ name, scope: { kind: "" }, payload: [] }`
  and into a wait `{ name, outputMappings: [] }`, never carrying mappings or
  payload across. `validateSaveSignalThrows` runs after `validateSaveSignalEvents`
  with `SignalEventRules.ThrowProblems`' messages and order, reading declarations
  from `callSourceDeclarations`; it and `signalScopeMembers`,
  `signalThrowScopeProblems`, `signalThrowPayloadProblems`,
  `signalThrowWaitProblem`, `SIGNAL_SCOPE_KINDS`, `SIGNAL_SCOPE_KNOWN_MEMBERS`,
  `SIGNAL_PAYLOAD_KNOWN_MEMBERS`, and `SIGNAL_PAYLOAD_NAME_PATTERN` (equal to
  `SignalEventRules.PayloadNamePattern`, which a test checks) live inside the
  `// BEGIN/END WORKFLOW SAVE VALIDATOR` markers. The phase names an unknown
  member of `scope` or of a payload entry in words, where the server's binding
  gives only a path. `SignalThrowFixtures` runs every case through both sides.
- **Signal start events**: `isSignalStartEventType` mirrors `IsSignalStart`,
  `isEntryEventType` the server's `IsEntry`, and `receivesSignalType` (a wait or
  a start) chooses `normalizeSignalDefinition` in the loader and export, which
  keep the start's `businessKey` and drop its `roles`, `variables`, and
  `idempotency`, so only a raw request reports them. The
  start is an event, single-outgoing, and pass-through type; it draws
  `icon-signal-catch` with the message start's body and icon CSS, and its option
  "Signal Start Event (start on a broadcast signal)" follows the message start.
  `renderSignalStartSection` is the start mode of the **Signal** section: the
  shared name field, **Start variables from the payload**
  (`renderSignalOutputMappings` with `startVariables`, which suggests no declared
  variable), and one `role="status"` region (`signal-start-notes`) with the
  duplicate-name problem, which `signalLaterStartProblemsFor` also shows on the
  earlier start, and `signalSelfStartProblemsFor`; the business key section
  follows, and its **Enable business keys** checkbox refocuses itself after the
  redraw. A throw's status region shows the same self-start line, and its scope
  help names the kinds that also start workflows.
  `changeNodeTypeFromInspector` keeps mapping rows between a message start and
  a signal start, and turns a plain start's variables into rows whose path is
  the variable's name, and back. Inside the validator markers,
  `saveEntryStartMappings` gives every entry's start declarations as
  `EntryEventRules` does, `validateSaveSignalStarts` runs after
  `validateSaveEntries` and `validateSaveEntryIdentity`, as `ValidateSignalStart`
  runs after the shared entry, business-key, and topology rules, with
  `signalStartProblems` and then `signalStartMappingProblems`, which gives the
  server's mapping messages in its order (each mapping's type, path, and default,
  then the `ValidateVariables` rules over the list); `validateSaveEntryIdentity`
  gives `ValidateBusinessKeys`' messages for every entry. A duplicate name names
  the first earlier start in document order, as `StartProblems` does.
  `signalThrowSelfStartProblem` (with `signalStartsOnName`) ends the throw
  phase, as `ThrowProblems` does; `signalMappingSharedAccessProblems` is shared
  by the waits and the start. `SignalStartFixtures` runs every case through both
  sides.
- **Link events**: `linkEventIndex(candidate)`, inside the save-validator
  markers, is the editor's only pairing code and mirrors `LinkEventRules`
  (`trimAttributeKey`, `ordinalIgnoreCaseAttributeKey`); `validateSaveLinkEvents`
  gives the server's messages. `createSaveValidationContext` and
  `buildGatewayAdjacencyIndex` add its edges to their structural adjacency. The
  navigation block runs alone in its Jint suite, so
  `buildDiagramTraceContext(candidate, selection, mode, linkEdges)` takes the
  edges as data and never pairs names itself; trace walks follow them, and local
  mode keeps partners as context. A throw's outgoing connections and a catch's
  incoming ones are refused, a node with outgoing flows cannot become a throw, and
  the inspector's **Link** section (`renderLinkSection`) shows partners with
  navigation through `chooseDiagramSearchResult`. A redraw removes the control
  that was used, so `goToLinkPartner` focuses the partner's heading and
  **Continues at** refocuses its new list: hosted shortcuts need focus inside the
  editor. The lines that change while the name is typed live in one
  `role="status"` region (`link-notes`) that `refreshLinkSection` keeps; the
  name's handler calls `renderDiagramLayers()` for a link event, because the name
  is what a trace follows. A partner button's `aria-label` contains its visible
  text. Selecting a link event adds `link-partner` to its partners in authoring
  and viewer modes; the viewer draws that ring dotted in the accent color, so it
  cannot be read as the dashed "Reached" halo. No edge is drawn between paired
  events.
- **Gateway flows**: `exclusiveGateway` outgoing flows carry a `condition` plus
  unique positive `conditionPriority`, or the required `isDefault` marker. The
  editor shows priority/default metadata beneath the edge and enforces exactly
  one default per gateway. Several paths may enter the same gateway; it then
  evaluates the same outgoing decision for whichever path arrived.
- **User-task flows**: `userTask` outgoing flows may carry a stored-state `condition`
  (NCalc), action roles, and optional claim-bypass roles; the editor shows these
  controls beneath the edge. Multi-instance flows may set
  `isSelectable=false`; the editor marks these edges `engine-only`, the API never
  exposes or accepts them as user actions, and only completion/default routing may
  choose them.
- **User-task assignee**: a normal `userTask` may carry an `assignee` NCalc
  expression such as `approverUser`, `'alice'`, or
  `if(amount > 1000, managerUser, supervisorUser)`. It is evaluated once on task
  entry and the result is snapshotted on the work item. The editor shows an
  `ASGN` marker and an `Assignee expression` field. Legacy user-task node
  `condition` properties are ignored; sequence-flow conditions remain supported.
- **User-task due date and priority**: a `userTask` may carry `dueDate` (for
  example `P2D` or `if(amount > 1000, 'PT4H', 'P2D')`) and `priority` (for
  example `if(amount > 1000, 80, 40)`), resolved once when the work item is
  created. The editor shows **Due date** and **Priority** fields with live
  validation from the save validator's `userTaskDueValueProblem`, and keeps
  them for multi-instance tasks.
- **Business calendar fields**: the editor shows **Due date calendar** after
  **Due date**, and **Business calendar** under a timer's duration, as free
  text (the editor has no calendar list). `normalizeTimerDefinition` keeps
  `calendar` only when named, so timers without one export unchanged. Live
  validation and save errors come from `userTaskDueDateCalendarProblem` and
  `timerCalendarProblem`, which mirror the server's rules.
- **Inspector help**: explain a field or section with `attachInspectorHelp()`, and
  use an always-visible `.empty-note` only for warnings, empty states, and status
  lines that depend on the current state. Write examples a user can keep, and give
  the field a matching placeholder. Open help is per-mount inspector state
  (`openInspectorHelp`), so it survives `renderInspector()` and never reaches the
  document or its history. An example replaces the field's value with `insertText`,
  so undo inside the field stays native, and the editor-root listeners record one
  history entry. The help panel also joins its control's `aria-describedby`, and
  still describes it while closed.
- **Inspector field names**: `renderInspector()` ends with `linkInspectorLabels()`,
  which points each `.field > label` at the control beside it, so a field needs only
  those two elements to be named. A control with no such label sets its own
  `aria-label`, and code that redraws fields without `renderInspector()` calls
  `linkInspectorLabels(container)` on what it drew. Browser scenario E18 checks every
  node type.
- **Timer schedule input**: the timer **Schedule** selector picks the property.
  On a catch or boundary, **Value** offers **Fixed value** (the date/time and
  duration controls) or **Expression** (a text field). The choice is inspector
  state only (`timerInputModes`, keyed by node object), inferred from the text
  on load; switching never rewrites the text. `timerScheduleValueProblems`
  feeds both the live field and save validation.
- **Cron schedule input**: only a timer start offers **Cron schedule**; choosing
  any schedule replaces `node.timer` in one undoable change, and a timer start
  that becomes a catch or boundary loses `cron`/`timeZone`
  (`changeNodeTypeFromInspector`). `normalizeTimerDefinition` keeps `cron` and
  `timeZone` only when present, as authored, on any timer type, so
  `renderMisplacedTimerSettings` can offer their explicit removal. A timer on
  any other node type also stays as imported (the loader and
  `applyTypeInvariants` keep it): save validation reports it, `renderMisplacedTimer`
  offers **Remove this timer**, and a change to a timer event adopts it, while a
  timer event that becomes another type loses it. A `cron` or `timeZone` that is
  not text keeps its value: the field shows it as JSON with
  `cronSettingTypeProblem`'s message, which save validation also uses, until an
  edit writes text, and `cronPreviewable` never sends it. From import
  to the preview request, the editor trims and tests white space in both with
  `trimAttributeKey`, which matches .NET, never with `trim()` or `\s`, which
  also take U+FEFF and leave U+0085. The save validator checks `timeZone` only
  for type, presence, and length and must never read `Intl`; the inspector's
  `browserRecognizesTimeZone` hint never blocks saving and never judges casing.
  The hosted preview's request and reply state lives in the per-mount
  `cronPreview` object, outside the model, history, the baseline, and AI
  snapshots. A reply counts only while its generation, node, node object,
  `selected` object, and schedule key are unchanged; a dropped reply that nothing
  newer replaced returns the preview to idle. Rows show the server's local time
  and offset and the UTC instant (`formatCronInstant`), never the viewer's zone.
- **Built-in function casing**: `misspelledBuiltInCall` finds an NCalc built-in
  written in another casing (`If`, `max`) without a parser, so the timer
  expression field, the conditional **Condition (NCalc)** field, and save
  validation report it with the server's message. A name counts as a call only
  where an operand belongs, so the `in` operator keeps any casing.
  `NCALC_BUILT_IN_SPELLINGS` must equal
  `SequenceFlowConditionEvaluator.BuiltInFunctionSpellings`; a test compares
  them.

---

## Common tasks for an AI editing this project

- **Add a new field to a node/flow/variable**: update the relevant
  `render*Inspector` function (UI, with `attachInspectorHelp()` for any
  explanation), the `loadFromObject` normalizer (persistence), and `seedSample`
  if the example should show it. `save()` needs no change since
  it serializes `model` directly.
- **Add a new node type**: extend `NODE_TYPE`/`NODE_TYPE_OPTIONS` (editor), add
  matching CSS under `.node.<type>`, update geometry (`nodeSize`, `borderPoint`)
  for new shapes, and update `BpmnFlowNodeTypes` in the .NET shared model.
- **Add a new variable data type**: append to the `VARIABLE_DATA_TYPES` array and
  `WorkflowVariableTypes` (.NET).
- **Change canvas visuals**: edit `flowbit-editor.css` (CSS variables live in
  `:root`; node/lane/edge styling is grouped by class).

Keep editor changes in the canonical shared assets under
`Flowbit/src/Flowbit.Ui/wwwroot/editor/`; never duplicate editor markup, styles,
validation, or model logic in Razor or the root launcher. Preserve direct-file
opening with relative classic scripts and styles and the no-dependency, no-build
nature. The Blazor page owns API orchestration through `workflow-editor-host.js`;
editor tests expand the canonical assets in memory through `EditorSource`.
Runtime engine changes belong under `Flowbit/`.
