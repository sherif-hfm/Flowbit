# Flowbit browser smoke suite (`Flowbit.BrowserTests`)

A standalone Chromium suite that drives the **real** standalone editor and the
real Flowbit API/UI over localhost. It was added in Stage 7 of the
[refactoring roadmap](../../../docs/index.md#refactoring-history) and
deliberately lives outside `Flowbit.sln` and `Flowbit.slnx`, so the normal
solution test command stays free of Chromium requirements.

- Real hosts: the published API and UI run as child processes on ephemeral
  loopback ports with a disposable PostgreSQL Testcontainer.
- Real editor: the in-process Kestrel static host serves the build copy of
  canonical HTML/CSS/JavaScript assets from `Flowbit.Ui/wwwroot/editor/` next to
  the test assembly. There is no second edited editor fixture. Its configuration ignores ambient Kestrel endpoints.
- Development identity: the ordinary runtime scenarios mint their token through the UI's
  `/token` screen in explicit DevelopmentToken mode and use that exact JWT for HTTP setup clients.
  UI startup probes use anonymous `/health/live`, independently of the sign-in mode;
  the framework asset probe still verifies `/_framework/blazor.web.js` is served.
- Synchronous only: the API runs with
  `WorkflowDurableProcessing:PublicationEnabled=false`, so no Worker is needed.
- Serial and isolated: xUnit parallelization is disabled assembly-wide; each
  scenario gets a fresh browser context, its own viewport, and its own
  workflow/instance data inside the run's disposable database.
- AI scenarios use a fixture-owned loopback OpenCode-compatible chat-completions
  provider. It answers each model call with a scripted reply:
  native tool calls with GLM-style `reasoning_content`, a final text, a response cut
  off at the output limit, or an HTTP failure. The real API runs the agent, its six
  file tools, Flowbit's checks, layout, streaming and the editor apply path; the
  fixture only decides which tools the model calls. No billed provider call is made
  and no application state or database rows are injected.
- After startup the setup identity configures three AI models through the real
  `POST /api/ai-models` route, exactly as a settings administrator would: GLM-5.3-Flash
  with high reasoning (the assistant's default), GLM-5.3 and Kimi K2.7 Code, each on
  the loopback endpoint with its own synthetic key. Ambient `WorkflowAi__*` settings
  are stripped, so the scenarios check the 40-call limit and the 32,768-token output
  limit from the API's `appsettings.json`.
- The fixture records each provider request: key hash, user agent, session header,
  model, reasoning, output limit, tool names, instructions, user messages, and the
  conversation reduced to roles, text, tool calls, tool results and reasoning. The
  scenarios use it to prove that Continue resends exactly the stopped request, that
  the API uses the configured model's key, and that catalog values and the provider
  key never reach a request body, the page, browser storage or host logs.

Worker-driven audit and administrative-batch acceptance is maintained in the
separate local [Flowbit.BrowserAcceptanceTests suite](../Flowbit.BrowserAcceptanceTests/README.md).
It reuses these diagnostics, HTTP fixture helpers and host lifecycle with
explicit acceptance options. The parameterless smoke fixture keeps durable
publication disabled, does not launch a Worker or API proxy, and retains this
suite's existing CI configuration. It refuses an additional Worker as it refuses
the default one.

The separate [OpenID Connect browser scenarios](#openid-connect-browser-acceptance)
exercise authorization code with and without PKCE, session isolation, refresh,
logout, and protocol failures through a fixture-owned identity provider.

`LocalAuthenticationSmokeTests` uses the same real published hosts with Local mode and a disposable database. At 1440x900, 1024x768 and 390x844 it drives password login, attribute definition/required validation, user create/edit/activation, password reset/change, current-token inspection, browser-session isolation and logout. Password coverage creates/logs in with one character, resets/logs in with 257 characters (without truncation), then changes/logs in with one character. Tokens are obtained through actual login and checked for exact-case `Username`. Screenshots and console diagnostics are saved in each run directory; no application state or database rows are injected. Run it after publishing/building with `dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~LocalAuthenticationSmokeTests`.

## Prerequisites

`AutomaticMultiInstanceEditorBrowserTests` runs the canonical shared editor through a
standalone localhost host, without PostgreSQL or a Worker. It checks the closed
standalone gate and the explicit Development mount capability at 1440×900,
1024×768 and 390×844 for service, NCalc script and call bodies: the section's help
opening and closing (its wording is not pinned), local declarations, concurrency
validation, sequential call bodies, canvas markers, timer attachment, undo/redo and
export, and that the standalone editor refuses every imported body. Run it with
`dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj --filter FullyQualifiedName~AutomaticMultiInstanceEditorBrowserTests`.
Screenshots and console evidence are saved under `artifacts/browser/automatic-mi-editor/`,
which CI uploads with the smoke evidence. This is authoring verification only; the
durable runtime scenarios are in the
[Worker acceptance suite](../Flowbit.BrowserAcceptanceTests/README.md).

`EngineSettingsSmokeTests` (S1) runs at 1440x900, 1024x768 and 390x844. It creates a setting as one administrator and updates it as another, verifies creator/updater metadata through the UI and real API, edits the protected lifecycle capture setting with its Boolean selector, exercises a real concurrent edit and reload, toggles capture, and follows the webhook capture-off link back to Engine settings. It retains `setting-attribution.png`, `capture-edit.png`, `engine-settings.png`, `capture-off.png`, and console diagnostics. After publishing/building with the commands below, run only these cases with `dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~EngineSettingsSmokeTests`.

The AI scenarios H6–H10 run at 1440x900, 1024x768 and 390x844. H8 also checks the
current-model-call wait timer: it appears while waiting, resets after Continue and
disappears on Cancel. Progress screenshots and browser console diagnostics remain
required evidence. After publishing and building as below, run only the AI cases with:

```text
dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore --filter "FullyQualifiedName~AiAuthoringSmokeTests|FullyQualifiedName~AiModelsSmokeTests"
```

- .NET 10 SDK
- Docker (Testcontainers starts one `postgres:17-alpine` per run)
- Playwright Chromium (installed once per checkout, per configuration)

## Commands

Run from the repository root (PowerShell 7 `pwsh` or Bash; same arguments):

```powershell
dotnet publish Flowbit/src/Flowbit.Api/Flowbit.Api.csproj -c Release -o artifacts/browser/hosts/api /p:UseAppHost=false
dotnet publish Flowbit/src/Flowbit.Ui/Flowbit.Ui.csproj -c Release -o artifacts/browser/hosts/ui /p:UseAppHost=false
dotnet build Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release
pwsh Flowbit/tests/Flowbit.BrowserTests/bin/Release/net10.0/playwright.ps1 install chromium
dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore
```

On Linux add `--with-deps` to the Chromium install so operating-system browser
dependencies are installed too:

```bash
pwsh Flowbit/tests/Flowbit.BrowserTests/bin/Release/net10.0/playwright.ps1 install --with-deps chromium
```

For CI-style evidence:

```powershell
dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore `
  --logger "trx;LogFileName=browser-smoke.trx" --results-directory artifacts/browser/test-results
git diff --check
```

If the published hosts are missing, the fixture fails with an actionable
message; publish them first. A missing Docker daemon or browser binary fails
the run — it never silently connects to a developer's running stack.

## Instance diagram fit checks

`InstanceDiagramFitBrowserTests` uses only a static localhost host, the copied
canonical editor assets, and real Chromium. These three focused tests require
the .NET SDK and installed Playwright Chromium, but no Docker or published API/UI.
Run from the repository root; the command is the same in PowerShell and Bash:

```text
dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --filter FullyQualifiedName~InstanceDiagramFitBrowserTests --environment FLOWBIT_BROWSER_HEADED=1
```

The 1024×650 browser viewport contains an 800×448 viewer for the canonical
async-before/after example and a 900×448 viewer for translated-coordinate and
long-event-caption variants. Each case checks absolute initial zoom and all five
nodes remaining visible, repeated **Fit**, history on/off and reload, and
**Fit** after zooming out far enough to hide labels. History decorations must
not change the fit. The count `999950` renders compactly as `×1m` while its
accessible label retains the exact value. Screenshots, measurements, and browser
diagnostics are saved under `artifacts/browser/fit/<timestamp-id>/`.

## Options

| Setting | Effect |
| --- | --- |
| `FLOWBIT_BROWSER_HEADED=1` | Launch Chromium headed instead of headless for local diagnosis. Same isolation and cleanup rules as the automated runs. |

## What is covered

Hosted editor scenarios H1 (1440x900 and 1024x768) and H2 exercise exact-version editing, locked keys (including undo after a first save), undo/redo dirty state, immutable unpublished saves, navigation guards, route re-entry, 70 KiB JSON streaming, authorization rejection retaining edits, local import detaching the source, and the 2 MiB save limit. H3 covers pending JavaScript drafts, dialog focus and Escape handling, validation errors, missing versions, and the 390x844 layout. H4 opens the root launcher through `file://`, loads the adjacent shared assets, and imports/exports JSON. H5 checks inline node dragging, connector geometry, inspector resizing, shortcut isolation from app navigation, and clean disposal/remount after navigation. They use real UI controls and HTTP read-back, with screenshots and console diagnostics. Native picker success/cancel still requires manual verification.

| Scenario | Viewports | Behavior under test |
| --- | --- | --- |
| H6 AI creation and editing | 1440x900, 1024x768, 390x844 | The configured GLM-5.3-Flash model is the default selection and the panel has no provider or key field; the API calls the provider with that model's stored key; the model reads the docs, saves `workflow.json` and `open-questions.md`, and the proposal shows the open questions; value-free catalog selection plus PDF upload/corrected extraction appended to the message as labelled blocks (1440 only); the agent's instructions, six tools, reasoning replay, model settings and user agent; compact layout of the new diagram; apply, undo/redo, new unpublished save; a question in a new conversation gets an answer with no proposal; an `edit_file` rename in the same conversation keeps the workflow family, positions and saved baseline; skill archive download from the Workflows page and from the panel, each saved as `flowbit-authoring.zip` from an `application/zip` blob, the panel's archive with `SKILL.md`, the schema and `manifest.json`, leaving the apply notice in place; narrow drawer keyboard focus/Escape; responsive screenshots. |
| H7 AI session lifecycle | 1440x900, 1024x768, 390x844 | Manual edits invalidate proposals and the next message carries the sync line; cancellation reaches the upstream provider; separate panels keep separate model selections; identity change, reset, disposal and navigation clear the conversation state. |
| H8 AI recovery | 1440x900, 1024x768, 390x844 | A response cut off at the output limit pauses the run; Continue repeats the stopped request, meets a 503 with no retry, and pauses again; the next Continue renames the workflow with `edit_file`; the skill archive downloads while that run waits for the model, and the run keeps waiting; Cancel during the following model call keeps the checkpoint; Continue resends exactly the pending tool result, ignores unsent composer text, and the proposal applies in one undoable edit. Progress screenshots and console diagnostics are captured. |
| H9 AI state and diagram changes | 1440x900, 1024x768, 390x844 | A provider authentication failure keeps the conversation state and offers Continue; changing the selected model clears it; editor edits disable Continue; the next message keeps the paused tool result, replaces the agent's `workflow.json` with the edited diagram and carries the sync line; New conversation clears the state and keeps the selected model. |
| H11 hosted expression timer | 1440x900, 1024x768, then 390x844 | An unpublished timer workflow (this Worker-free stack refuses to publish timer definitions) opens in the hosted editor. The boundary switches to **Expression**, and `if(urgnet, 'PT4H', 'P2D')` passes the local checks while the field's info icon opens help saying that saving checks variable names. **Save new version** shows the API's `references undeclared stored variable 'urgnet'` error and keeps the draft and its unsaved state; the corrected `if(urgent, 'PT4H', 'P2D')` saves as unpublished version 2, HTTP read-back confirms the text, and a reload reopens it in **Expression** mode. At 390x844 the field and its help stay inside the viewport with no horizontal overflow. |
| H13 hosted call activity | 1440x900, 1024x768 | An unpublished workflow's task becomes a **Call Activity** in the hosted editor, its mapping fields stay inside the inspector, and **Save new version** keeps the configuration even though the target does not exist. Because this suite runs without a Worker, **Publish** on Workflows reports the closed durable-publication gate and the version stays unpublished. |
| H15 hosted cron preview | 1440x900, 1024x768, then 390x844 | An unpublished cron workflow (this Worker-free stack refuses to publish timer definitions, and a preview needs no Worker) opens in the hosted editor. The zone field loads the server's suggestions on first focus. **Preview next 5**, pressed with Enter after tabbing from the reference, keeps focus through the request and after `2026-03-28T12:00:00Z` lists `30 1 * * *` in `Europe/London` from `Sun 2026-03-29 02:00 +01:00` / `01:00 UTC`, the clocks going forward, without marking the workflow unsaved. A new reference clears the table; after `2026-10-24T12:00:00Z` the fixed time runs once at `01:30 +01:00`, and `*/30 1 * * *` lists both `+01:00` and `+00:00` offsets of the repeated hour. An unknown zone shows the API's message, and an identity without the workflow role, applied on a second page, shows the lost-permission message; both keep the edits. The schedule saves as unpublished version 2 and HTTP read-back confirms it. At 390x844 the preview table fits without horizontal overflow. Retains `hosted-cron-preview.png` and `hosted-cron-preview-narrow.png`. |
| H16 hosted signal events | 1440x900, then a 390x844 check | The same fixture, saved unpublished, opens in the hosted editor. Task `#2` becomes a signal catch; inside the application's styles an uppercase name gets the lowercase hint, **+ Add mapping** focuses the variable, typing `policyVersion` adopts `number`, and the payload path is `version`. **+ Add signal boundary event** on user task `#3`, connected to end `#4`, is selected through diagram search, named `claims.recall`, and made non-interrupting (dashed ring). **Save new version** reports `Saved unpublished version 2`, and the API reads back the catch's type, name and mapping and the boundary's host, flag and name. At 390x844 the page does not overflow horizontally. It retains `hosted-signal-catch.png` and `hosted-signal-catch-narrow.png`. |
| H17 hosted signal throw and end events (EVENT-04B) | 1440x900, then a 390x844 check | The same fixture, saved unpublished, opens in the hosted editor. Task `#2` becomes a signal throw named `claims.policy-changed`; inside the application's styles **Scope** set to **Another workflow family** shows **Workflow key** (the fixture's own key), and **+ Add payload entry** with **Name in the payload** `claim` and **Value** **This instance's ID**. End `#4`, selected through diagram search, becomes a signal end event to **All workflows**. **Save new version** reports `Saved unpublished version 2`, and the API reads back both types, the scope kinds, the key, and the payload source. At 390x844 the page does not overflow horizontally. The smoke stack runs without a Worker, so **Publish** on `/workflows` reports `PublicationEnabled is false` and the version stays unpublished. It retains `hosted-signal-throw.png` and `hosted-signal-throw-narrow.png`. |
| H18 hosted signal start event (EVENT-04C) | 1440x900, then a 390x844 check | `editor-signal-start.json`, saved unpublished under a unique key, opens in the hosted editor. Plain start `#2` becomes a signal start: its variables become mapping rows (`product` second), an uppercase name shows the lowercase hint, and `recalls.announced` clears the name and start status lines. **Save new version** reports `Saved unpublished version 2`, and the API reads back the type, the name, both mappings with paths equal to their variables, no start variables, and no scope. At 390x844 the page does not overflow horizontally. The smoke stack runs without a Worker, so **Publish** on `/workflows` reports `PublicationEnabled is false` and the version stays unpublished. It retains `hosted-signal-start.png` and `hosted-signal-start-narrow.png`. |
| H19 hosted signal catalog block (EVENT-04F) | 1440x900, then a 390x844 check | Three catalog entries of the scenario's own, created over HTTP: an active one with a required `number` field `policyVersion`, a `string` field `reason`, and a `date` field `effective-date`; an archived one; and one that workflows may not throw. `editor-signal-events.json`, saved unpublished under a unique key, opens in the hosted editor, and task `#2` becomes a signal catch. Its **Signal name** suggestions offer the active entries with their descriptions and leave out the archived one. Naming the active entry fills the `signal-catalog-2` block with `Signal catalog entry`, the description, and the three fields. **Add missing fields** adds three mapping rows in one change and focuses the first: the declared `policyVersion` keeps its spelling, `reason` gets its own name, and `effective-date`, no plain identifier, leaves the variable empty; each path is the field's name and each type the field's. After a click on the empty canvas, keyboard Ctrl+Z removes all three rows and keeps the name. End `#4`, selected through diagram search, becomes a signal end event, whose suggestions leave out the entry workflows may not throw. Named after the archived entry, its block says `Archived in the signal catalog.`, and **Save new version** shows the API's `Signal end event #4 uses signal '…', whose catalog entry is archived.` and keeps the draft unsaved. Renamed to the active entry, whose required field its empty payload does not send (a publication problem only), the draft saves as unpublished version 2, and the API reads back both events. At 390x844 the page does not overflow horizontally. The entries the scenario created are archived at the end. It retains `hosted-signal-catalog.png`, `hosted-signal-catalog-archived.png`, and `hosted-signal-catalog-narrow.png`. |
| H12 hosted boundary list | 1440x900, 1024x768, 390x844 | The status routing example's four error boundaries fit the inspector: each summary wraps, ends before its **Remove** button, and neither the inspector nor the page overflows, even though the hosted page also loads Bootstrap's `.badge`. Removing a boundary keeps focus on the next row, and because focus stayed inside the editor Ctrl+Z restores it and clears the unsaved state. Opening a boundary focuses its heading. Retains `hosted-boundary-list.png`. |
| H13 import page messages | 1440x900 | The `/workflows` import shows `The value has the wrong JSON type.` or `Unknown property` with the JSON path, naming no .NET type, for a numeric string, a null element and a misspelled selector; it shows the definition rule's message for an empty or out-of-range matcher; and a valid file imports with no error. |
| H14 import file race | 1440x900 | With a valid file loaded, selecting a 1.9 MB file and clicking Import at once creates only the second file: Import is never available for the first file's contents after the new selection, and the picker locks during the import. Selecting a 1.9 MB file and then a small one keeps the small one after the slow read finishes, and Import creates it. |
| H10 AI models page | 1440x900, 1024x768, 390x844 | A settings administrator adds a model on `/ai-models` (the key is never shown again), edits it with a blank key, and deletes it after a confirmation; the Engine settings page does not show the stored models; the editor assistant offers the model by name and the API calls the provider with the key stored before the edit, its model name and reasoning; a viewer sees the settings-role message; no horizontal overflow; screenshots. |
| E1 load/edit/save/reload | 1440x900, 1024x768 | File menu load via the real file chooser, node rename in the inspector, workflow name edit, forced download-fallback save, JSON round-trip into a fresh page. |
| E2 node drag | 1440x900, 1024x768 | Real mouse drag with intermediate steps; screen/diagram deltas, unrelated nodes fixed, connectors intact, persisted positions in the downloaded JSON. |
| E3 lane drag | 1440x900, 1024x768 | Lane header drag moves the lane with its children; other lanes fixed; persisted positions verified. |
| E4 validation feedback | 1440x900, 1024x768 | Save of a deliberately invalid fixture shows the "Workflow cannot be saved" dialog with the gateway topology error, focus enters the close control, no download is emitted, Escape recovers, and a later valid save succeeds. |
| E5 keyboard/focus | 1440x900, 1024x768 | Tab reaches the toolbar menus and workflow name, Enter opens the File menu, Escape closes it and restores trigger focus, `/` opens diagram search with result selection, typing tool-shortcut letters inside inputs never switches tools, and undo/redo round-trips outside a text input while native input editing stays native. |
| E6 guarded type changes | 1440x900, 1024x768 | Rejected end conversion (guard alert dismissed, selector restored, node shape unchanged), gateway Cancel (confirmation dismissed, gateway shape and edge condition/default metadata kept) and Accept (node converted, routing metadata cleared from the outgoing-flow cards), plus an accepted conversion driven purely through keyboard operation of the Type select. Dialogs are answered through the queued exact expectations. |
| E7 destructive conversion and history | 1440x900, 1024x768 | User task with two outgoing flows converts to an automatic task (first array-ordered flow kept, extra flow removed); with a redo entry present, a rejected end conversion consumes no history and preserves the redo, which then re-applies; service task converts to a user task (error boundary and its incident flow removed); keyboard Ctrl+Z/Ctrl+Y round-trips the conversions; the boundary's disabled Type field is read-only before removal; the pruned model saves and reloads in a fresh page without the removed boundary/flows. |
| E8 start conversion, settings, and defaults | 1440x900, 1024x768 | Message start → ordinary start materializes the typed start variables; converting back rebuilds the message configuration with defaults (optional no-default mapping omitted), the settings are retyped through the inspector; timer catch seeds PT1H; conditional catch seeds a blank condition that is completed before saving; converting the default start leaves the message start as the only entry (`initialEventId: null` in the saved JSON). |
| E9 variable form fields | 1440x900, 1024x768 | A start-event variable's closed **Form** section is opened; its label (entered with surrounding spaces) and multi-line help text are filled, the type becomes `number`, and two options are added through **+ Add option**, one with a label. A third option typed as `9007199254740993`, which a JavaScript number would change, blocks the save with the 15-significant-digit message and still shows as typed after the node is reselected; removing it lets the save proceed. The saved JSON carries the trimmed label, the help text, and numeric option values with the unlabelled option's label omitted; a fresh page reloads them into an open Form section. |
| E10 user-task due date and priority | 1440x900, 1024x768 | The user task's **Due date** field reports the quoted value `'P2X'` at once (`aria-invalid` and the shared message) while **Priority** `75` stays valid; the save is blocked with the same message; the unquoted year duration `P1Y` is reported too; `  P3D  ` clears the error, and the saved JSON carries the trimmed `dueDate` and `priority` on that task only. A fresh page reloads both fields. |
| E11 business calendar fields | 1440x900, 1024x768 | The user task's **Due date calendar** accepts `examples.weekdays`, then reports the shared weeks message when **Due date** becomes `P1W` and clears it again for `P2D`. The timer boundary's **Business calendar** reports `bad name` at once and blocks the save with the same message; `  examples.weekdays ` clears it. The saved JSON carries the trimmed `dueDateCalendar` and `timer.calendar`, and a fresh page reloads both fields. |
| E12 expression timer schedule | 1440x900, 1024x768 | The timer boundary's fixed `P3D` opens with **Value** set to **Fixed value**; choosing **Expression** keeps the text. `Due ${days}D` and `if([sys.now] > reviewBy, 'PT1H', 'P2D')` are reported as they are typed, and the second blocks the save with the same message, named for the boundary. `${if(urgent, 'PT4H', 'P2D')}` with the `examples.weekdays` calendar is accepted, and the inspector says the standalone editor cannot check NCalc syntax or variable names. Back in **Fixed value**, the advanced ISO field says the text is an expression. Changing **Schedule** to a date is one history entry: keyboard Ctrl+Z restores the expression and calendar, and Ctrl+Y re-applies the date. The saved JSON keeps the wrapped text and calendar, and a fresh page reopens it in **Expression** mode. |
| E13 inspector help | 1440x900, 1024x768 | The user task's **Due date** help starts closed, and its info icon opens it without adding a history entry. Enter closes it and Space reopens it with focus kept on the icon. The `P2D` example fills the field and focuses it as one history entry: keyboard Ctrl+Z from the icon clears it and Ctrl+Y restores it. A second example replaces the value, and Ctrl+Z inside the field restores the replaced text. Open help stays open after selecting another node and returning, and the saved JSON carries the value but no help text. |
| E14 error-boundary matchers | 1440x900, 1024x768 | On a REST task, the first added boundary is a catch-all with no flow summary. The second starts with an empty matcher that blocks saving, and refuses a second catch-all with an alert while keeping focus on **Failures caught**. Typing `40x` marks the input and labels the flow `Invalid match`; `409` clears both and labels it `409`. A third boundary adds `400-499` and its label. A status listed on two boundaries and inside its own range is reported on save; removing the row returns focus to **+ Add status**. Service-to-script conversion is refused while matchers remain. Removing the catch-all shows the host warning and undo clears it. A boundary follows a dragged host. The saved JSON holds the matchers and the catch-all has no `errorMatch`, and a reload keeps all three labels. |
| E15 imported matcher repair | 1440x900, 1024x768 | A loaded document with `errorMatch` on an end event and on a script-hosted boundary fails save with both errors. **Remove errorMatch** clears the first and **Catch all failures** the second, and the saved JSON then has no `errorMatch`. |
| E16 maximum boundary count | 1440x900, 1024x768 | A REST task with eight error and eight timer boundaries keeps all 16 circles apart, including at the host corners, and a real click on each selects it. |
| E17 matcher history and focus | 1440x900, 1024x768 | Adding a status and typing `409` undo and redo as separate keyboard steps, and the flow label follows. Inside the field, Ctrl+Z stays the browser's own and restores the typed digit. Removing a boundary from the host's list moves focus to the row that took its place, then the row before it, then **+ Add error boundary event**; three undos restore them. Opening a boundary from the list focuses its heading, and Tab reaches **Name**. |
| E18 inspector names | 1440x900 | Selecting the workflow, a lane, every node type in `editor-inspector-census.json` (including a call activity's mapping rows, both link events, a signal catch's mapping row, a signal boundary, a signal throw with a business-key scope and a payload entry, a signal end event with an instance-ID payload entry, and a signal start with a payload mapping and a business key), and user-task, multi-instance, gateway, link, and signal flows (into the throw, from it to the signal end event, and from the signal start) finds no form control without an accessible name in the accessibility tree, with collapsed form sections opened. **Failures caught** is named by its label, focused by clicking that label, and described by its help whether the panel is open or closed. An option row added without rebuilding the inspector is named, and the service **Body** is named and described. |
| E19 call activity authoring | 1440x900, 1024x768 | A task becomes a **Call Activity** with a 4 px border. Save names the missing workflow key and keeps the draft. Typing a source adopts its type, mapping rows undo and redo, and one catch-all boundary removes **+ Add error boundary event**. A dragged node saves and reloads with the default binding and false flags omitted. Changing the type away clears the call and its boundary, and undo restores both. Moving the default start keeps **Call only**, warns, and fails save until it is cleared. |
| E20 imported call settings | 1440x900 | An imported call with `asyncBefore`, roles, a due date, `requiresClaim: 0`, an unsupported binding, and a non-list mapping, whose outgoing flow has a condition, `completionPriority: 1.5`, and `isSelectable: "false"`, with `callOnly: null` on a start and an end event, keeps them, fails save with each reason, and clears them through the named buttons in each inspector. |
| E21 cron schedule | 1440x900, 1024x768 | A timer start offers **Cron schedule** as a fourth schedule (a timer catch offers three), and choosing it opens `0 8 * * 1-5` with **Time zone** reporting that a zone is required. `0 8 * * 7` is reported as it is typed with the server's wording, `0 8 13 * 5` shows the both-day-fields note, and the standalone note says previews and zone checks need Flowbit.Ui. `Mars/Olympus` shows only the browser hint, which `Europe/London` clears. Tab and Shift+Tab reach the info icons and the zone field, and Enter opens the expression help with its examples and the UTC `sys.today` note. A loaded catch with `cron` and `timeZone` blocks the save until **Remove these settings** clears them. Changing **Schedule** to a cycle is one history entry: keyboard Ctrl+Z restores the cron text and zone and Ctrl+Y re-applies the cycle. The saved JSON carries `cron` and `timeZone` on the start only, and a fresh page reopens the cron schedule. |
| E22 link events | 1440x900, 1024x768 | In `editor-link-events.json`, task `#3` becomes a link throw (its **Outgoing flows** section disappears) and task `#4` a link catch, which reports that no throw uses `Receive` yet. On the throw, **Continues at** offers the catch; choosing it copies the name and leaves focus on the list, the status line names catch `#4`, the catch gets the dashed `link-partner` ring, and the throw's title says `Continues at #4`. **Go to catch** (accessible name `Go to catch #4`) selects the catch and moves focus to its inspector heading; the catch's section lists the throw and rings it, and Enter on that button returns to the throw with focus on its heading. After **Fit**, connect mode refuses a throw as a source and a catch as a target with the editor's messages, and no flow is added. Renaming the catch to `Received` updates the status as it is typed, drops the ring, and the save dialog reports both unpaired events with the server's wording. Keyboard Ctrl+Z restores the pair, Ctrl+Y breaks it, Ctrl+Z restores it; the saved JSON has both types and names and no flow from the throw or into the catch, and a fresh page reloads the pair. |
| E23 signal catch | 1440x900, 1024x768 | In `editor-signal-events.json`, automatic task `#2` becomes a signal catch: the inspector gains a **Signal** section and flow `201` is no longer drawn dashed. Typing `Claims.Policy-Changed` shows the server's name rule with the lowercase hint and marks the field invalid, and the save dialog reports `Signal catch event #2 signal.name must be 1 to 100 lowercase letters, …`. With `claims.policy-changed` the line clears. **+ Add mapping** focuses the new variable field; typing `policyVersion` and Tab adopts its `number` type, and the payload path is `version`. Undo empties the path and redo restores it. After **Fit**, **+ Add signal boundary event** on user task `#3` adds a boundary that starts a connection, and a click on end `#4` connects it; selected through diagram search, it is named `claims.recall` and **Interrupt attached activity** is cleared, which gives its ring a dashed stroke. A second boundary given the same name shows `Signal boundary event #… uses signal 'claims.recall', which signal boundary event #… on host #3 already uses.` in its status line and in the save dialog, and is renamed `claims.price-update`. The saved file has the catch's type, name and typed mapping, and both boundaries attached to `#3` (one non-interrupting); a fresh page reloads them with the dashed ring. It retains `signal-catch-inspector.png`, `signal-catch-node.png` and `signal-boundaries.png`. |
| E24 signal throw and end events (EVENT-04B) | 1440x900, 1024x768 | In `editor-signal-events.json`, automatic task `#2` becomes a signal throw whose flow `201` stays dashed. The save dialog reports `Signal throw event #2 must define signal.name.`, and once it is named, `Signal throw event #2 signal.scope.kind must be 'thisInstance', 'thisWorkflow', 'workflow', 'businessKey', 'ownBusinessKey', or 'allWorkflows'.`. Named `claims.policy-changed`, **Scope** **This instance** shows the line `… throws 'claims.policy-changed' to this instance, but no signal catch or boundary event in this workflow waits for it.`; **Another workflow family** shows only **Workflow key**, **A business key from a variable** shows **Workflow key** and **Business key variable**, **This instance's business key** keeps the typed **Workflow key** and drops **Business key variable**, **This workflow** shows neither, and **All workflows** shows neither. Undo returns the scope to the business key and redo to all workflows. **+ Add payload entry** sends `claim` as **This instance's ID**. End `#4`, selected through diagram search, becomes a signal end event with the 5px end ring and scope **This workflow**. The throw has the inner ring and the end event none, both draw `#icon-signal-throw`, and after switching the theme from the **View** menu the end ring is still 5px. The saved file has the throw's scope `allWorkflows` without `workflowKey` or `outputMappings`, the one payload entry, and the end event's scope; a fresh page reloads them. It retains `signal-throw-inspector.png`, `signal-throw-shapes.png`, and `signal-throw-shapes-other-theme.png`. |
| E25 signal start event (EVENT-04C) | 1440x900, 1024x768 | In `editor-signal-start.json`, plain start `#2` becomes a signal start: the `signalStartEvent` class, `#icon-signal-catch` without an inner ring, a dashed flow `201`, the **Start variables from the payload** heading, and its variables `recallNumber` and `product` as rows whose payload path is the variable's name. The save dialog reports `Signal start event #2 must define signal.name.`; it is named `recalls.announced`. The `product` row's path becomes `item.product`; undo restores `product` and redo `item.product`. Start `#5` becomes a second signal start on the same name: its status line and the save dialog report `Signal start event #5 starts on 'recalls.announced', which signal start event #2 already starts on; a workflow starts once per signal.`, and the Select tool's **Delete node** removes it. End `#4` becomes a signal end event that throws the name to **This workflow**: the throw's status line, the start's status line, and the save dialog report `Signal end event #4 throws 'recalls.announced' to a scope that includes this workflow, which starts on it at signal start event #2; every instance would start another.`; **Another workflow family** `recall-archive` clears both. **Enable business keys** with **Business key variable** `recallNumber` on the signal start and on start `#1`. The icon stays after switching the theme, and the page does not overflow. The saved file has the signal start without `variables`, its name, both mappings, its business key, and the end event's scope; a fresh page reloads them. It retains `signal-start-inspector.png`, `signal-start-shapes.png`, and `signal-start-shapes-other-theme.png`. |
| R1 normal task lifecycle | 1440x900 | Inbox → claim → action with a declared variable → instance completes; detail shows state/history/value; HTTP read-back confirms one persisted action and an emptied inbox. |
| R2 instance navigation and terminal states | 1440x900 | Open from the list, follow real section links (scroll positions asserted), navigate to a completed instance and back without stale rows. |
| R3 identity replacement | 1440x900 | A second page changes the identity while detail is open; actions follow the current identity; reload does not revive prior-actor actions; clearing and re-applying the identity behaves. |
| R4 gateway/complex/MI detail | 1440x900 | Parallel split and complex merge rows with ordering, complex state values, MI progress and submitted result JSON, section navigation. |
| R5 real polling and disposal | 1440x900 | An open poll-eligible MI detail updates after an out-of-band HTTP completion within the five-second polling window; navigate away/back shows current data; host logs record no error-level circuit issues. |
| R6 responsive controls and focus | 1024x768, 390x844 | Real responsive navigation, section links preserving the instance path/query, keyboard focus, wheel scrolling to clipped table columns, and parsed submitted JSON. |
| R7 administrative batch display | 1440x900, 1024x768, 390x844 | Executes immediate administrative actions through the real instance-detail panel, verifies refreshed instance status, variables and history before following the real audit batch link, verifies the frozen request, count order/values, item row, highlight, JSON details, and recent history against HTTP reads, switches batches with real clicks and keyboard-activated Open buttons, exercises zero-match item and recent-batch status filters with restore, checks narrow-table scrolling and document overflow, and records before/after audit screenshots at all three viewports. |
| R8 instance diagram and recorded history | 1440x900, 1024x768, 390x844 | Nine scenarios retain the history-off current/final markers, node/task links, keyboard selection, pointer panning and read-only shortcuts. The recorded-history toggle preserves pan/zoom and current badges while adding reached nodes and exact flow counts for parallel branches, loops, MI entry and completed instances. A real 51-visit loop exercises 50-record paging without replacing the current-position execution link; an HTTP action plus Refresh updates counts without moving the viewport. Tab reaches the textual history list, whose buttons select historical-only nodes with Enter/Space without adding canvas tab stops. Plain wheel scrolls the page and Ctrl-wheel zooms the canvas. Ordinary reviewers see the same counts without restricted execution links. An MI entry interrupted before fan-out is reached from its ordinary source exit despite having no child execution records; an entry from another MI task has no invented connector and shows the coverage notice. All data comes from real HTTP operations, with screenshots, console checks and horizontal-overflow assertions. |
| R9 typed task forms | 1440x900, 390x844 | In a browser fixed to `Asia/Tokyo`, the start form shows each value's control: labels with the variable name and type, linked help text, the required state, a number box, True/False and option lists, date and date-time pickers, the default hint, and a text area for an array. A number typed as `12-` shows its error and blocks the start. After valid entries the date-time preview reads `Sent as 2026-09-10T10:30:00+09:00 (Asia/Tokyo).`, and HTTP read-back confirms the exact stored JSON, including `1250.50` and the offset. The task form offers the action's labelled options and help text and completes the instance with the chosen option values; neither page overflows horizontally or logs console warnings. A second case, in `Europe/Berlin`, checks that the mouse wheel over a focused amount leaves it unchanged and moves focus out; that a date or date-time left partly filled from empty shows its error when focus leaves it and blocks the start; that 02:30 on 29 March 2026 is rejected as skipped while 02:30 on 25 October 2026 is sent with `+02:00`; and that the instance-detail action form offers the same controls and completes the instance with the exact stored values. A third case, in `America/New_York`, fills the multi-instance **Interrupt actions** form (a labelled option list with help text, a number, and a date-time sent with `-05:00`), accepts the confirmation, and reads the stored values back. It then takes **Decide** through the instance **Administrative actions** panel, whose typed option lists and date-time (sent with `-04:00`) complete the instance, and reads the audit batch over HTTP to confirm that the action's declarations keep their label, help text, and options. |
| R10 task due dates and priorities | 1440x900, 390x844 | One instance opens four parallel reviews with a past due date, `PT2H`, `P3D`, and none. My work shows the **Overdue** and **Due soon** badges, the exact due time as the tooltip, `Priority N` under each date, and a dash for the unscheduled task. Sorting by **Due date** ascending and **Priority** in both directions puts the unscheduled task last; the **Due** filter keeps only the overdue review and the priority range only the due-soon review, whose task detail shows **Due** with its badge and **Priority** `60`. HTTP read-back confirms `dueStatus` and `priority`, and neither page overflows horizontally. |
| R11 business calendars page | 1440x900, 390x844 | A settings administrator sees the seeded `examples.weekdays` calendar on `/business-calendars`, then adds a `Europe/London` calendar with a lunch break Monday to Thursday, a 09:00–13:00 Friday, and a half-day Christmas Eve holiday. Holiday dates and the preview start are typed segment by segment on the keyboard (en-US order, 100 ms between keys). The preview gives `Due Mon 30 Mar 2026 10:00 (UTC+01:00), 2026-03-30 09:00 UTC.` for Friday 27 March 10:00 plus `P1D`, across the clocks going forward. Typing `01/02/2026 09:05 AM` over that start, with leading zeros in the month, day and hour, keeps every segment and gives `Due Mon 5 Jan 2026 09:05 (UTC+00:00), 2026-01-05 09:05 UTC.`; `P1W` is reported as not countable. The saved row shows the grouped week summary and `1 holiday`; editing keeps the name read-only and reloads the periods, the holiday's date and its hours. A closed holiday typed as 01/01/2028 and retyped as 01/03/2028 keeps the second date, the row then shows `2 holidays`, and the API returns both dates. Deleting after a confirmation is refused with the API's message while a published workflow names the calendar, and succeeds once that workflow is deleted. A viewer sees the settings-role message; no horizontal overflow; screenshots. |
| R12 browser time zone | 1440x900, 390x844 | In a browser fixed to `America/New_York`, unlike the hosts, the prerendered My work shows the `2020-01-01T09:00:00Z` due time as UTC with a `UTC` label, and the live page as 04:00 with the exact instant as its tooltip. Every time on My work, instance detail, and Activity shows its instant in New York time with no label. **Activity** says `Times use your browser's time zone, America/New_York.` above its time filters, which point to it with `aria-describedby`. Times typed key by key two minutes before and after the instance was created, as **Created from** and then **Created to**, find and miss its visits in the four expected combinations, which fails whichever side of New York the hosts are on. 02:30 on 8 March 2026 is refused as skipped by the daylight-saving change, and the **Webhooks** delivery filters are labelled **From (America/New_York)** and **To (America/New_York)**. No horizontal overflow; screenshots. |
| R13 delegation validity window | 1440x900, 390x844 | An `admin` user types the UTC **Valid from** and **Valid until** segment by segment on the keyboard (en-US order, with leading zeros in the day and hour), first on My delegations for their own grant and then on User delegations for two other users. Neither the seconds Blazor appends nor the moment a leading zero leaves the field without a value may revert or clear the entry. After each **Create** the inputs still show the typed values, and HTTP read-back confirms that each grant carries exactly that window. Neither page overflows horizontally. |
| R14 typed date-time filters and expiry | 1440x900, 390x844 | In a browser fixed to `Asia/Kolkata`, with leading zeros in the month, day and hour, an `admin` user types `01/02/2099 03:04 AM` into Activity's **Created from**. The search for the started instance then returns no executions, and the input keeps its value. **Clear** empties it and the other filters. The same time in **Created to** returns the instance's unbounded count. On Shared-variable clients, whose **Expires** label names the zone as the browser reports it (Chromium still says `Asia/Calcutta`), the same time typed into **Expires** creates a client whose HTTP `expiresAt` is that time in Kolkata. **Edit** shows it again; a newly typed `02/03/2099 04:05 AM` is saved and read back, and **Add client** starts with an empty expiry. Neither page overflows horizontally. |
| R15 link example on instance detail | 1440x900, 1024x768, 390x844 | The canonical `examples/basics/11-link-events.json` is published over HTTP and started. An `admin` user takes **Approve** and **Filed** with real clicks on instance detail until it completes. History describes the hop (`Link throw #5 continued token … at link catch #7`) and the catch's step. With **Show recorded history**, throw `#5` and catch `#7` are reached, throw `#6` is not, and flows `301` and `701` each count one traversal. Selecting the throw from the recorded-history list rings catch `#7` only and offers **Continues at**; its button selects the catch, which offers both throws and rings them. The never-reached throw `#6` has the dotted partner ring and no **Reached** halo, and the two marks have different computed strokes. The page does not overflow horizontally. It retains `instance-diagram-link.png` and `instance-diagram-link-catch.png`. |
| R16 Signals page | 1440x900, 1024x768, 390x844 | An `admin` user opens **Signals**, types a fresh signal name (the status line says no instance waits for it) and chooses **All workflows**, which hides **Workflow key**. **Review signal** refuses the payload `[1, 2]` before any request. With `{ "version": 7 }` the review shows **Reaches now** `0 waits` and the scope; **Throw signal** reports that the broadcast found no waiting events and completed with no deliveries, opens it (status **Completed**, `0 matching deliveries`, the thrower, no cancel button, the payload under **Payload**), and marks its row in **Recent broadcasts**. The page does not overflow horizontally. Scoped to one family with an unknown workflow key, the throw shows the API's refusal. **One instance** with the ID of a running `runtime-lifecycle.json` instance that waits for no signal shows no wait in the status line and the review, and the throw completes with no deliveries, showing `Instance #… · family` in the heading, the summary panel (with a link to the instance), and the **Recent broadcasts** row, without horizontal overflow. A **Business key** under **One workflow family** appears in the review; editing it ends the review, and the throw shows the API's refusal for a family that has not enabled business keys. An instance ID that no instance has is refused by the API too. A fresh page opened at `signals?broadcastId=…` shows the broadcast. A `reviewer` identity then sees **Signal permission is required** and none of the earlier signal data, and replacing it with the `admin` identity loads the broadcast again. This Worker-free stack refuses to publish a signal definition, so delivery to a waiting instance is acceptance scenario S1. It retains `signals-review.png`, `signals-page.png`, and `signals-instance-scope.png`. |
| R17 Webhooks form signal broadcast types (EVENT-04D, EVENT-04E) | 1440x900, 1024x768, 390x844 | An `admin` user opens **Webhooks** and chooses **Add subscription**. The **Events** list offers **Signal broadcast completed**, **Signal broadcast completed with issues**, **Signal broadcast cancelled**, and **Signal broadcast expired**, each unticked and with its type name, and each label stays inside the viewport. A **Workflow family** typed key by key shows no note until a click on **Signal broadcast completed with issues** ticks it; then the field shows `A signal broadcast to all workflows matches only a subscription without a workflow family.`, linked to the field with `aria-describedby`. Clearing the family with the keyboard hides the note and its reference. The delivery filter's **Event type** offers the four types, and the page does not overflow horizontally. The stack has no webhook key ring, so the form is cancelled, never saved. It retains `webhooks-signal-types.png`. |
| R18 Signals page expiry (EVENT-04E) | 1440x900, 1024x768, 390x844 | A browser fixed to `America/New_York`. An `admin` user opens **Signals**, types a fresh signal name, and chooses **All workflows**. **Expires after (optional)** shows a number box, a unit list starting at **Minutes**, and help that says the waits stay open. An amount of `0` is refused by **Review signal** before any request. Typing `10` with **Minutes** gives the review row **Expires** `10 minutes after the throw`. Retyping it as `5-`, which the number box reports as empty with `badInput`, ends the review, and **Review signal** refuses it with the amount message while the box keeps the text; `10` again reviews as before. Choosing **Hours** returns the page to **Review signal**, and reviewing again shows `10 hours after the throw`. Back to **Minutes**, **Throw signal** reports a broadcast that found no waiting events; it opens **Completed** with an **Expiry** row whose time is the instant converted to New York time and about ten minutes after the throw, and no passed-expiry note. The **Recent broadcasts** status filter lists **Expired**. The page does not overflow horizontally. The stack has no Worker, so expiry during an outage is acceptance scenario S14. It retains `signals-expiry-review.png` and `signals-expiry-thrown.png`. |
| R19 Signal catalog page (EVENT-04F) | 1440x900, 1024x768, 390x844 | An `admin` user opens **Signal catalog**, searches for the scenario's own name, and chooses **Add entry**, which focuses the name. The name, the description, the three field names, and the throw role are typed key by key. A first field named `recall number` is refused by **Review changes** with `Field 1 name must be 1 to 100 letters, digits, '_', or '-', starting with a letter or '_'.`, and the API's request log shows no preview request. The fields become `recallNumber` (required, with a description), `quantity` (`number`), and `skus` (an array). The throw role `browser-r19-recaller`, with **API clients may throw it** still ticked, shows both warnings. **Review changes** says the live versions all fit and offers **Add entry**; typing in the description ends the review and hides it until a new review. The saved row shows `3 fields` and the role, and the API reads the entry back as typed. **Edit** keeps the name read-only, focuses the description, and saves a new one after a review. **Archive** opens the usage panel with five zero counts, and the confirmation is accepted; the entry leaves the active list, the **Archived** filter lists it, and **Reactivate** returns it to the active list. The page does not overflow horizontally at any step. The entry is archived at the end. It retains `signal-catalog-form.png` (the form with both warnings), `signal-catalog.png`, and `signal-catalog-archived.png`. |
| R20 Signals page with the catalog (EVENT-04F) | 1440x900, 390x844 | Two entries of the scenario's own, created over HTTP: one with a required `recallNumber`, a `quantity`, and a `skus` array, and one whose throw role the `admin` user lacks. On **Signals** the name list offers both with their descriptions. Typing the first name shows the **Catalog** panel with the description, the three fields in words, and `You can throw this signal.` **Insert payload template** fills the empty payload box with `recallNumber`, `quantity`, and `skus` in that order and then turns itself off. A payload with the misspelled member `quantiy` reviews with the entry in the **Catalog** row and is refused with the API's `400` message, which names the entry's fields. A payload that fits completes with no deliveries. The second name's panel says which role it needs, and its throw shows the API's `403` message (`Throwing signal '…' needs one of the roles its catalog entry lists: …`) while the page keeps the name, the open broadcast, and its row in **Recent broadcasts**, with no permission screen. No horizontal overflow. The entries are archived at the end. It retains `signals-catalog-panel.png` and `signals-catalog-refused.png`. |

The editor and runtime product scenarios are accompanied by four harness regression tests:
auxiliary-page errors/dialogs must fail, successful diagnostics must retain
warnings/transport failures, timed-out work must stop before returning, and
queued one-shot dialog expectations must accept, dismiss, fail on unconsumed
entries, and fail on unmatched dialogs. The `harness-expected-*` artifacts
intentionally contain injected failures. H6, H7, H8, H9 and H10 each add three
responsive AI cases to the editor/runtime coverage.

Scenarios register exact one-shot dialog expectations through
`ExpectDialogOnce(dialogType, message, accept)` (checked before the
fallback-prefix handling; unconsumed or unmatched dialogs fail the scenario and
consumed responses are recorded in `diagnostics.json`), while
`ExpectDialogStartingWith` keeps the fallback-save alert accepted across
repeated saves.

Runtime tests wait for `data-interactive="true"` on the UI shell and instance
summary before acting on freshly navigated pages. These nonvisual markers use
Blazor's renderer state and perform no API requests. R2/R5 use real links/back
navigation and verify that the document was not replaced. E2 checks incoming
and outgoing connector endpoints against the moved node, including the
editor's five-unit arrowhead clearance.

Editor save scenarios force the **download fallback** with a context init
script that makes `window.showSaveFilePicker` unavailable; this is a test-only
capability override, not a replacement implementation of `save()`. The native
picker's success/cancel behavior is not covered by automation and still
requires manual headed inspection.

## Artifacts

Every run writes to `artifacts/browser/runs/<timestamp>-<id>/`:

- `setup.log` — stack lifecycle (database, API/UI readiness, browser version).
- `manifest.json` — browser version, loopback host URLs (no secrets), headed
  flag, and scenario names.
- `api-stdout.log` / `api-stderr.log`, `ui-stdout.log` / `ui-stderr.log`.
- One directory per scenario with a Playwright trace on failure, failure
  screenshot, and `failure.log` (URL, viewport, browser version, page errors,
  console issues, failed requests, unexpected dialogs, downloads, warnings).
- Downloaded save artifacts under the editor scenario directories.
- `diagnostics.json` in every scenario directory, including successful runs:
  all observed page URLs/viewports, console errors/warnings, uncaught errors,
  HTTP failures, transport failures, and unexpected dialogs.
- Selected successful editor-search and responsive-results screenshots.
- H6 retains `ai-skill-workflows.png` (the Workflows page skill section), `ai-connection.png`,
  `ai-proposal.png`, and `ai-applied-diagram.png` at all three viewports, the downloaded skill
  archive, and its generated text PDF fixture.
- H8 retains `ai-incremental-progress.png` at all three viewports while the
  renamed `workflow.json` is checkpointed and the next model call is in flight, plus
  `ai-continuation.png` showing the retained checkpoint after cancellation.
- H8 additionally retains `ai-resumed-progress.png`, showing the same
  `workflow.json` node/connection counts after Continue resets the per-run metrics.
- H10 retains `ai-models.png` and `ai-model-edit.png` at all three viewports.
- R12 retains `activity-time-filters.png` (the Activity time filters under their time-zone
  note) at both viewports.
- R11 retains `business-calendar-form.png` (the filled form with its preview) and
  `business-calendars.png` at both viewports, and E11 retains `business-calendar.png`
  (the inspector with the timer's calendar) at both editor viewports.
- E12 retains `expression-timer.png` (the inspector in **Expression** mode with its
  calendar) at both editor viewports. H11 retains `hosted-expression-rejected.png`
  (the API error above the retained draft) and `hosted-expression-narrow.png` (the
  timer fields at 390x844) for each starting viewport.
- E14 retains `error-match-inspector.png` and `error-match-diagram.png`, and E16 retains `maximum-boundaries.png`, at both editor viewports.
- E13 retains `inspector-help.png` (the user-task inspector with the **Due date** help
  open) at both editor viewports.
- R8 retains `instance-diagram-running.png`, with Reviewer A selected, and
  `instance-diagram-finished.png` at all three viewports. Recorded-history
  evidence includes `history-off.png`, `history-loop.png`,
  `history-selected-paged.png`, `history-text-list.png`, `history-reviewer.png`, `history-branch.png`,
  `history-mi-entry.png`, `history-finished.png`, `history-mi-before-fanout.png`,
  and `history-coverage-notice.png`. The selected-node panel and expanded
  textual list are included in the paging and pre-fan-out screenshots.
  Run these nine cases after publishing/building with
  `dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~InstanceDiagramSmokeTests`.
  Durable waits and stale identity responses use the separate
  [Worker-enabled acceptance suite](../Flowbit.BrowserAcceptanceTests/README.md).
  Actual node-retention browser verification still requires an authentically
  aged instance; it remains on the [deployment checklist](../../../docs/deployment.md#instance-diagram-history-deployment-checks).
  Neither fresh-stack browser suite covers it. The acceptance README records
  that limitation.
- R9 retains `rich-start-form.png`, `rich-task-form.png`,
  `instance-detail-action.png`, `instance-interrupt-form.png`, and
  `instance-admin-override-form.png`, and E9 retains `variable-form-fields.png`
  (the inspector showing the expanded Form section), at each of their viewports.
- E7 captures `boundary-conversion-before.png` and
  `boundary-conversion-after.png` at both editor viewports, with the populated
  workflow and host selected. These show the service-task inspector and attached
  error boundary before conversion, then the user-task inspector and removed
  boundary/flow afterward; they are suitable for visual comparison.

Successful runs discard traces while keeping TRX results, the run manifest, and
the run logs and diagnostics. A passing body still fails the scenario when uncaught page
errors, unexpected `console.error` messages, or unexpected dialogs were
recorded. Identity cleanup failures are written to `setup.log` and fail a
passing scenario. JWTs and connection credentials are never written to ordinary
diagnostics.

Diagnostics are registered on every context page before navigation. Process
output pumps drain to EOF before closing log files. Scenario timeouts cancel
HTTP/retry work, capture evidence, close the context to interrupt Playwright,
and wait for the body to finish before returning. If work cannot drain within
the teardown bound, the stack is invalidated and stopped; later scenarios
cannot reuse it. A normally drained timeout closes the old context and the
next runtime scenario explicitly establishes its identity again.

## Fixture boundaries

Fixtures live in `Fixtures/` and are documented in
[Fixtures/README.md](Fixtures/README.md): minimal editor definitions plus seven
synchronous runtime definitions (`browser-lifecycle-r1`, `browser-navigation-r2`,
`browser-gateway-r4`, `browser-mi-r5`, `browser-administrative-r7`, `browser-rich-forms-r9`,
`browser-rich-forms-mi-r9`) with their actors, inputs, and expected
states. Checked-in fixture JSON is unchanged; at POST
`WorkflowFixtureClient` suffixes the authored `id` with a unique token so
repeated runs cannot collide. Nothing in the checked-in `examples/` catalog is
modified.

## Troubleshooting

- **Chromium is not installed** — run the `playwright.ps1 install` command
  above; on Linux include `--with-deps`.
- **Published host not found** — publish both hosts first; the fixture never
  builds or publishes from inside a test.
- **Docker unavailable** — the database container cannot start; the run fails
  fast with container startup diagnostics in `setup.log`.
- **A scenario leaves a page open** — teardown stops only processes and
  containers owned by the fixture. Identity cleanup failures are written to
  `setup.log` and fail a passing scenario; the next scenario still clears and
  applies its own identity through `/token`.

## OpenID Connect browser acceptance

The independent `OidcAuthenticationSmokeTests` suite runs the published API and
UI against a disposable PostgreSQL database and a fixture-owned loopback identity
provider. It does not change the ordinary smoke fixture's DevelopmentToken mode,
start a Worker, inject application sessions, or edit database rows. Publish both
hosts using the commands above, then run this command in PowerShell or Bash:

```text
dotnet test Flowbit/tests/Flowbit.BrowserTests/Flowbit.BrowserTests.csproj -c Release --filter FullyQualifiedName~OidcAuthenticationSmokeTests
```

The UI uses HTTPS with a per-run test certificate. Certificate bypass applies only
to the fixture's browser context; production certificate validation is unchanged.
The loopback identity provider exposes real discovery, RSA JWKS, authorization,
code exchange, rotating refresh-token and logout endpoints. Its HTML login form
selects synthetic users; no external identity-provider account or billed service
is required.

- **O1**, with PKCE enabled and disabled, exercises browser redirects and form-post
  callbacks, S256 verifier validation when enabled, two simultaneous users, API
  actor resolution, secure HttpOnly cookies, absence of bearer tokens from browser
  storage and markup, development-route denial and antiforgery logout rejection.
  A second circuit refreshes Alice's tokens while her unsaved editor remains open.
  Keyboard sign-out invalidates her other circuit while Bob remains signed in.
  The editor retains the diagram and exports the unsaved JSON after logout;
  cancelling the browser's unsaved-work prompt keeps the draft open when sign-in
  would leave the editor.
- **O2** rejects tampered callback state, an invalid ID-token nonce, an invalid
  issuer and a callback replay from another browser context. It checks that an
  external return URL resolves to the local overview and that provider refresh
  revocation returns the UI to its sign-in boundary.
- **O3** configures an AI model through the AI models API with the signed-in
  administrator's access token, keeps a real AI response stream open during
  access-token refresh and verifies that the selected model, the `workflow.json`
  progress and the editor remain intact.
  Completing that stream yields a proposal. Signing out during a second stream
  cancels the provider request and clears the assistant while retaining the
  unsaved editor; a new login starts with an empty assistant.
- **O4** places a real HTTPS loopback proxy in front of the HTTP UI. It verifies
  that authorization and logout use the public HTTPS callback URLs, cookies stay
  secure, and a reload and additional tab reuse the authenticated session. The
  proxy drops its live WebSocket connections to exercise genuine Blazor circuit
  reconnection: open filter state survives and a subsequent server-side toggle
  confirms that the circuit is interactive. The proxy forwards original HTTP and
  WebSocket payloads and adds trusted forwarded headers; it never injects
  application or authentication state.

Evidence is saved under `artifacts/browser/oidc/<timestamp>-<mode>-<id>/`:
`manifest.json` records the localhost origins and browser version; successful O1
runs retain desktop editor screenshots at 1440×900, account/inbox screenshots at
1024×768 and 390×844, the exported workflow, protocol outcome counts and console
error/warning files, plus desktop/mobile signed-out pages. O2 retains safe sign-in
failure pages at all three widths and a refresh-revocation screenshot. O3 retains
screenshots during the refreshed stream and after cancellation. O4 records the
public HTTPS and internal HTTP origins, proxy request paths and WebSocket
connection count, plus reconnected and signed-out screenshots. Its deliberate
transport-drop console message is kept separately in
`expected-disconnect-errors.txt`; unexpected console errors still fail the test.
Host stdout/stderr logs cover fixture startup and application
failures. These diagnostics do not record provider credentials or bearer tokens.

JSON export exercises the supported download fallback by disabling the native
File System Access picker in the test browser, matching the ordinary smoke suite.
It does not replace the separate manual native-picker success/cancel checks.
