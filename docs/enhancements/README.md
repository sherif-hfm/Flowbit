# Enhancement backlog

[Documentation home](../index.md) · [BPMN support](../bpmn-support.md) · [Flowbit.Ui guide](../ui-guide.md)

This backlog records candidate new task types, events, integrations, Flowbit.Ui features, and performance work. Most items come from a review on 2026-10-24 of the [supported node types](../bpmn-support.md#supported-node-types), the [unsupported capabilities](../bpmn-support.md#unsupported-capabilities), and every Flowbit.Ui page. A second review the same day reordered the work toward everyday usability, split combined items, corrected effort estimates, and gave every item its dependencies and first release acceptance criteria. Items marked Open are not implemented or scheduled. In-progress items may have implemented behavior with outstanding verification.

Each item has its own page, described in [Item pages](#item-pages).

## Status values

| Status | Meaning |
| --- | --- |
| Not started | The idea is recorded; no plan yet. |
| Planned | The item's **Plan** section is written and agreed. |
| In progress | Implementation has started. |
| Done | The first release acceptance criteria are met, and the change is tested and documented as [AGENTS.md](../../AGENTS.md#mandatory-documentation-maintenance) requires. |

When an item's status changes, update its page and its row below in the same change. When an item is Done, record any later-release work that is still wanted as a new item.

## Effort values

| Effort | Meaning |
| --- | --- |
| S | A contained change in one layer, usually without a migration. |
| M | Spans the engine, API, and UI, or needs a migration. |
| L | A new runtime concept affecting lifecycle, versioning, recovery, and compatibility rules. |

Effort estimates an item's full scope, including later releases; a first release is usually smaller. Estimates are relative and made before planning, and a plan may revise them.

## Recommended order

The order favors improvements people feel in everyday work over new runtime capabilities. Each step is the item's first release.

1. [UI-01 Live instance diagram](ui-01-live-instance-diagram.md): current positions, waiting work, and links, without history. Done.
2. [UI-03 Rich task forms](ui-03-rich-task-forms.md): input controls chosen by data type first, then labels, help text, and fixed options. Done.
3. [UI-04 Task due date and priority](ui-04-task-due-date-and-priority.md): due dates and priorities saved on each work item, with badges, sorting, and filters in My work. Done.
4. [UI-05 Live refresh](ui-05-live-refresh.md): change signals only, independent of webhooks.
5. [UI-07 Version compare](ui-07-version-compare.md)
6. [INT-01 Outbound lifecycle webhooks](int-01-outbound-lifecycle-webhooks.md). Done; its deferred verification was completed in [INT-02](int-02-webhook-verification-follow-ups.md).

### Next tier

Deadline and timer follow-ups, in this order:

1. [EVENT-01 Expression timers](event-01-expression-timers.md). Done.
2. [UI-12 Task escalation](ui-12-task-escalation.md)
3. [EVENT-08 Business calendars](event-08-business-calendars.md) and [EVENT-09 Cron schedules for timer starts](event-09-cron-schedules.md). Both done.

Conditional items:

- [EVENT-02 Message correlation by business key](event-02-message-correlation-by-business-key.md): bring it forward if most adopters embed Flowbit over HTTP rather than using Flowbit.Ui.
- [TASK-01 Call activity](task-01-call-activity.md). Done.
- [TASK-02 External task](task-02-external-task.md): schedule it when a concrete integration case justifies its lifecycle complexity.

Other items are not ranked yet.

## New task types

| ID | Item | Effort | Depends on | Status |
| --- | --- | --- | --- | --- |
| [TASK-01](task-01-call-activity.md) | Call activity (reusable subprocess) | L | None | Done |
| [TASK-02](task-02-external-task.md) | External task for pull-based workers | L | None | Not started |
| [TASK-03](task-03-business-rule-task-decision-table.md) | Business rule task with decision tables | M | None | Not started |
| [TASK-04](task-04-email-and-chat-send.md) | Email and chat send connectors | M | None | Not started |
| [TASK-05](task-05-multi-instance-automatic-activities.md) | Multi-instance service, script, and call activities | L | [TASK-01](task-01-call-activity.md) | Done |
| [TASK-06](task-06-multi-instance-automatic-activities-next.md) | Automatic multi-instance after the first release | L | [TASK-05](task-05-multi-instance-automatic-activities.md) | Not started |

### TASK-05 delivery subtasks

[TASK-05](task-05-multi-instance-automatic-activities.md) is the parent release
plan. Its shared core and three activity plans are separate implementation work
items; **all four are required for the first release, including call activities**.
The first release also includes shared-variable collections, reads and writes,
shared aggregate/error targets, and interrupting/non-interrupting timer and
conditional boundaries on the whole automatic body. TASK-05A owns their snapshot,
publication-conflict, and boundary-lifecycle contracts; conditional predicates
retain the existing instance-only dependency rule. The first release is implemented;
[TASK-06](task-06-multi-instance-automatic-activities-next.md) keeps the deferred scope.
The core owns common contracts, and the parent owns combined validation and
rollout. Update each subtask's status here, in its file, and in the parent's
subtask table together.

| ID | Subtask | Effort | Depends on | Status |
| --- | --- | --- | --- | --- |
| [TASK-05A](task-05a-multi-instance-core.md) | Shared automatic multi-instance core | L | None | Done |
| [TASK-05B](task-05b-multi-instance-service-activities.md) | Multi-instance service activities | M | [TASK-05A](task-05a-multi-instance-core.md) | Done |
| [TASK-05C](task-05c-multi-instance-script-activities.md) | Multi-instance script activities | M | [TASK-05A](task-05a-multi-instance-core.md) | Done |
| [TASK-05D](task-05d-multi-instance-call-activities.md) | Multi-instance call activities | L | [TASK-05A](task-05a-multi-instance-core.md), [TASK-01](task-01-call-activity.md) | Done |

## New events and gateways

| ID | Item | Effort | Depends on | Status |
| --- | --- | --- | --- | --- |
| [EVENT-01](event-01-expression-timers.md) | Expression timers | M | None | Done |
| [EVENT-02](event-02-message-correlation-by-business-key.md) | Message correlation by business key | M | None | Not started |
| [EVENT-03](event-03-event-based-gateway.md) | Event-based gateway | M | None | Not started |
| [EVENT-04](event-04-signal-events.md) | Signal events | L | None | Done |
| [EVENT-05](event-05-error-code-boundaries.md) | HTTP status matching on error boundaries | M | None | Done |
| [EVENT-06](event-06-link-events.md) | Link events | M | None | Done |
| [EVENT-07](event-07-compensation.md) | Compensation | L | None | Not started |
| [EVENT-08](event-08-business-calendars.md) | Business calendars | M–L | [UI-04](ui-04-task-due-date-and-priority.md) | Done |
| [EVENT-09](event-09-cron-schedules.md) | Cron schedules for timer starts | M | None | Done |

### EVENT-04 follow-up subtasks

[EVENT-04](event-04-signal-events.md) is Done. Its later releases are separate items, listed here in the recommended order of implementation. EVENT-04A through EVENT-04G are Done; none of the other open items is scheduled, and each of the others needs its own plan before work starts. Update a subtask's status here, in its file, and in the parent's [later releases](event-04-signal-events.md#later-releases) together.

| ID | Subtask | Effort | Depends on | Status |
| --- | --- | --- | --- | --- |
| [EVENT-04A](event-04a-signal-scope-by-business-key-or-instance.md) | Signal scope by business key or instance | M | [EVENT-04](event-04-signal-events.md) | Done |
| [EVENT-04B](event-04b-signal-throw-and-end-events.md) | Signal throw and end events | L | [EVENT-04](event-04-signal-events.md) | Done |
| [EVENT-04C](event-04c-signal-start-events.md) | Signal start events | M–L | [EVENT-04](event-04-signal-events.md) | Done |
| [EVENT-04D](event-04d-webhook-events-for-signal-broadcasts.md) | Webhook events for signal broadcasts | M | [EVENT-04](event-04-signal-events.md), [INT-01](int-01-outbound-lifecycle-webhooks.md) | Done |
| [EVENT-04E](event-04e-signal-broadcast-expiry.md) | Signal broadcast expiry | M | [EVENT-04](event-04-signal-events.md) | Done |
| [EVENT-04F](event-04f-signal-catalog.md) | Signal catalog with payload contracts and permissions | M–L | [EVENT-04](event-04-signal-events.md) | Done |
| [EVENT-04G](event-04g-parallel-signal-delivery.md) | Parallel signal delivery and a higher recipient limit | M | [EVENT-04](event-04-signal-events.md) | Done |
| [EVENT-04H](event-04h-expression-signal-names.md) | Expression signal names | M | [EVENT-04](event-04-signal-events.md) | Not started |
| [EVENT-04I](event-04i-signal-boundaries-on-multi-instance-bodies.md) | Signal boundaries on multi-instance bodies | M | [EVENT-04](event-04-signal-events.md), [TASK-05](task-05-multi-instance-automatic-activities.md) | Not started |
| [EVENT-04J](event-04j-shared-variables-in-signal-mappings.md) | Shared variables in signal mappings | M | [EVENT-04](event-04-signal-events.md) | Not started |
| [EVENT-04K](event-04k-rename-managed-api-clients.md) | A general name for managed API clients | M | [EVENT-04](event-04-signal-events.md) | Not started |

The reasons for the order:

- **EVENT-04A first.** It is the smallest item with everyday value, it changes no engine lifecycle, and the scope it adds is one a throw event will want to author.
- **EVENT-04B, then EVENT-04C.** They complete the signal events. The throw comes first because it reuses the existing broadcast, while a start needs a recipient that is not an instance. Plan the start with the throw in view: a workflow that throws the signal that starts it needs a guard.
- **EVENT-04D and EVENT-04E.** Both are small, and both matter more once workflows throw signals themselves and no caller waits for the result.
- **EVENT-04G to EVENT-04K.** Each waits for a concrete need: parallel delivery for measured delivery times, expression names for a case the business-key scope does not cover, and the last three for a first request.

Signal catches behind an event-based gateway stay with [EVENT-03](event-03-event-based-gateway.md#later-releases).

## Integration

| ID | Item | Effort | Depends on | Status |
| --- | --- | --- | --- | --- |
| [INT-01](int-01-outbound-lifecycle-webhooks.md) | Outbound lifecycle webhooks | L | None | Done |
| [INT-02](int-02-webhook-verification-follow-ups.md) | Webhook verification follow-ups | M–L | [INT-01](int-01-outbound-lifecycle-webhooks.md) | Done |
| [INT-03](int-03-signing-with-an-unreadable-previous-key.md) | Signing with an unreadable previous key | S | [INT-01](int-01-outbound-lifecycle-webhooks.md) | Not started |

## Flowbit.Ui and human work

| ID | Item | Effort | Depends on | Status |
| --- | --- | --- | --- | --- |
| [UI-01](ui-01-live-instance-diagram.md) | Live instance diagram | M | None | Done |
| [UI-02](ui-02-process-analytics-heatmap.md) | Process analytics and heatmap | M | [UI-01](ui-01-live-instance-diagram.md) | Not started |
| [UI-03](ui-03-rich-task-forms.md) | Rich task forms | M | None | Done |
| [UI-04](ui-04-task-due-date-and-priority.md) | Task due date and priority | M | None | Done |
| [UI-05](ui-05-live-refresh.md) | Live refresh | M | None | Not started |
| [UI-06](ui-06-comments-and-attachments.md) | Comments and attachments | M–L | None | Not started |
| [UI-07](ui-07-version-compare.md) | Version compare | M | [UI-01](ui-01-live-instance-diagram.md) | Not started |
| [UI-08](ui-08-editor-test-run.md) | Test run in the editor | L | None | Not started |
| [UI-09](ui-09-saved-views-csv-export.md) | Saved views and CSV export | S | None | Not started |
| [UI-10](ui-10-bulk-task-actions.md) | Bulk task actions in My work | S–M | None | Not started |
| [UI-11](ui-11-localization-rtl.md) | Localization and right-to-left layout | M | None | Not started |
| [UI-12](ui-12-task-escalation.md) | Task escalation | M–L | [UI-04](ui-04-task-due-date-and-priority.md) | Not started |
| [UI-13](ui-13-notification-center.md) | Notification center | M | [INT-01](int-01-outbound-lifecycle-webhooks.md) | Not started |
| [UI-14](ui-14-instance-diagram-history.md) | Instance diagram history | M | [UI-01](ui-01-live-instance-diagram.md) | Done |
| [UI-15](ui-15-form-layout-and-data-options.md) | Form layout, data options, and start-form discovery | M | [UI-03](ui-03-rich-task-forms.md) | Not started |
| [UI-16](ui-16-overdue-work-and-due-date-follow-ups.md) | Overdue work and due-date follow-ups | M | [UI-04](ui-04-task-due-date-and-priority.md) | Not started |

## Performance and capacity

These items come from measurements, recorded in [Capacity planning](../deployment.md#capacity-planning), not from the feature review.

| ID | Item | Effort | Depends on | Status |
| --- | --- | --- | --- | --- |
| [PERF-01](perf-01-throughput-and-worker-capacity.md) | Throughput and Worker capacity | L | None | In progress (phases 1 to 4 implemented, and `user_tasks` vacuumed sooner; phase 5 in progress, steps 1 and 2 done) |

## Documentation housekeeping

| ID | Item | Effort | Depends on | Status |
| --- | --- | --- | --- | --- |
| [DOC-01](doc-01-stale-refactoring-links.md) | Stale links to the removed `docs/refactoring` pages | S | None | Done |

## Item pages

Each item page starts with a field table:

| Field | Meaning |
| --- | --- |
| Status | One of the [status values](#status-values). |
| Category | The kind of change. |
| Effort | One of the [effort values](#effort-values), for the item's full scope. |
| Priority | The item's place in the [recommended order](#recommended-order), its tier, or **Not ranked**. |
| Depends on | Items whose first release must ship before this item's first release can. |
| Related | Optional connections that are not prerequisites. |

The sections that follow are:

- **Summary** and **Why it adds value**.
- **First release acceptance criteria**: a checklist that decides when the item is Done. The criteria are proposals; a plan may revise them.
- **Later releases**: scope deliberately left out of the first release.
- **Current state**: the evidence, with its verification date, for the item's status.
- **Builds on**: existing code and contracts the item can reuse.
- **Open questions** and **Plan**.

## Writing a plan

Before implementing an item, replace the **Plan** placeholder on its page with:

1. Scope and non-goals: confirm or revise the first release acceptance criteria, and decide each open question.
2. Workflow JSON and model changes, with compatibility for older documents in the editor loader and `WorkflowModelMigrator`.
3. Engine, persistence, and migration changes, including lock order, Worker behavior, and version-switch compatibility.
4. API contracts and authorization.
5. Editor and Flowbit.Ui changes.
6. Documentation to update, chosen from the [ownership map](../../AGENTS.md#mandatory-documentation-maintenance).
7. Tests and verification, including [real-browser verification](../../AGENTS.md#mandatory-real-browser-ui-verification) for UI changes.

Skip the parts that do not apply to the item. Then set its status to **Planned** on the item page and in its table row.

## Adding an item

Give a new item the next ID in its category, follow the structure in [Item pages](#item-pages), and add its row to the matching table above.
