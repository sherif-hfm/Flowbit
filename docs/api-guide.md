# Flowbit HTTP API reference

[Documentation home](index.md) · [First workflow](getting-started.md) · [Integration guide](developer-guide.md)

Use this reference to build an HTTP client for the current Flowbit checkout. The API stores versioned workflow definitions, runs instances, exposes actor task inboxes, and provides administrative and operational interfaces. Follow [Getting started](getting-started.md) for an executable PowerShell or Bash tutorial.

All JSON property names below are the wire names. Database identifiers are integers; authored node and sequence-flow IDs are integers inside a definition. Workflow keys are strings. An execution ID identifies one activation or ledger record, not a workflow version. See the [identifier glossary](developer-guide.md).

## Contents

- [HTTP conventions and authentication](#http-conventions-and-authentication)
- [Local authentication and user management](#local-authentication-and-user-management)
- [Errors and concurrency](#errors-and-concurrency)
- [Filtering and pagination](#filtering-and-pagination)
- [Authentication context](#authentication-context)
- [Workflow definitions](#workflow-definitions)
- [AI authoring and read-only validation](#ai-authoring-and-read-only-validation)
- [Instances and messages](#instances-and-messages)
- [Signals](#signals)
- [Signal catalog](#signal-catalog)
- [User tasks](#user-tasks)
- [Multi-instance executions](#multi-instance-executions)
- [Task distribution](#task-distribution)
- [Node execution activity](#node-execution-activity)
- [Jobs and incidents](#jobs-and-incidents)
- [Instance administrative actions](#instance-administrative-actions)
- [Administrative action batches](#administrative-action-batches)
- [Version-change batches](#version-change-batches)
- [Variable-update batches](#variable-update-batches)
- [Delegation](#delegation)
- [Settings](#settings)
- [AI models](#ai-models)
- [Business calendars](#business-calendars)
- [Shared variables](#shared-variables)
- [Shared-variable clients](#shared-variable-clients)
- [Retention](#retention)
- [Lifecycle webhooks](#lifecycle-webhooks)
- [Shared JSON schemas](#shared-json-schemas)
- [Worker operational endpoints](#worker-operational-endpoints)
- [API development endpoints](#api-development-endpoints)

## HTTP conventions and authentication

The examples use `Host: localhost:5017`; replace it with your API origin. Send `Content-Type: application/json` when sending a JSON body. `TOKEN`, client credentials, IDs, timestamps, and sample results are illustrative. Copy IDs, revision numbers, capability flags, and timestamps from actual preceding responses. A successful request may finish automatic routing before it responds, so its representative current node can already be an end event.

With `Authentication:Mode=OpenIdConnect`, the API validates JWT access tokens against trusted discovery/signing keys, expected audience and lifetime, and requires `Authentication:Oidc:RequiredScope` (default `flowbit.api`). OIDC does not issue tokens or accept ID tokens. `Local` provides password login and HS256 tokens using `Authentication:Local:*`; it accepts trusted external usernames without a directory lookup and requires no delegated scope. `DevelopmentToken` retains symmetric `Jwt:Key` validation only in Development. `/token` is available only in DevelopmentToken mode. See [OIDC configuration](openid-connect.md) and [Local authentication](local-authentication.md).

All three modes default to `Username`, then `ClaimTypes.Name` (`http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name`), then `sub` (including mapped `ClaimTypes.NameIdentifier`). Only absent claims fall through; blank, non-string, ambiguous or oversized selected values return `401`. Bare JWT `name`, `preferred_username` and `flowbit_user` are not automatic fallbacks. Database `Authentication.UserIdentityClaim` overrides this chain strictly; a non-default OIDC `NameClaimType` is the next strict override. `GET /api/auth/context` returns the resulting actor and roles.

| Permission name in this reference | Actual authorization |
| --- | --- |
| Bearer | A valid JWT access token, plus the configured API scope in OpenIdConnect mode. Additional actor/task checks are described at the endpoint. |
| Workflow administrator | Bearer plus any role in the comma-separated engine setting `Workflow.RequiredRole`, matched case-insensitively; missing/blank defaults to `admin`. A custom value replaces the default. Administrative-action routes also require a nonblank actor. |
| Settings administrator | Bearer plus `Settings.RequiredRole`, default `admin`. Also manages the AI assistant's models and their keys, business calendars, and the [signal catalog](#signal-catalog). |
| Job operator | Bearer plus `WorkflowJobs.RequiredRole`, default `admin`. |
| Delegation administrator | Bearer plus `Delegation.AdminRoles`, default `admin`, and a nonblank actor identity. |
| Shared-variable administrator | Bearer plus `SharedVariables.RequiredRole`, default `admin`. This is required for JWT reads as well as writes. |
| Task actor | Bearer plus the persisted task/action roles, applicable assignment/claim/delegation rules, and the task's database inbox-visibility predicate. |
| Task assignment manager | Bearer plus an authored workflow `taskAssignmentRoles` match. This does not grant task-action rights. |
| Task role manager | Bearer plus an authored workflow `taskRoleManagementRoles` match. An empty list disables role management. |
| Instance-list reader | Bearer; lists/search restrict workflow versions through `taskAssignmentRoles` or `WorkflowInstances.RequiredRole` (default `admin`). |
| Node-activity reader | Bearer; each exact workflow version is visible through its `taskAssignmentRoles` or `NodeExecution.RequiredRole` (default `admin`). |
| Message client | The target node's configured `X-Client-Id` and `X-Client-Secret`, plus its authored correlation header. These routes do not use bearer authorization. |
| Distributor | Workflow-family `X-Client-Id` and `X-Client-Secret`; this is separate from message-client and shared-variable-client authentication. |
| Shared-variable client | A managed deployment-wide API client with `shared-variables.read` or `shared-variables.write` as required. Send exactly one of each client header. |
| Signal administrator | Bearer plus any role in `Signals.RequiredRole`, default `admin`. Throws, reads, cancels, and retries every signal broadcast and reads the subscription summary; a [signal catalog](#signal-catalog) entry can narrow throwing, cancelling, and retrying its name to its `throwRoles`. |
| Signal client | The same managed API client, with `signals.throw` to throw, cancel, and retry, or `signals.read` to list and read. It sees only the broadcasts it threw, and a catalog entry with `allowClients` false refuses it. Either scope also reads the signal catalog. Send exactly one of each client header. |
| Signal catalog reader | Bearer plus any role in `Settings.RequiredRole`, `Signals.RequiredRole`, or `Workflow.RequiredRole`, or a signal client with `signals.read` or `signals.throw`. Lists and reads [signal catalog](#signal-catalog) entries only. |

Shared-variable and signal routes reject combining bearer and client credentials with `400`. A write scope permits only `PUT /api/shared-variables/{key}/value`; catalog reads require the read scope. Contract creation, metadata/lifecycle changes, history, blockers, and client management require the JWT administrator.

**Integration boundary:** this checkout does not apply a universal tenant/owner filter to every bearer endpoint. Instance detail is a deployment-level read after authentication; instance lists/search separately enforce the workflow-version visibility rule above. Every administrative-action catalog, candidate, batch, and direct instance endpoint requires a nonblank authenticated actor and workflow-administrator permission. Those explicit overrides bypass ordinary task authorization; having the administrator role alone does not bypass personal task APIs or inbox filtering. Actor-scoped inbox and personal task routes retain their own visibility rules; filtering an API request is not an authorization mechanism.

For manual OIDC API testing, the separate **UI-origin** `GET /_info` endpoint
returns the signed-in user's current access token using their UI session cookie.
See [token diagnostics](openid-connect.md#view-your-current-access-token) for its
JSON fields and status behavior. It is not an API route and is not included in the
API OpenAPI document; API requests still require `Authorization: Bearer <accessToken>`.

## Errors and concurrency

The API does not have one universal error envelope. Clients should branch on HTTP status and, when present, the stable `code` field. Treat human-readable `error` text as diagnostics.

| Status | Contract and client behavior |
| --- | --- |
| `200`, `201`, `202`, `204` | Successful read/mutation, created resource, accepted durable work, or success without a response body. `201` and `202` endpoints described below set `Location`. A batch `202` means preparation is queued, not that its items have executed; a signal `202` means its recipients are frozen and their deliveries are queued. |
| `400` `search_too_broad` | A [search that did not finish within its time limit](#search-time-limit) returns `{"code":"search_too_broad","error":"The search did not finish within 15 seconds. Narrow it with more filters or a shorter time range, or try again."}`. Nothing was read or changed. Narrow the search, or retry it later. |
| `400` | Domain validation and a request that cannot be bound both return `{"error":"description"}`. For a JSON body that cannot be read, the description gives the cause and the JSON path. Task role/claim/flow mismatches are often domain errors, not `403`. For example, an `errorMatch` listing `"409"` as a string returns `The value has the wrong JSON type. Path: $.definition.flowNodes[3].errorMatch.httpStatusCodes[0]`, and a misspelled selector returns `Unknown property 'httpStatusRangez'.` with its path. Neither names the boundary, because the request never reached validation. One that lists a duplicate status fails validation and names the boundary and host IDs. Text with a null character (U+0000) that would reach the database, in a query parameter, a JSON string or member name, or a value a synchronous script or service response produced, returns `400` with an `error` that names the character, because PostgreSQL can neither store nor search for it. Nothing is written. The response does not say which value held it. |
| `401` | Missing/invalid JWT or machine credentials. JWT middleware may return an empty body; service authentication errors can return `{"error":"description"}`. |
| `403` | Required OIDC API scope or administrator/manager permission missing. Endpoint filters and authorization policies may return an empty body; service-level forbiddance returns an `error` object. A refusal by a [signal catalog](#signal-catalog) entry's rules, on a signal throw, cancel, or retry, returns `{"code":"signal_catalog_forbidden","error":"..."}`, so a client can tell it from a missing permission. |
| `404` | Missing resource, or an intentionally hidden personal-task/node-execution resource. Do not use detail probing to infer task availability. |
| `409` | Stale work, incompatible version/reactivation, optimistic revision mismatch, or a conflict described below. Refresh the resource before deciding whether to retry. |
| `413`, `415` | Request exceeds the endpoint limit, or JSON media type is required. The server/reverse proxy may impose a lower limit. |
| `503` | Webhook key protection is unavailable, so a webhook route that creates, rotates, or uses a signing secret cannot run. `{"error":"description"}` names the configuration to fix; see [lifecycle webhooks](#lifecycle-webhooks). |

Start idempotency is configured on the selected entry node, including its HTTP header name. It is permanently scoped to the stable workflow key across versions and across user/message starts. A committed duplicate returns:

```http
HTTP/1.1 409 Conflict
Location: /api/instances/101
Content-Type: application/json

{"code":"idempotency_conflict","instanceId":101}
```

Message-start business-key conflicts use the same slim shape with `code: "business_key_conflict"`. A user-start business-key conflict uses the middleware shape `{"code":"business_key_conflict","error":"...","existingInstanceId":101}`. Both set `Location`. Business-key uniqueness is independently configured as active-only or permanent; it is not transport idempotency.

For a message catch with `message.deliveryIdempotency: true`, supply its configured delivery header (default `Idempotency-Key`). Authenticated reuse of a committed instance-scoped key returns `409` with `{"code":"...","instanceId":101,"sourceNodeId":4}` and a `Location` header. Do not treat every conflict as a new successful delivery.

Optimistic commands use the exact returned `updatedAt`, `revision`, or `rolePolicyId`, not a client clock. Normal task actions instead re-check active state under database locks: a concurrently completed or cancelled item returns `409`. Role replacement has a specific retry rule: a stale identical replacement is unchanged success; a stale different replacement is `409`. Batch creation and administrative variable updates have their own request idempotency keys; those are distinct from start idempotency.

## Filtering and pagination

Paged JSON responses use `items`, `page`, `pageSize`, `totalCount`, and, on cursor-based surfaces, `nextCursor`. The cursor field is omitted when null; calculate page counts from the count and size if needed. Defaults are page 1 and page size 50, with a maximum of 200. Do not assume all endpoints normalize nonpositive values identically: instance/inbox GET treats a nonpositive page size as 50; most management endpoints clamp it to 1.

Instance lists/search, job/incident lists, and variable-update candidate searches use opaque keyset cursors; pages after the first require the previous response's `nextCursor`. Do not decode or fabricate cursors. Preserve the query and sort while paging. Inbox, task management, distribution, node activity, delegation, and batch audit lists use numbered pages. Job attempts use `cursor` and `pageSize` without a page query parameter.

Repeated GET `var=name:value` filters perform exact case-insensitive comparison against each instance variable's latest scalar value. Multiple filters are AND-combined; object/array values do not match. They are not execution-time variable snapshots.

POST search requests use a typed `variableFilter` over the same current-value projection:

```json
{
  "workflowKey": "purchase-approval",
  "variableFilter": {
    "$and": [
      {"request.region": {"$eqIgnoreCase": "north"}},
      {"amount": {"$gte": 1000}},
      {"tags": {"$contains": "urgent"}}
    ]
  },
  "sort": [{"field": "updatedAt", "direction": "desc"}],
  "includeVariables": true,
  "pageSize": 50
}
```

Logical operators: `$and`, `$or`, `$not`. Comparisons: `$eq`, `$eqIgnoreCase`, `$ne`, `$in`, `$nin`, `$gt`, `$gte`, `$lt`, `$lte`, `$exists`, `$contains`, `$containsAny`, `$containsAll`, `$elemMatch`. Ordinary fields and multiple operators on a field imply AND. Keep logical and ordinary field members in separate nodes. Dotted paths start with the variable name; for literal dots use `{"$field":{"$var":"request.name","$path":["id"],"$eq":"A1"}}`. Array indexes are unsupported; `$elemMatch` correlates predicates within a single array element.

`$eq` is typed and case-sensitive; numeric ranges accept numbers only. Explicit JSON null differs from a missing path; missing values do not match `$ne` or `$nin`. Use `$exists:false` for absence. Filters allow five logical levels, 20 comparison predicates, 100 membership values, and 16 path segments. The five main advanced-search bodies are limited to 64 KiB; batch requests use the separate limits shown below. Unknown operators, regex, raw JSONPath, `$where`, and executable expressions return `400`. Full semantics and examples are in the [runtime search reference](../Flowbit/README.md#advanced-variable-search).

GET sorting uses repeated `sort=field:asc` or `sort=field:desc`; POST uses objects with `field` and `direction`. At most three criteria are accepted. Instance sorts: `id`, `createdAt`, `updatedAt`, default `updatedAt DESC, id DESC`. Inbox sorts include task and instance ID/creation/update fields plus `dueAt` and `priority`, which put tasks without a value last in both directions; the default is `taskUpdatedAt DESC, taskId DESC`. Node-activity sorts and range semantics are listed in its section. An ID tie-breaker makes ordering deterministic; sorting and filters are applied in PostgreSQL before paging.

Object response examples below are **excerpts** when a DTO is large; the linked schema tables enumerate the complete response. Empty-list examples represent a valid search with no matches. Request examples are complete illustrative bodies, but their IDs, credentials, timestamps and authored inputs must match your deployment.

### Search time limit

Ten list and search routes count and page their results under a time limit in PostgreSQL: `GET /api/instances`, `POST /api/instances/search`, `GET /api/instances/inbox`, `POST /api/instances/inbox/search`, `GET /api/user-tasks/manage`, `POST /api/user-tasks/manage/search`, `GET /api/task-distribution/workflows/{workflowKey}/tasks`, `POST /api/task-distribution/workflows/{workflowKey}/tasks/search`, `GET /api/node-executions`, and `POST /api/node-executions/search`. The limit is the API host setting `WorkflowSearch:TimeoutSeconds`, 15 seconds by default; see [deployment configuration](deployment.md#configuration). A search that passes it returns `400`:

```http
HTTP/1.1 400 Bad Request
Content-Type: application/json

{"code":"search_too_broad","error":"The search did not finish within 15 seconds. Narrow it with more filters or a shorter time range, or try again."}
```

Branch on `code`, not on the message. The search changed nothing. Narrow it, for example with a business key, a workflow key, a node, or a shorter time range, or retry it later: a search that finishes on an idle database can pass the limit while the database is busy. Searches narrowed to one instance or business key, and the inbox of an actor's own tasks, stay well inside it. The response and the API's warning hold no filter value. Before this limit a search that ran past the API's 30-second database command timeout returned `500`. Every other request, change, and response of these routes is unchanged, and totals stay exact. See the [developer guide](developer-guide.md#search-limits) for how a client should answer it.

### Consistent reads

A response describes one moment, even when a transition commits while the server is reading it. Instance detail, the instance list and search, task management and task distribution with their searches, and the node-execution search and detail each read one database snapshot. The inbox and its search read their tasks, the latest values of those tasks' instances, and their total in one statement; only the shared-variable values behind their `canAct` flags are read separately. Totals match their pages, and an instance's status, execution positions, variables, and history, a task beside its instance, and a node visit beside its attributed variable writes all come from that same moment.

A command that returns instance detail, such as starting an instance or taking a flow, reads that response in one snapshot after its own commit. When other work on the instance commits first, such as a Worker job the command queued, the response shows the instance after that work.

A response may already be out of date when it arrives, so a client that waits for a state should poll until it appears. Once it appears, the response's other values are from that same moment, not an older one. Separate routes, such as an instance's calls or its [diagram history](#get-apiinstancesiddiagram-history), are separate reads.

## Authentication context

Use the server-resolved context to diagnose identity/role mapping; this endpoint does not mint or refresh a token.

### GET /api/auth/context

Get the server-resolved actor identity and normalized roles.

**Access:** Bearer. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` [ActorContextDto](#schema-actorcontextdto).
**Errors:** `401` Unauthorized; `403` Forbidden (missing OIDC API scope). See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/auth/context HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "user": "reviewer@example.com",
  "roles": [
    "Requester",
    "Reviewer"
  ]
}
```

## Local authentication and user management

These operations require `Authentication:Mode=Local`; deployed account operations require HTTPS. Token/refresh/logout use their supplied credentials without bearer authentication. User/attribute administration requires a role matching dynamic `Users.RequiredRole` (default `admin`). Other authenticated modes return `404` for these routes. See the [complete Local request/response contracts](local-authentication.md#http-contracts), configuration and bootstrap procedure.

Passwords must be supplied but have no minimum/maximum length or character-composition policy. Creation, resets and changes reject missing/empty passwords with `400`; login returns generic `401` for invalid credentials. Standard HTTP request size limits still apply.

| Method and path | Input / result |
|---|---|
| `POST /api/auth/token` | `username`, `password` → token pair with `accessToken`, `tokenType`, `expiresAt`, `refreshToken`, `refreshExpiresAt`, `actor`. |
| `POST /api/auth/refresh` | `refreshToken` → rotated pair with current roles/claims and the original session deadline. |
| `POST /api/auth/logout` | `refreshToken` → `204`; revokes its refresh family. |
| `GET /api/auth/session` | Local bearer with `sid` → active database session's actor; external-only tokens cannot establish a local session. |
| `POST /api/auth/change-password` | Local bearer plus `currentPassword`, `newPassword` → `204`; revokes local sessions. |
| `GET /api/users` | `search`, `active`, `page`, `pageSize` → `PagedResult<LocalUserDto>`; exact SQL count, username/id ordering, default size 50, max 200. |
| `POST /api/users` | `username`, `firstName`, `lastName`, `password`, `isActive`, `roles`, `claims`, `attributes` → `201` profile and Location. |
| `GET /api/users/{id}` | Returns profile without password/hash. |
| `PUT /api/users/{id}` | `firstName`, `lastName`, `roles`, `claims`, `attributes`, `expectedRevision` → updated profile. Username is immutable. |
| `POST /api/users/{id}/status` | `isActive`, `expectedRevision` → updated profile. |
| `POST /api/users/{id}/password` | `newPassword`, `expectedRevision` → `204`; reload for the new revision. |
| `GET /api/user-attributes` | Returns definitions in id order. |
| `POST /api/user-attributes` | `key`, `type`, `label`, `required`, `choices`, `claimType` → `201` definition and Location. |
| `PUT /api/user-attributes/{id}` | Same definition fields plus `expectedRevision` → updated definition. Key/type are immutable. |

Claims are arrays of `{ "type": "team", "value": "one" }`; repeated types are allowed. Attributes are typed JSON objects keyed by definition key. Profiles include `id`, `username`, names, active status, roles, claims, attributes, `revision`, and creation/update timestamps. Definitions include `id`, field configuration and `revision`. Required attributes apply on create/profile edit; older incomplete profiles can still log in. Zero and false satisfy required fields. Reserved token claims and duplicate mapping targets are rejected.

Standard errors include configuration `400`, credentials/session `401`, permission `403`, missing record/mode `404`, duplicate/revision `409`, and per-IP throttling `429`. Local service errors use `{ "code": "...", "error": "..." }`; framework errors may differ. Token/refresh/logout share 30 requests/minute per API process/IP. Deactivation/reset/change revoke refresh sessions, while already issued access tokens remain valid until expiry. Existing workflow permissions and claim allowlists still apply to both local and external tokens.

## Workflow definitions

All operations here require workflow-administrator access except `message-start`, which authenticates the configured message client. The two `timer-schedules` routes are read-only authoring help for cron timer starts. Definition JSON is a versioned immutable snapshot. POST with an existing model `id` and PUT both create new version rows; neither mutates a running version. Multiple versions can be published, but only one is the default for key-based starts. Publication of durable features requires the configured Worker deployment capability. Publishing a version, creating or updating one with `publish: true`, and setting a default also return `400` when a signal throw or end event names, in its scope, a workflow family that has no definition, such as `Signal end event #3 throws to workflow 'shipping', which has no definition.`; a draft saves without that check. A definition whose signal events use names with a [signal catalog](#signal-catalog) entry is checked against those entries: every save, drafts included, returns `400` for an archived name, a payload member or mapping path that is not a field, or a type that does not fit, and publication, including create or update with `publish: true` and setting a default, also for an incomplete fit, a throw the entry does not let workflows make, or, when `Signals.CatalogMode` is `required`, a name without an entry. The error is the first problem; see [signal catalog checks](node-reference.md#signal-catalog-checks). Definition deletion returns `409` when runtime state or retained audit references the version; it does not detach existing instances from their definition.

### GET /api/workflows

Lists the latest versions of all workflow definitions.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` array of [WorkflowSummaryDto](#schema-workflowsummarydto).
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/workflows HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### POST /api/workflows

Creates the next version in the workflow-key family.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateWorkflowRequest](#schema-createworkflowrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `201` [WorkflowDetailDto](#schema-workflowdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/workflows HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{"definition":{"id":"example-api-approval","name":"API approval example","initialEventId":1,"lanes":[{"id":1,"name":"Operations","x":30,"y":30,"w":1000,"h":350}],"variables":[],"flowNodes":[{"id":1,"type":"startEvent","name":"Start","laneId":1,"x":100,"y":180,"roles":["Requester"],"variables":[{"id":1,"name":"requestReference","dataType":"string","required":true}]},{"id":2,"type":"userTask","name":"Review","laneId":1,"x":350,"y":180,"roles":["Reviewer"],"requiresClaim":true},{"id":3,"type":"endEvent","name":"Approved","laneId":1,"x":750,"y":180}],"sequenceFlows":[{"id":101,"name":"Open review","sourceRef":1,"targetRef":2},{"id":201,"name":"Approve","sourceRef":2,"targetRef":3,"roles":["Reviewer"],"variables":[{"id":2,"name":"reviewNote","dataType":"string","required":true}]}]},"publish":false}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 201 Created
Location: /api/workflows/11
Content-Type: application/json

{
  "id": 11,
  "name": "API approval example",
  "workflowKey": "example-api-approval",
  "version": 1,
  "isPublished": false,
  "isDefault": false,
  "createdAt": "2026-09-09T10:00:00Z"
}
```

### GET /api/workflows/{workflowKey}/versions

Lists all versions of a workflow definition identified by its workflow key.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | The stable cross-version key identifying the workflow. |

**Body:** none.

**Success:** `200` array of [WorkflowSummaryDto](#schema-workflowsummarydto).
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/workflows/example-api-approval/versions HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### GET /api/workflows/{id}

Retrieves a specific workflow definition version by its database ID.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow definition version. |

**Body:** none.

**Success:** `200` [WorkflowDetailDto](#schema-workflowdetaildto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/workflows/11 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 11,
  "name": "API approval example",
  "workflowKey": "example-api-approval",
  "version": 1,
  "isPublished": false,
  "isDefault": false,
  "createdAt": "2026-09-09T10:00:00Z"
}
```

### PUT /api/workflows/{id}

Creates a new version of an existing workflow definition.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow version to base the update on. |

**JSON body:** [UpdateWorkflowRequest](#schema-updateworkflowrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [WorkflowDetailDto](#schema-workflowdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/workflows/11 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{"definition":{"id":"example-api-approval","name":"API approval example","initialEventId":1,"lanes":[{"id":1,"name":"Operations","x":30,"y":30,"w":1000,"h":350}],"variables":[],"flowNodes":[{"id":1,"type":"startEvent","name":"Start","laneId":1,"x":100,"y":180,"roles":["Requester"],"variables":[{"id":1,"name":"requestReference","dataType":"string","required":true}]},{"id":2,"type":"userTask","name":"Review","laneId":1,"x":350,"y":180,"roles":["Reviewer"],"requiresClaim":true},{"id":3,"type":"endEvent","name":"Approved","laneId":1,"x":750,"y":180}],"sequenceFlows":[{"id":101,"name":"Open review","sourceRef":1,"targetRef":2},{"id":201,"name":"Approve","sourceRef":2,"targetRef":3,"roles":["Reviewer"],"variables":[{"id":2,"name":"reviewNote","dataType":"string","required":true}]}]},"publish":false}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 12,
  "name": "API approval example",
  "workflowKey": "example-api-approval",
  "version": 2,
  "isPublished": false,
  "isDefault": false,
  "createdAt": "2026-09-09T10:00:00Z"
}
```

### DELETE /api/workflows/{id}

Deletes a specific version of a workflow definition.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow version to delete. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Retained runtime or audit references prevent deletion. See [error envelopes](#errors-and-concurrency) and the family rules above.

No request body. Retained runtime/audit references block deletion with 409, and so does a signal delivery still pending for the version, whose delivery job the deletion would remove; choose unpublish when the intent is to stop future starts.

```http
DELETE /api/workflows/11 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response:

```http
HTTP/1.1 204 No Content
```

### POST /api/workflows/{id}/publish

Publishes a specific version of a workflow definition, making it available for starting new instances.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow version to publish. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `400` Publication/domain validation failure; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

No request body. Publication validates configured deployment support; domain failures can return 400 beyond the declared response metadata.

```http
POST /api/workflows/11/publish HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response:

```http
HTTP/1.1 204 No Content
```

### POST /api/workflows/{id}/unpublish

Unpublishes a specific version of a workflow definition, making it unavailable for starting new instances.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow version to unpublish. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

No request body. A default version cannot be unpublished; select another published default first.

```http
POST /api/workflows/11/unpublish HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response:

```http
HTTP/1.1 204 No Content
```

### POST /api/workflows/{id}/set-default

Sets a specific version as the default for its workflow key.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow version to set as default. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

No request body. The target must already be published.

```http
POST /api/workflows/11/set-default HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response:

```http
HTTP/1.1 204 No Content
```

### GET /api/workflows/{workflowKey}/callers

Lists the published versions that call a family and whether each passes the contract check. Use it before changing that family's default.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | The family being called. |
| `candidateId` | query | integer (int64) | No | Check against this published version of the family, as set-default would. |
| `deletingId` | query | integer (int64) | No | Check against what would remain after deleting this version, which must be the family's default. A family's first version is its default even as an unpublished draft. |
| `page`, `pageSize` | query | integer (int32) | No | Defaults 1 and 50; `pageSize` is capped at 200. |

**Body:** none.

**Success:** `200` [CallersPreviewDto](#schema-callerspreviewdto).
**Errors:** `400` both selectors together, an unpublished candidate, or a deletion selector that is not the family's default; `401` Unauthorized; `403` Forbidden; `404` a missing or wrong-family version ID. See [error envelopes](#errors-and-concurrency) and the family rules above.

Omitting both selectors checks the current default; a family with no published default, or none at all, returns `noDefault: true`. An allowed deletion checks the actual successor, using the same selection as `DELETE /api/workflows/{id}`; with no successor, `effectiveTargetId` is null, `noDefault` is true, and every caller is unavailable. A default draft previews the same way, so a published version its deletion would promote is the one checked. A blocked deletion has `deletionAllowed: false`, lists its blockers, and checks callers against the unchanged default. Compatibility never blocks a command, and the preview does not promise that the result stays the same until you send one.

```http
GET /api/workflows/manager-approval/callers?candidateId=42&pageSize=25 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "mode": "candidate",
  "effectiveTargetId": 42,
  "effectiveTargetVersion": 4,
  "noDefault": false,
  "deletionBlockers": [],
  "callers": {
    "items": [
      {
        "workflowId": 11,
        "workflowKey": "purchase-request",
        "name": "Purchase request",
        "version": 2,
        "isDefault": true,
        "nodeId": 12,
        "nodeName": "Manager approval",
        "compatible": false,
        "reasonCodes": ["call_target_incompatible"],
        "reasons": ["Call activity #12 target 'manager-approval' start event #1 does not declare input 'amount'."]
      }
    ],
    "page": 1,
    "pageSize": 25,
    "totalCount": 1
  }
}
```

### POST /api/workflows/timer-schedules/preview

Previews the next occurrences of a timer start's [cron schedule](node-reference.md#cron-schedules), which need not be saved. It uses the Worker's grammar, calculator, time-zone checks, and 36,525-day search horizon with this server's time-zone data. It looks up no definition and saves, schedules, or activates nothing, so it works while durable publication is disabled.

**Access:** Workflow administrator (`Workflow.RequiredRole`), as for authoring; the business-calendar `Settings.RequiredRole` does not grant it. See [authentication](#http-conventions-and-authentication).

**JSON body:** [TimerSchedulePreviewRequest](#schema-timerschedulepreviewrequest).

**Success:** `200` [TimerSchedulePreviewDto](#schema-timerschedulepreviewdto).
**Errors:** `400` an invalid expression or zone, a `fromUtc` that is not an explicit UTC timestamp, a `count` outside 1 to 10, or fewer occurrences than requested within the search horizon; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency).

`fromUtc` is exclusive: an occurrence at that instant is not listed. Each row gives the UTC instant and the zone's local time with its numeric offset, so a repeated daylight-saving hour shows two distinct instants. A preview confirms the calculation under current rules; it cannot promise when a Worker will run. Error messages name the field and cause, such as `cron day-of-week value 7 is not allowed; write Sunday as 0.` or `timeZone 'Mars/Olympus' is not an IANA time zone that this server knows, such as Europe/London.`

```http
POST /api/workflows/timer-schedules/preview HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "cron": "0 8 * * 1-5",
  "timeZone": "Europe/London",
  "fromUtc": "2026-11-08T12:00:00Z",
  "count": 5
}
```

Response:

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "cron": "0 8 * * 1-5",
  "timeZone": "Europe/London",
  "fromUtc": "2026-11-08T12:00:00+00:00",
  "occurrences": [
    { "dueAt": "2026-11-09T08:00:00+00:00", "localTime": "2026-11-09T08:00:00+00:00" },
    { "dueAt": "2026-11-10T08:00:00+00:00", "localTime": "2026-11-10T08:00:00+00:00" },
    { "dueAt": "2026-11-11T08:00:00+00:00", "localTime": "2026-11-11T08:00:00+00:00" },
    { "dueAt": "2026-11-12T08:00:00+00:00", "localTime": "2026-11-12T08:00:00+00:00" },
    { "dueAt": "2026-11-13T08:00:00+00:00", "localTime": "2026-11-13T08:00:00+00:00" }
  ]
}
```

### GET /api/workflows/timer-schedules/time-zones

Lists the IANA time-zone ids this server knows, in ordinal order, for suggesting a cron schedule's zone. On Windows hosts the list can be incomplete; the server validates whatever id a definition or preview submits.

**Access:** Workflow administrator (`Workflow.RequiredRole`). See [authentication](#http-conventions-and-authentication).

**Body:** none.

**Success:** `200` array of strings, always including `Etc/UTC`.
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency).

```http
GET /api/workflows/timer-schedules/time-zones HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (excerpt):

```http
HTTP/1.1 200 OK
Content-Type: application/json

["Africa/Abidjan", "America/New_York", "Asia/Tokyo", "Etc/UTC", "Europe/London"]
```

### POST /api/workflows/{workflowKey}/message-start

Starts a new workflow instance by delivering an initial message payload to a system-only message start event.

**Access:** Message client. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | The stable cross-version key identifying the workflow. |
| `startEvent` | query | string | No | Optional exact message-start external ID; repeated values rejected. |
| `X-Client-Id` | header | string | Yes | Configured target-node credential. |
| `X-Client-Secret` | header | string | Yes | Configured target-node credential. |
| `authored correlation header` | header | string | Yes | Use message.headerName with the required value/headerValidation; add the configured idempotency header when enabled. |

**JSON body:** [JsonElement](#schema-jsonelement) (raw message payload; an empty body is also accepted before mapping validation). 

**Success:** `200` [MessageStartAckDto](#schema-messagestartackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/workflows/example-api-approval/message-start?startEvent=START_FROM_MESSAGE HTTP/1.1
Host: localhost:5017
X-Client-Id: example-client
X-Client-Secret: CLIENT_SECRET
X-Correlation-Id: REQ-DEMO-001
Content-Type: application/json

{
  "requestReference": "REQ-DEMO-001",
  "approved": true
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "instanceId": 101,
  "currentNodeId": 2,
  "currentNodeName": "Review",
  "currentNodeExternalId": null,
  "status": "running",
  "createdAt": "2026-09-09T10:00:00Z"
}
```

## AI authoring and read-only validation

These operations use the same **workflow administrator** authorization as definition saves.
They do not save, publish, start instances, run scripts, or call authored service URLs.
Callers never send a provider key: a turn names one of the models a settings administrator configured
through the [AI models](#ai-models) routes, and the API calls that model's endpoint with the key stored for it.
A turn that carries an `X-Flowbit-AI-Key` header is refused with `400 api_key_not_accepted` before generation.
See [AI authoring](ai-authoring.md) for how the assistant works and the portable skill, and
[deployment](deployment.md#ai-authoring-and-local-ocr) for limits and model configuration.

| Method and route | Request | Response |
| --- | --- | --- |
| `GET /api/workflows/ai/models` | No body. | Array of `{id,name}` for the configured models, in order; the first is the assistant's default. Endpoints, provider model names and keys are not returned. Empty when AI authoring is disabled. Discovery does not verify an account or make a billed call. |
| `GET /api/workflows/ai/skill` | No body. | `application/zip`, attachment `flowbit-authoring.zip`, containing the startup-verified package the assistant's documentation comes from. |
| `POST /api/workflows/ai/extract` | `multipart/form-data`: exactly one `file`; optional `forceOcr=true` and `languages=eng`, `ara`, or `eng+ara` (default). | `{fileName,pages:[{page,text,usedOcr,warnings}],warnings}`. Pages are one-based and text remains editable before generation. |
| `POST /api/workflows/ai/turn` | JSON described below. | Buffered `proposal`, `answer`, `invalid`, or `paused` result. |
| `POST /api/workflows/ai/turn/stream` | Same JSON as `/ai/turn`. | `application/x-ndjson` progress and checkpoint frames followed by one `result`, `paused`, or `error` frame. |
| `POST /api/workflows/validate` | Raw canonical workflow JSON, with no wrapper. | Structural validity and separate save/publication readiness, described below. No AI model is called. |

### Turn request

The turn JSON has:

- `modelId`: the `id` of a configured model from `GET /api/workflows/ai/models`. A blank, deleted or unknown id returns `400 unsupported_model`; reload the model list.
- `conversationId`: a stable, non-secret UUID per conversation.
- `message`: the message for the model, sent as typed except that literal credential values of `currentWorkflow` are replaced. Required unless `continue` is true, when it must be empty.
- `continue`: `true` resumes a stopped run without a new message (see below).
- `currentWorkflow`: omit it, or send an empty document, to create a definition; send the editor's diagram to edit it, including an incomplete draft. It must pass the strict canonical parser.
- `snapshotId`: opaque client correlation. The hosted editor compares its current snapshot before accepting an apply; other clients must enforce an equivalent stale-edit check.
- `sources`: `{sourceName,pageNumber,text}` pages. Each page is sent to the model once per conversation.
- `callTargetKeys`: up to 20 distinct workflow keys this workflow may call. Each family's published-default start inputs and declared results reach the model, never values; a family with no published default is reported as such. A blank or repeated key returns `400 invalid_call_target_selection`.
- `sharedVariableKeys`: up to 50 active catalog keys. This additionally requires the existing shared-variable read permission (`SharedVariables.RequiredRole` for JWT callers). Only the selected entries' contracts and descriptions are sent; current values are excluded. Unknown or inactive selections are rejected.
- `state`: the conversation state from the previous result or from the latest checkpoint frame of the same conversation. Omit it to start a new conversation.

The fields of the replaced command-loop engine are refused before generation: a non-empty `history` returns `400 history_unsupported`, and any `checkpoint` returns `409 checkpoint_configuration_changed`. The assistant keeps the conversation in `state` instead. The removed `providerId` field is ignored; a former OpenCode model name in `modelId` is not a configured model id and returns `400 unsupported_model`.

```http
POST /api/workflows/ai/turn HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{"modelId":"5d0c7b3e1f2a4c6e8b9d0a1b2c3d4e5f","conversationId":"0f8fad5b-d9cb-469f-a165-70867728950e","message":"Employees submit a purchase request; their manager approves or rejects it.","snapshotId":"editor-1"}
```

### Turn result

The result has `kind`, `message`, nullable `definition`, `validation`, echoed `snapshotId`, `contractHash`, and optional `code`, `openQuestions`, `state` and `run`.

- **`proposal`**: `definition` is canonical `WorkflowModel` JSON that passed Flowbit validation, laid out, with credentials restored. `message` is the model's final text and `openQuestions` the text of the `open-questions.md` it wrote. Applying it is a separate user action; generation never changes the editor or a saved definition.
- **`answer`**: the model replied without changing an existing workflow. There is no definition.
- **`invalid`**: no valid workflow after the host's follow-ups. `code` is `invalid_workflow` (`validation.errors` lists the remaining problems as `code at path (where): message`), `not_saved`, or `workflow_too_large`. There is no definition; the conversation can continue with the next message.
- **`paused`**: the run stopped. `code` is `run_budget`, `authoring_timeout`, `provider_truncated`, `provider_auth`, `provider_quota`, `provider_throttled`, `provider_unavailable`, `provider_context`, `provider_refusal`, `provider_invalid_response`, or `authoring_interrupted`. Resume with `continue: true` after fixing the cause where needed.

Only `kind: "proposal"` with a valid definition may be offered for application.

`state` is `{format,data,canContinue,messages,workflowNodes,workflowFlows}`. `data` is opaque, compressed and base64-encoded; send the object back unchanged. It never contains the provider key or credential values, but it contains the conversation, the documentation read, and the workflow with credential placeholders, so treat it as confidential and do not log it. The API treats returned state as untrusted:

- An invalid, forged or oversized state returns `400 invalid_state`.
- State that would exceed its size limit returns `413 state_too_large`.
- State from another configured model, or from a model whose endpoint, provider model name or reasoning effort changed since, returns `409 checkpoint_configuration_changed`. Replacing only a model's key keeps the state usable.

There is no server-side conversation store, and any API replica can continue a conversation.

`continue: true` requires the state's `canContinue` (otherwise `409 nothing_to_continue`) and the same `currentWorkflow` the stopped run had (otherwise `409 stale_checkpoint`). The resumed run receives fresh limits.

`run` has `providerCalls`, `maxProviderCalls`, `inputTokens`, `cachedInputTokens`, `outputTokens`, `usageEstimated` (true when a response omitted its usage, so totals are lower bounds), `elapsedSeconds`, `nudges`, `workflowNodes`, `workflowFlows`, `reasoningEffort`, `promptFingerprint` and `docsFingerprint`. It is not a billing receipt and contains no prompts, provider keys, or private reasoning.

### Stream frames

Every frame has `version` (`2`), `runId`, a monotonically increasing `sequence`, and `type`. Optional fields are `stage`, `message`, `code`, `result`, `run`, and `state`.

- **`checkpoint`** starts every model call and carries `state`. Keep the latest one.
- **`progress`** stages are `starting`, `model` (sent every 60 seconds while a model call runs), `validating`, and `nudge`.
- **`result`** carries a `proposal`, `answer`, or `invalid` response.
- **`paused`** carries a paused response with its `code` and `state`.
- **`error`** carries a sanitized `code` and `message`; state from earlier checkpoint frames remains usable.

Once response headers have started, errors use terminal frames instead of changing the HTTP status; before streaming starts, ordinary JSON HTTP failures apply. Frames are bounded to 8 MiB and a run to 256 frames. Stream termination without a terminal frame is an interruption, never success. A client can resume from its last checkpoint state with `continue: true` after cancellation or a disconnect, but must recheck its editor snapshot first.

### Validation

Validation returns `{isValid,errors,warnings,canSave,canPublish,saveBlockers,publicationBlockers}`.
The service strictly parses, validates authored configuration, normalizes, validates
the normalized definition, and checks read-only prerequisites. `isValid` concerns
structure and authored rules. A structurally valid draft can still have missing
shared-catalog entries, durability configuration, or other setup blockers. A signal
throw or end event that names a workflow family without a definition is a
publication blocker, never a save blocker, so two drafts that throw to each other
can both be saved. Every [signal catalog](#signal-catalog) problem is listed, not
only the first: an archived name, a member or path that is not a field, and a type
that does not fit are save blockers; the publication rules, including a name
without an entry when `Signals.CatalogMode` is `required`, are publication
blockers. See [signal catalog checks](node-reference.md#signal-catalog-checks). Save and
publication operations re-check their authoritative gates at the time of mutation;
a successful validation is not a reservation or permission to bypass them.

```http
POST /api/workflows/validate HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{"id":"draft-review","name":"Review","lanes":[],"flowNodes":[],"sequenceFlows":[],"variables":[]}
```

This deliberately incomplete definition returns validation errors without creating a
version. Transport-invalid JSON returns `400`.

### Limits and errors

| Limit | Value |
| --- | --- |
| Validation body | 2 MiB |
| Turn body | 12 MiB (a turn carries the conversation state) |
| Workflow | 2 MiB by default |
| Extraction | 20 MiB, 100 pages and 200,000 characters by default |

Exceeding a limit rejects the input rather than silently truncating it.
Scanned pages require the configured local OCR executables; mixed PDFs retain text
extraction on readable pages. OCR warnings must be reviewed, especially Arabic,
handwriting, and diagrams. `forceOcr` retries the whole document using OCR.

Failures before a run starts use `{code,error}` with sanitized diagnostics:

| Status | Meaning |
| --- | --- |
| `400` | Invalid input, including `invalid_request`, `unsupported_model`, `api_key_not_accepted`, `invalid_state`, `invalid_current_workflow` and `history_unsupported` |
| `401` | Missing or expired Flowbit bearer authorization |
| `403` | Authorization |
| `409` | `checkpoint_configuration_changed`, `stale_checkpoint`, `nothing_to_continue` |
| `413` | Size: `input_too_large`, `workflow_too_large`, `state_too_large` |
| `415` | Media type |
| `429` | `authoring_busy` |
| `502` | Generation transport |
| `503` | Disabled or misconfigured service: `ai_disabled`, or `provider_configuration` for invalid limits, an invalid stored model list or an unsafe model endpoint |
| `504` | Deadline |

Provider failures during a run do not change the HTTP status. They return HTTP `200` with `kind: "paused"` and a provider code, and never include raw upstream response bodies. Nothing is retried automatically. Cancelling the HTTP request cancels the model call in progress. Turn, validation, and extraction responses set `Cache-Control: no-store`.

## Instances and messages

Start with exactly one of `workflowId` or `workflowKey`. By-key starts resolve the published default; `startEventId` is an authored node ID. Initial input must match the selected start contract. Use `executionPositions` for parallel work rather than assuming `currentNodeId` is the only execution position. Instance list/search is filtered by the immutable definition’s `taskAssignmentRoles` or `WorkflowInstances.RequiredRole` (default `admin`); instance detail is a deployment-level bearer read without that list predicate. Inbox/personal task operations apply actor-specific visibility. Use task-addressed actions in new clients. The instance-addressed flows/claim/unclaim/action routes are compatibility surfaces and return `409` when multiple active user tasks make the address ambiguous.

Message bodies are raw external JSON, not a `{variables:...}` wrapper. `message-start` accepts optional `startEvent`, the exact external ID of a message-start node; repeated selectors fail with `400`. Catch delivery accepts optional case-sensitive `catchEvent`, required when multiple active message waits are ambiguous. Each node defines its own correlation header and typed output mappings. Missing/mismatched correlation or invalid mapping yields `400`; bad client secrets yield `401`. Message payloads default to a 1 MiB deployment limit; empty bodies and JSON null are accepted subject to mappings.

Reactivation and in-place version change require workflow-administrator access. Always preview, inspect blockers/warnings, and submit the returned expected fields plus a reason. Reactivation targets eligible prior top-level ordinary user tasks of completed/cancelled instances; it preserves history, rechecks business-key ownership, and is blocked permanently after instance-owned history has been pruned. A version change requires a compatible published version in the same family and a currently running instance.

`PATCH .../variables` is an administrative raw-JSON operation: it can add instance variables and deliberately bypasses authored types/nullability/NCalc validation. JSON null is a stored value, not deletion. Shared aliases and protected identifiers remain restricted. Writes are atomic, audited, and passed through conditional-event coordination; a variable update can therefore wake or interrupt waiting work.

### PATCH /api/instances/{id}/variables

Administratively add or update variables on one running instance.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UpdateInstanceVariablesRequest](#schema-updateinstancevariablesrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UpdateInstanceVariablesResultDto](#schema-updateinstancevariablesresultdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PATCH /api/instances/101/variables HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "variables": [
    {
      "name": "reviewRequired",
      "value": true
    }
  ],
  "reason": "Correct operational state",
  "idempotencyKey": "variable-update-001"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "operationId": 1101,
  "instanceId": 101,
  "workflowDefinitionId": 11,
  "updatedAt": "2026-09-09T10:00:00Z",
  "variables": [
    {
      "name": "reviewRequired",
      "outcome": "added",
      "variableId": 1201,
      "value": true
    }
  ],
  "warnings": []
}
```

### POST /api/instances

Starts a new workflow instance based on a workflow definition ID or key.

**Access:** Bearer. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `detail` | query | string | No | Optional. If set to 'full', returns the detailed instance DTO instead of the slim version. |

**JSON body:** [StartInstanceRequest](#schema-startinstancerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `201` [StartInstanceResultDto](#schema-startinstanceresultdto); `detail=full` returns [InstanceDetailDto](#schema-instancedetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

Default response is StartInstanceResultDto; detail=full selects InstanceDetailDto. StartEvent roles are enforced, and a start with `callOnly: true` is refused with `400`. A parent can respond waiting at a call before its child exists. Configured idempotency headers cannot be supplied through variables.

```http
POST /api/instances HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "workflowId": 11,
  "workflowKey": null,
  "startEventId": null,
  "variables": {
    "requestReference": "REQ-DEMO-001"
  }
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 201 Created
Location: /api/instances/101
Content-Type: application/json

{
  "id": 101,
  "currentNodeId": 2,
  "currentNodeName": "Review",
  "currentNodeExternalId": null,
  "status": "running",
  "businessKey": null,
  "businessKeyUniqueness": null,
  "startedBy": "reviewer@example.com",
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "executionPositions": [
    {
      "tokenId": 201,
      "nodeId": 2,
      "nodeName": "Review",
      "nodeExternalId": null,
      "nodeType": "userTask",
      "tokenStatus": "active",
      "arrivedViaFlowId": 101,
      "terminationReason": null,
      "userTaskId": 301,
      "multiInstanceExecutionId": null
    }
  ]
}
```

### GET /api/instances

Lists workflow instances matching filter criteria.

**Access:** Instance-list reader. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `status` | query | string | No | Optional. Filter by execution status (`running`, `completed`, `faulted`, `cancelled`). |
| `instanceId` | query | integer (int64) | No | Optional. Filter by unique instance ID. |
| `workflowId` | query | integer (int64) | No | Optional. Filter by specific workflow version ID. |
| `workflowKey` | query | string | No | Optional. Filter by stable cross-version workflow key (spans all versions). |
| `businessKey` | query | string | No | Optional. Exact, case-sensitive business-key match after trimming. |
| `nodeId` | query | integer (int32) | No | Optional. Filter by the ID of the current resting flow node. |
| `nodeExternalId` | query | string | No | Optional. Filter by the external ID of the current resting flow node (case-insensitive). |
| `var` | query | array of string | No | Repeated `var=name:value` filter. Exact, case-insensitive match on an instance variable's latest scalar value. Multiple entries are AND-combined. Array/object variables never match. |
| `sort` | query | array of string | No | Optional. Up to three repeated `sort=field:direction` clauses. Fields: `id`, `createdAt`, `updatedAt`; directions: `asc`, `desc`. |
| `cursor` | query | string | No | Optional. Opaque keyset cursor returned as `nextCursor` by the preceding page. The cursor is bound to the requested sort order. |
| `includeVariables` | query | boolean | No | When true, each returned item includes a `variables` object containing the latest value for every instance variable. Defaults to false. |
| `page` | query | integer (int32) | No | Optional display index (default 1). Pages after the first also require cursor. |
| `pageSize` | query | integer (int32) | No | Optional. The number of items per page (default 50, max 200). |

**Body:** none.

**Success:** `200` [PagedResultOfInstanceSummaryDto](#schema-pagedresultofinstancesummarydto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `403` Forbidden (missing OIDC API scope). See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instances?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/instances/search

Search workflow instances with advanced variable predicates.

**Access:** Instance-list reader. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [InstanceSearchRequest](#schema-instancesearchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [PagedResultOfInstanceSummaryDto](#schema-pagedresultofinstancesummarydto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/search HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "workflowKey": "example-api-approval",
  "variableFilter": {
    "requestReference": {
      "$eq": "REQ-DEMO-001"
    }
  },
  "sort": [
    {
      "field": "updatedAt",
      "direction": "desc"
    }
  ],
  "includeVariables": true,
  "pageSize": 50
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/instances/inbox

Retrieves user tasks pending claim or action for the current authenticated actor.

**Access:** Bearer. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `instanceId` | query | integer (int64) | No | Optional. Filter by unique instance ID. |
| `workflowId` | query | integer (int64) | No | Optional. Filter by workflow definition version ID. |
| `workflowKey` | query | string | No | Optional. Filter by stable workflow key (spans all versions). |
| `businessKey` | query | string | No | Optional. Exact, case-sensitive business-key match after trimming. |
| `nodeId` | query | integer (int32) | No | Optional. Filter by flow node ID. |
| `nodeExternalId` | query | string | No | Optional. Filter by flow node external ID (case-insensitive). |
| `dueStatus` | query | array of string | No | Optional. Repeated due status to include: `overdue`, `dueSoon`, `upcoming`, or `none` (no due date), ignoring case. A task matching any listed status is included. |
| `dueFrom` | query | string (date-time) | No | Optional. Inclusive lower bound on the task's `dueAt`; tasks without a due date do not match. |
| `dueTo` | query | string (date-time) | No | Optional. Exclusive upper bound on the task's `dueAt`; must be later than `dueFrom`. |
| `minPriority` | query | integer (int32) | No | Optional. Inclusive minimum task priority; tasks without a priority do not match. |
| `maxPriority` | query | integer (int32) | No | Optional. Inclusive maximum task priority; must not be below `minPriority`. |
| `var` | query | array of string | No | Repeated `var=name:value` filter. Exact, case-insensitive match on an instance variable's latest scalar value. Multiple entries are AND-combined. Array/object variables never match. |
| `sort` | query | array of string | No | Optional. Up to three repeated `sort=field:direction` clauses over task/instance IDs, creation/update timestamps, `dueAt`, and `priority`. |
| `includeVariables` | query | boolean | No | When true, each returned item includes a `variables` object containing the latest value for every instance variable. Defaults to false. |
| `page` | query | integer (int32) | No | Optional. The 1-based page index (default 1). |
| `pageSize` | query | integer (int32) | No | Optional. The number of items per page (default 50, max 200). |

The due-date and priority filters combine with each other and with the other filters, and run in PostgreSQL before counting and paging. `dueStatus` uses the same server time and `UserTasks.DueSoonThreshold` window as the returned items' `dueStatus`.

**Body:** none.

**Success:** `200` [PagedResultOfInboxItemDto](#schema-pagedresultofinboxitemdto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit), including an unknown `dueStatus`, `dueFrom` not earlier than `dueTo`, or `minPriority` above `maxPriority`; `401` Unauthorized; `403` Forbidden (missing OIDC API scope). See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instances/inbox?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/instances/inbox/search

Search the actor inbox with advanced variable predicates.

**Access:** Bearer. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [InboxSearchRequest](#schema-inboxsearchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [PagedResultOfInboxItemDto](#schema-pagedresultofinboxitemdto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/inbox/search HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "workflowKey": "example-api-approval",
  "variableFilter": {
    "requestReference": {
      "$eq": "REQ-DEMO-001"
    }
  },
  "sort": [
    {
      "field": "taskUpdatedAt",
      "direction": "desc"
    }
  ],
  "includeVariables": true,
  "page": 1,
  "pageSize": 50
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/instances/{id}

Retrieves full structural and execution details of a specific workflow instance.

**Access:** Bearer. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow instance. |

**Body:** none.

**Success:** `200` [InstanceDetailDto](#schema-instancedetaildto).
**Errors:** `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

This is an authenticated deployment-level detail read, not a personal-task visibility check.

Each history row may include `actorClaims`, a snapshot of the actual actor's selected JWT claims, separate from the business `payload`. Claim names map to arrays of strings, including repeated values. `null` or an absent property means not recorded; `{}` means capture was enabled but no selected claim was present. These values have the same access boundary as instance detail; select suitable claims through [audit configuration](deployment.md#selected-claim-audit).

A history row's `note` names the kind of step. A token that enters a [link throw event](node-reference.md#intermediatelinkthrowevent) records a `linkThrow` row from the throw to its link catch event, with null `sequenceFlowId`; the catch's own step records a `linkCatch` row from the catch to the node its outgoing flow reaches, also with null `sequenceFlowId`, as other automatic steps have. A delivered [signal](#signals) records a `signalReceived` row from the signal catch or signal boundary to the next node, performed by the fixed actor `signal`; its `payload` holds `broadcastId`, `signalName`, `subscriptionId`, `eventNodeId`, `eventKind` (`catch` or `boundary`), `hostTokenId` (the catch's token, or the boundary's host token), `cancelActivity`, `thrownBy`, and `thrownByKind`, never the signal's payload; a signal that a workflow threw adds `thrownByInstanceId` and `thrownByNodeId`. For a non-interrupting boundary the row belongs to the new branch's token. A [signal throw event](node-reference.md#intermediatesignalthrowevent) records its throw on the row of its advance to the next node, and a [signal end event](node-reference.md#signalendevent) on an additional row from the end event to itself, both with note `signalThrown`, performed by the step's actor, with no action ID; the `payload` holds `broadcastId`, `signalName`, `eventNodeId`, `eventKind` (`throw` or `end`), `scopeKind`, `workflowKey` (the target family, null for all workflows), and `recipientCount`, never a business key or a payload value, plus `startCount`, the families it starts. The throw's outgoing flow records flow evidence of kind `signalThrown`. An instance a [signal start](node-reference.md#signalstartevent) creates begins with a `signalReceived` row from the start event to itself, performed by `signal`, whose `payload` holds `broadcastId`, `signalName`, `deliveryId`, `eventNodeId`, `eventKind` `start`, `thrownBy`, and `thrownByKind`, with `thrownByInstanceId` and `thrownByNodeId` when a workflow threw it; the row that leaves the start event has note `signalStart`, which is also the traversal kind of its flow.

`signalSubscriptions` lists the instance's active signal waits, at most 50, with `signalSubscriptionCount` giving the total: one for each token waiting at a signal catch, and one for each signal boundary armed on an active host, with the host's node ID in `attachedToNodeId` and the boundary's `cancelActivity`. Both are empty for a definition without signal events.

```http
GET /api/instances/101 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "workflow": {
    "id": 11,
    "workflowKey": "example-api-approval",
    "name": "API approval example",
    "version": 1,
    "isPublished": true,
    "isDefault": true
  },
  "status": "running",
  "currentNodeId": 2,
  "currentNodeName": "Review",
  "businessKey": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### GET /api/instances/{id}/diagram-history

Returns the recorded diagram path for the instance's **current exact workflow
definition**, across all retained runs. This is a grouped summary, not a page of
node executions and not a reconstruction from the History table.

**Access:** the same authenticated deployment-level read and canonical actor
validation as `GET /api/instances/{id}`. No node-activity role is required. Node
execution searches and links retain their separate [read policy](#node-execution-activity).

**Parameters:** `id` is the instance's int64 database ID. There is no version,
role, paging, or run selector. **Body:** none.

**Success:** `200` [InstanceDiagramHistoryDto](#schema-instancediagramhistorydto), including empty `nodes` and
`flows` when no evidence survives. Empty arrays do not imply complete coverage.
**Errors:** `401` Unauthorized; `403` Forbidden (missing OIDC API scope);
`404` missing instance; invalid actors use the same error handling as detail.
Cancellation and database failures never return truncated counts as success.

| Field | Type | Meaning |
| --- | --- | --- |
| `instanceId` | int64 | Instance identity. |
| `workflowId`, `workflowVersion` | int64, integer | Exact displayed definition and its version. |
| `instanceUpdatedAt` | UTC timestamp | Instance revision read in the same snapshot as the evidence. |
| `asOf` | UTC timestamp | Database snapshot time; not a live-update promise. |
| `scope` | string | Always `currentVersionAllRuns`. |
| `coverage.status` | string | `complete`, `partial`, or `unknown`. Partial takes precedence over unknown. |
| `coverage.reasons` | string array | All applicable reason codes listed below, in deterministic order. |
| `coverage.nodeActivityPrunedAt` | nullable UTC timestamp | First actual node-activity deletion, when known. |
| `nodes` | array of [InstanceDiagramHistoryNodeDto](#schema-instancediagramhistorynodedto) | Unique reached node IDs, sorted numerically. Arrival evidence includes pending work; it does not imply success. |
| `flows` | array of [InstanceDiagramHistoryFlowDto](#schema-instancediagramhistoryflowdto) | Unique flow IDs, sorted numerically, with positive int64 JSON-number counts. |

No workflow JSON, variables, actors, claims, roles, payloads, incidents, or failure
text is included. Reuse the definition already returned by instance detail.

`cutover` means seeded open visits survive from the node-ledger migration;
`nodeActivityPruned` means node-activity retention deleted evidence;
`unmappedEvidence` or `conflictingEvidence` means retained evidence cannot be
attributed confidently to the displayed graph. These reasons make coverage
partial. `legacyCoverageUnknown` means recording from creation could not be
established, and `retentionCategoryUnknown` means older pruning did not identify
which category was removed. `multiInstanceEntryUnrecorded` applies whenever a
flow enters a multi-instance task directly from an async-after node or another
multi-instance task: an entry ending before children exist has no durable visit.
These reasons make otherwise unqualified coverage unknown. `HistoryPrunedAt`
alone does not lower coverage for instances known to have node activity from
creation. See [coverage and migration metadata](database-schema.md#workflow_instances).

Each traversal is counted once. Ordinary sources use the source visit's exit
flow. Async-after and multi-instance sources use the target visit's entry flow;
for multi-instance targets, children are deduplicated by multi-instance execution,
including pending children. Votes and winning-flow decisions are not additional
traversals. A counted incoming traversal marks its target reached even when it
has no retained visit. Null-entry visits mark their node without inventing a flow.

Version changes rebind open visits. An ordinary incoming flow stays on the
version where its source exited; a task carried across the switch is reached on
the new version. Counting always uses the displayed source definition: a rebound
open target contributes its entry only when that displayed source uses
`asyncAfter` or multi-instance counting. Changing a completed source between those
categories can therefore add or omit its pre-switch incoming count. The summary
does not reconstruct another version's source contract. Parent and called-child
instances have separate summaries. Retention can remove workflow history while retaining node activity,
so a summary may show a path absent from the History table.

```http
GET /api/instances/101/diagram-history HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

```json
{
  "instanceId": 101,
  "workflowId": 11,
  "workflowVersion": 1,
  "instanceUpdatedAt": "2026-11-10T07:00:00Z",
  "asOf": "2026-11-10T07:00:01Z",
  "scope": "currentVersionAllRuns",
  "coverage": { "status": "complete", "reasons": [], "nodeActivityPrunedAt": null },
  "nodes": [{ "nodeId": 1 }, { "nodeId": 2 }],
  "flows": [{ "flowId": 101, "traversalCount": 1 }]
}
```

Match `instanceId`, `workflowId`, `workflowVersion`, and `instanceUpdatedAt`
against the displayed detail before applying the summary. Discard mismatches and
refresh the coordinated detail once; sustained churn should offer retry rather
than loop. A client may skip an unchanged poll; explicit refresh/retry, actions,
and identity/version changes must force a new read. The UI's lazy toggle and
coverage notices are described in [the diagram guide](ui-guide.md#read-the-instance-diagram).

### GET /api/instances/{id}/calls

Pages through an instance's direct outgoing calls, newest first. Repeated visits to a node are separate rows, and visits with no child yet are included.

**Access:** Bearer. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the parent instance. |
| `page`, `pageSize` | query | integer (int32) | No | Defaults 1 and 50; `pageSize` is capped at 200. |

**Body:** none.

**Success:** `200` PagedResult of [CallActivityExecutionDto](#schema-callactivityexecutiondto).
**Errors:** `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

This follows the instance-detail read boundary: it is an authenticated deployment-level read, and a relation grants no task, claim, cancellation, or administrative permission. Captured input and output values are never returned, and incident details remain behind the [jobs and incidents](#jobs-and-incidents) permission.

```http
GET /api/instances/101/calls?page=1&pageSize=25 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [
    {
      "invocationId": 7,
      "nodeId": 12,
      "nodeName": "Manager approval",
      "state": "running",
      "capacityReserved": true,
      "childInstanceId": 102,
      "childStatus": "running",
      "openIncidentCount": 0,
      "targetWorkflowKey": "manager-approval",
      "childDefinitionVersion": 3,
      "failureCode": null
    }
  ],
  "page": 1,
  "pageSize": 25,
  "totalCount": 1
}
```

### GET /api/instances/{id}/reactivation

Checks whether a completed or cancelled instance can be reactivated and returns its eligible previously visited user-task targets.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [InstanceReactivationPreviewDto](#schema-instancereactivationpreviewdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instances/101/reactivation HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "instanceId": 101,
  "workflowId": 11,
  "status": "completed",
  "canReactivate": true,
  "targets": [
    {
      "nodeId": 2,
      "nodeName": "Review",
      "nodeExternalId": null,
      "lastVisitedAt": "2026-09-09T10:00:00Z"
    }
  ],
  "blockers": [],
  "warnings": [],
  "expectedUpdatedAt": "2026-09-09T10:00:00Z"
}
```

A target's timer boundaries are activated again by a reactivation. The preview evaluates them against the instance's current variables: a target whose [expression](node-reference.md#expression-schedules) boundary cannot be scheduled is not offered, with blocker code `timer_boundary_unresolvable` when no target remains; a boundary, fixed or expression, whose date is already due adds a `timer_boundary_already_due` warning with the target's `nodeId` and the boundary's id in `stateId`, because it interrupts or fires for the reactivated task as soon as the Worker runs. A commit repeats the assessment, so it refuses a target the preview refused with `409`.

Reactivation makes the instance's version live again, so a version with signal events must fit the [signal catalog](#signal-catalog)'s current entries. When it does not, the preview adds the blocker `signal_catalog_mismatch` whose `message` is the first problem, such as `Signal catch event #2 mapping to 'policyVersion' is number, but the catalog entry of 'claims.policy-changed' defines 'version' as string.` The check applies the save and publication rules of [signal catalog checks](node-reference.md#signal-catalog-checks), but not the `required` mode, because the version was published before. The commit takes the shared locks of the version's signal names before it locks the instance, repeats the check, and refuses with the same blocker; a version without signal events runs no catalog statement.

### POST /api/instances/{id}/reactivation

Atomically creates a fresh user-task activation for an eligible completed or cancelled instance while preserving its prior runtime history. The response's `lastReactivationTokenId` is the new root token: execution positions with it or a later token ID belong to the new run.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [ReactivateInstanceRequest](#schema-reactivateinstancerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [InstanceDetailDto](#schema-instancedetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/101/reactivation HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "targetNodeId": 2,
  "expectedWorkflowId": 11,
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Review corrected request"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "workflow": {
    "id": 11,
    "workflowKey": "example-api-approval",
    "name": "API approval example",
    "version": 1,
    "isPublished": true,
    "isDefault": true
  },
  "status": "running",
  "currentNodeId": 2,
  "currentNodeName": "Review",
  "businessKey": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "lastReactivationTokenId": 205
}
```

### POST /api/instances/{id}/version-change/preview

Checks whether a running instance can move to a published version in the same workflow family.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [PreviewInstanceVersionChangeRequest](#schema-previewinstanceversionchangerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [InstanceVersionChangePreviewDto](#schema-instanceversionchangepreviewdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/101/version-change/preview HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "targetWorkflowId": 12
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "instanceId": 101,
  "direction": "upgrade",
  "compatible": true,
  "blockers": [],
  "warnings": [],
  "expectedSourceWorkflowId": 11,
  "expectedUpdatedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/instances/{id}/version-change

Atomically moves a compatible running instance to another published workflow version.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [ChangeInstanceVersionRequest](#schema-changeinstanceversionrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [ChangeInstanceVersionResultDto](#schema-changeinstanceversionresultdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/101/version-change HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "targetWorkflowId": 12,
  "expectedSourceWorkflowId": 11,
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Adopt compatible definition version"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "instance": {
    "id": 101,
    "workflow": {
      "id": 11,
      "workflowKey": "example-api-approval",
      "name": "API approval example",
      "version": 1,
      "isPublished": true,
      "isDefault": true
    },
    "status": "running",
    "currentNodeId": 2,
    "currentNodeName": "Review",
    "businessKey": null,
    "createdAt": "2026-09-09T10:00:00Z",
    "updatedAt": "2026-09-09T10:00:00Z"
  },
  "versionChange": {
    "id": 1,
    "instanceId": 1,
    "sourceWorkflow": {
      "id": 11,
      "name": "API approval example",
      "workflowKey": "example-api-approval",
      "version": 1,
      "isPublished": false,
      "isDefault": false,
      "createdAt": "2026-09-09T10:00:00Z"
    },
    "targetWorkflow": {
      "id": 11,
      "name": "API approval example",
      "workflowKey": "example-api-approval",
      "version": 1,
      "isPublished": false,
      "isDefault": false,
      "createdAt": "2026-09-09T10:00:00Z"
    },
    "direction": "upgrade",
    "changedBy": null,
    "changedByRoles": [],
    "reason": "example",
    "changedAt": "2026-09-09T10:00:00Z"
  }
}
```

### GET /api/instances/{id}/user-tasks

List user-task work items for an instance, filtered by task status.

**Access:** Task actor; personal task visibility is applied before paging. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `status` | query | string | No | Optional task status (pending, active, completed, cancelled); omission lists all statuses. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfUserTaskDto](#schema-pagedresultofusertaskdto).
**Errors:** standard authentication/transport failures. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instances/101/user-tasks?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/instances/{id}/flows

Lists all sequence flows currently available to be taken from the resting node of a workflow instance.

**Access:** Task actor through legacy instance addressing. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow instance. |

**Body:** none.

**Success:** `200` array of [SequenceFlowModel](#schema-sequenceflowmodel).
**Errors:** `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Stale work or ambiguous legacy work address. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instances/101/flows HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### POST /api/instances/{id}/claim

Claims a userTask within a workflow instance for the current authenticated actor.

A changed claim writes the same `taskClaim` history event as the [task-addressed claim](#post-apiuser-taskstaskidclaim). An unchanged retry writes no additional event.

**Access:** Task actor through legacy instance addressing. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow instance. |

**Body:** none.

**Success:** `200` [InstanceDetailDto](#schema-instancedetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Stale work or ambiguous legacy work address. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/101/claim HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "workflow": {
    "id": 11,
    "workflowKey": "example-api-approval",
    "name": "API approval example",
    "version": 1,
    "isPublished": true,
    "isDefault": true
  },
  "status": "running",
  "currentNodeId": 2,
  "currentNodeName": "Review",
  "businessKey": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/instances/{id}/unclaim

Releases a previously claimed userTask, returning it to the pool of unclaimed tasks.

A changed claim writes the same `taskClaim` history event as the [task-addressed unclaim](#post-apiuser-taskstaskidunclaim). An unchanged retry writes no additional event.

**Access:** Task actor through legacy instance addressing. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow instance. |

**Body:** none.

**Success:** `200` [InstanceDetailDto](#schema-instancedetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Stale work or ambiguous legacy work address. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/101/unclaim HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "workflow": {
    "id": 11,
    "workflowKey": "example-api-approval",
    "name": "API approval example",
    "version": 1,
    "isPublished": true,
    "isDefault": true
  },
  "status": "running",
  "currentNodeId": 2,
  "currentNodeName": "Review",
  "businessKey": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/instances/{id}/flows/{flowId}

Executes a transition flow from the current resting node to the next step.

**Access:** Task actor through legacy instance addressing. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow instance. |
| `flowId` | path | integer (int32) | Yes | The unique integer ID of the sequence flow to transition along. |

**JSON body:** [TakeFlowRequest](#schema-takeflowrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [InstanceDetailDto](#schema-instancedetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/101/flows/201 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "variables": {
    "reviewNote": "Approved after review"
  }
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "workflow": {
    "id": 11,
    "workflowKey": "example-api-approval",
    "name": "API approval example",
    "version": 1,
    "isPublished": true,
    "isDefault": true
  },
  "status": "completed",
  "currentNodeId": 3,
  "currentNodeName": "Approved",
  "businessKey": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/instances/{id}/cancel

Cancels an active workflow instance.

**Access:** Bearer plus an authored workflow cancelRoles match. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow instance to cancel. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

No request body. Cancels all active tokens, open work and waits atomically; an empty cancelRoles list does not grant cancellation.

A `204` means this instance is cancelled, not its whole call tree. Its calls settle in the same transaction and its descendants stop accepting new work, so a command on one returns `409`, but they stay `running` until their durable `callCancel` jobs run. See [call another workflow](developer-guide.md#call-another-workflow).

```http
POST /api/instances/101/cancel HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response:

```http
HTTP/1.1 204 No Content
```

### POST /api/instances/{id}/message

Delivers an external system message payload to a workflow instance resting on an intermediate message catch event.

**Access:** Message client. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The database ID of the workflow instance waiting for the message. |
| `catchEvent` | query | string | No | Optional exact, case-sensitive catch-event external ID. It is required when more than one active branch is waiting for a message on the instance. |
| `X-Client-Id` | header | string | Yes | Configured target-node credential. |
| `X-Client-Secret` | header | string | Yes | Configured target-node credential. |
| `authored correlation header` | header | string | Yes | Use message.headerName with the required value/headerValidation; add the configured idempotency header when enabled. |

**JSON body:** [JsonElement](#schema-jsonelement) (raw message payload; an empty body is also accepted before mapping validation). 

**Success:** `200` [MessageDeliveryAckDto](#schema-messagedeliveryackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instances/101/message?catchEvent=WAIT_FOR_APPROVAL HTTP/1.1
Host: localhost:5017
X-Client-Id: example-client
X-Client-Secret: CLIENT_SECRET
X-Correlation-Id: REQ-DEMO-001
Content-Type: application/json

{
  "requestReference": "REQ-DEMO-001",
  "approved": true
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "currentNodeId": 3,
  "currentNodeName": "Approved",
  "currentNodeExternalId": null,
  "status": "completed",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

## Signals

A signal broadcast reaches every [`intermediateSignalCatchEvent`](node-reference.md#intermediatesignalcatchevent) that is waiting for its name when it is thrown, and every [`signalBoundaryEvent`](node-reference.md#signalboundaryevent) with its name whose host is active then, within the throw's scope: one workflow family, the instance with one business key in a family, one instance, or all families. The throw freezes those recipients in one statement and returns at once; the Worker then delivers each recipient in its own transaction. A wait that starts after the throw never receives it. A workflow's [signal throw](node-reference.md#intermediatesignalthrowevent) or [signal end event](node-reference.md#signalendevent) creates the same kind of broadcast inside the throwing instance's transaction, without a request to these routes; the routes below list, read, cancel, and retry it like any other. See [BPMN semantics](bpmn-support.md#signals) and the [integration guide](developer-guide.md#broadcast-signals).

- **Authorization.** A JWT user needs a role from `Signals.RequiredRole` (default `admin`) on every route. A managed API client, created on the [shared-variable client routes](#shared-variable-clients), sends `X-Client-Id` and `X-Client-Secret` and needs `signals.throw` to throw, cancel, and retry, or `signals.read` to list and read broadcasts and deliveries; a client that throws and follows its broadcasts needs both. Sending both a bearer token and client headers returns `400`. A [signal catalog](#signal-catalog) entry can narrow who may throw, cancel, and retry a broadcast of its name, as the next bullet describes; it never narrows reading.
- **Signal catalog.** When the name has a catalog entry, a throw is checked against it inside the throw's transaction: after an `idempotencyKey` replay, so a repeated key returns its broadcast whatever happened to the catalog since, and before the open-broadcast count, so a payload that does not fit is never reported as that limit. The throw takes the shared lock of its name, reads the entry, and refuses with the first problem below; the request hash and the response do not change. Without an entry, a throw behaves as before unless `Signals.CatalogMode` is `required`.

  | Problem | Status | Message |
  | --- | --- | --- |
  | No entry, and [`Signals.CatalogMode`](engine-settings.md#signalscatalogmode) is `required` | `400` | `Signal 'warehouse.product-recall' has no entry in the signal catalog; this deployment requires one.` |
  | The entry is archived | `400` | `Signal 'warehouse.product-recall' is archived in the signal catalog and cannot be thrown.` |
  | A user holds none of the entry's `throwRoles` | `403` | `Throwing signal 'warehouse.product-recall' needs one of the roles its catalog entry lists: recall-manager.` |
  | A client, and the entry's `allowClients` is false | `403` | `Signal 'warehouse.product-recall' cannot be thrown by an API client; its catalog entry does not allow clients.` |
  | A required field is absent or JSON null | `400` | `Signal 'warehouse.product-recall' payload is missing the required field 'reason'.` |
  | An optional field is JSON null | `400` | `Signal 'warehouse.product-recall' payload field 'details' is null; leave out an optional field instead of sending null.` |
  | A field has another type | `400` | `Signal 'warehouse.product-recall' payload field 'skus' must be an array of strings.` |
  | A member is not a field | `400` | `Signal 'warehouse.product-recall' payload member 'reson' is not a field of its catalog entry. Its fields: reason (string), skus (string[]), details (json).` |

  The payload is checked field by field in the entry's order, then member by member in the payload's order. A missing payload counts as an empty object. The contract is closed: an entry without fields accepts only a missing payload or `{}` (`Its fields: none.`). A field accepts exactly the values a typed mapping of its type accepts, a `json` field any value except null. No field may be JSON null, optional ones included: a receiver's mapping refuses null unless its target variable is nullable, so a null that one receiver accepts would fail another's delivery. Leave out an optional field that has no value; a null inside a `json` value is allowed. The type words are `a string`, `a number`, `true or false`, `a date (YYYY-MM-DD)`, `a date and time (ISO-8601)`, and `any JSON value`, or their array forms such as `an array of strings`. Member names are compared exactly, so `Reason` is not the field `reason`. A field list names at most 20 fields and then `, and N more`. No message contains a payload value. A `403` from these rules has the body `{"code":"signal_catalog_forbidden","error":"..."}`; a refusal by the route's authorization policy has no body.
- **Cancel and retry under the catalog.** Retrying a broadcast of a cataloged name follows the throw rules for everyone, its thrower included, because it delivers the payload again: `400` for an archived entry, with the archived message above, and `403` with `Retrying signal ... needs one of the roles its catalog entry lists: ...` or the client message. Cancelling is how a mistake is stopped, so a broadcast's thrower may always cancel it, also after its entry archived the name or changed its roles: a user whose actor identity is its `thrownBy` with `thrownByKind` `user`, or the client whose ID it is with `thrownByKind` `client`. Anyone else needs the entry's throw rules now (`403` with `Cancelling signal ...`), and the archived status does not matter. Both checks read the entry without a lock, after the broadcast is found visible.
- **What a client sees.** A client lists, reads, cancels, and retries only the broadcasts it threw; any other broadcast returns `404`. Its delivery rows carry `resultCode` with a null `resultDescription`, because the engine's message can quote a validation expression of the receiving workflow. When a user cancels a client's broadcast, the client sees `status: "cancelled"` and `cancelledAt`, but `cancelledBy` and `cancellationReason` are null. The subscription summary is for users only.
- **Name.** `name` follows the [signal-name rule](node-reference.md#signal-configuration), and an uppercase letter returns `400` rather than missing its waits.
- **Scope.** A throw states exactly one scope; any other combination returns `400` with a message that names it:

  | Scope | Fields | Recipients |
  | --- | --- | --- |
  | Family | `workflowKey` | Every waiting event with the name in that family. |
  | Business key | `workflowKey` and `businessKey` | The waiting events with the name in the family's instance that has this [business key](node-reference.md#business-key-configuration): at most one running instance, which can wait in several places. |
  | Instance | `instanceId` alone | The waiting events with the name in that instance. The broadcast records the instance's family in `workflowKey`. |
  | All workflows | `allWorkflows: true` | Every waiting event with the name. |

  A blank `workflowKey` or `businessKey` returns `400` instead of reaching more. `businessKey` is trimmed as a start trims it, then compared exactly and case-sensitively, and has at most 300 characters. `400` also answers a `workflowKey` that no workflow definition has, a `businessKey` for a family that has not enabled business keys, and an `instanceId` that no instance has. A scope that matches no waiting event is accepted and completes with no deliveries: no running instance owns the key, or the instance is not waiting for the name or has finished. A repeated `idempotencyKey` returns its broadcast before any of these lookups, so it replays even after the family's last version has been deleted.
- **Paging.** The two list routes take `page` (default 1) and `pageSize` (default 50, clamped to 1-200).
- **Limits.** A payload is an optional JSON object of at most 256 KiB; the throw body is limited to 1 MiB and the cancel and retry bodies to 64 KiB (`413` beyond). A throw that would reach more than `Signals.MaxSubscriptionsPerBroadcast` recipients, waits and starts together (default 10,000, at most 250,000), returns `400` and stores nothing. When `Signals.MaxOpenBroadcasts` broadcasts thrown through the API (default 20, at most 1,000) are still delivering, a throw returns `409`; concurrent throws can pass this soft limit by a few. A broadcast whose `expiresAt` has passed does not count, even while it is still `delivering` because no Worker has settled it yet. Broadcasts that workflows threw do not count toward it; they have their own budget, `Signals.MaxOpenWorkflowBroadcasts`.
- **Expiry.** `expiresAfter` is an optional fixed ISO-8601 duration from 1 second to 365 days: weeks, or days, hours, minutes, and seconds, with optional fractions, such as `PT30S`, `PT10M`, or `P1D`, the grammar of timer durations. Years and months are refused, because their length is not fixed. The database computes `expiresAt` from its own clock when the throw runs, and the response carries it; `createdAt` is the API host's time, so the two can differ from the requested length by the hosts' clock difference, and `expiresAt` is the one to trust. The expiry counts from the throw and includes the time a delivery job waits in the queue and the deliveries before it: one job delivers a workflow definition's recipients one at a time, about 16 to 20 a second on the reference machine, and a definition with many recipients is split, by default, into two jobs that deliver at the same time ([parallel delivery](deployment.md#signal-events)), so size the expiry for the whole broadcast, using `totalDeliveryCount` in the response. A delivery that has not run by `expiresAt` ends as `skipped` with `broadcast_expired`: it writes nothing, a start creates no instance, and the wait stays open for a later signal. A delivery that passed its check before the expiry finishes, so an instance can show a signal received moments after `expiresAt`. Once no delivery is pending, a broadcast whose expiry ended at least one delivery has the status `expired`. Without `expiresAfter` the broadcast never expires and `expiresAt` is null. The first problem returns `400`:

  | Problem | Message |
  | --- | --- |
  | Present and blank | `expiresAfter cannot be blank; omit it for a signal that does not expire.` |
  | Not a fixed duration | `expiresAfter must be a fixed ISO-8601 duration such as PT10M or P1D.` |
  | Outside the range | `expiresAfter must be between 1 second and 365 days.` |

  A well-formed duration too long to compute, such as `P9999999999999999D`, is outside the range. A number, such as `"expiresAfter": 600`, fails binding with the usual `{"error": ...}` body and its path. These checks run before an `idempotencyKey` replays. A broadcast that a workflow throws never expires.
- **Throwers.** `thrownByKind` is `user` or `client` for a throw through these routes, and `instance` for a broadcast a workflow threw. Such a broadcast has `thrownBy` set to the instance ID as text, `thrownByInstanceId`, `thrownByNodeId`, and `thrownByNodeName` naming the throwing instance and event, empty `thrownByRoles`, and no idempotency key. A user with a role from `Signals.RequiredRole` lists, reads, cancels, and retries it as any other; a managed client never sees it (`404`). It outlives its thrower: cancelling the throwing instance does not cancel it.
- **Idempotency.** `idempotencyKey` is optional, trimmed, at most 300 characters, and unique per thrower (user or client). Repeating the same name, scope, and payload with it returns the first broadcast with `200`; the payload is compared as parsed JSON, so whitespace and member order do not matter, and a business key is compared after trimming. The same key with a different request, including another business key, another instance, or another kind of scope, returns `409`. `expiresAfter` is compared by its parsed length, so `PT60S` replays a request sent with `PT1M`; another length, or an expiry where the first request had none, returns `409`. A replay returns the first broadcast with its first `expiresAt`, also when that time has passed; it never extends the expiry. The key can be used again only after retention has removed the broadcast.
- **Outcomes.** A broadcast is `delivering` until no delivery is pending, then `expired` when its expiry ended any delivery, else `completedWithIssues` when any delivery failed, else `completed`; `cancelled` stops its pending deliveries. An `expired` broadcast keeps its delivered, failed, and other skipped deliveries; `skippedCount` includes `expiredCount`, so the four outcome counters still add up to `totalDeliveryCount`. Each change to one of the four finished statuses raises a `signalBroadcast.*` [lifecycle webhook event](developer-guide.md#event-catalog) for subscriptions that list its type, so a receiver need not poll. Each delivery ends once:

| Status | `resultCode` | Meaning |
| --- | --- | --- |
| `delivered` | `caught` | The catch wrote the mapped values and continued. |
| `delivered` | `interrupted` | An interrupting boundary cancelled its host's work, wrote the mapped values, and continued on the boundary's flow. |
| `delivered` | `branched` | A non-interrupting boundary started a new branch with the mapped values; the host and the boundary stay active. |
| `delivered` | `superseded` | The mapped values made a conditional boundary on the catch interrupt it first. |
| `delivered` | `started` | A start created an instance of the family's current published default; `instanceId` names it. |
| `skipped` | `subscription_ended` | The wait ended, or the instance stopped running, between the throw and the delivery. For a start, the family's published default no longer starts on the name. |
| `skipped` | `stale` | The instance changed in a way that makes the delivery obsolete, such as a cancelled call above it. |
| `skipped` | `business_key_conflict` | A start's business key belongs to an instance already; the description names that instance, never the key. |
| `skipped` | `broadcast_expired` | The broadcast's expiry passed before the delivery ran. Nothing was written, no instance was started, and a wait stays open; `attemptCount` is unchanged and `resultDescription` is null. |
| `failed` | `signal_payload_invalid` | The payload failed a typed mapping. Nothing was written and the instance still waits, or no instance was started. |
| `failed` | `signal_delivery_rejected` | Another workflow rule failed after the mapping, such as routing that found no flow, or a start met a conflict. Nothing was written. |
| `failed` | `signal_token_limit` | A non-interrupting boundary's new branch would exceed the instance's `Workflow.Gateway.MaxActiveTokens` active tokens (default 1,000). Nothing was written and the boundary keeps listening. |
| `failed` | `delivery_error` | The delivery failed unexpectedly on the job's final attempt (earlier attempts retry it), or at once because the recipient's durable state is inconsistent. |
| `failed` | `lease_exhausted` | The delivery job's final lease expired. |
| `cancelled` | `broadcast_cancelled` | The broadcast was cancelled first. |

A delivery continues the instance as the fixed system actor `signal`, with no roles or claims. A signal wait or boundary of an instance that has moved to another version is delivered under that version; [version-change preview](#post-apiinstancesidversion-changepreview) reports open signal waits and changed signal boundaries with the codes in [signals and version changes](developer-guide.md#signals-and-version-changes). Delivery jobs have the kind `signalBroadcastDeliver` and appear under [Jobs and incidents](#jobs-and-incidents); a broadcast has one job per workflow definition among its recipients, with the phase `deliver`, or several share jobs with the phase `deliverShare` for a definition with at least twice `Signals.MinDeliveriesPerJob` recipients, and more for each retry. The deliveries of a split definition run in ascending ID within each job, with no order across the jobs.

### POST /api/signal-broadcasts

Throw a signal and queue its deliveries.

**Access:** Signal administrator, or a signal client with `signals.throw`. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [ThrowSignalRequest](#schema-throwsignalrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `202` [SignalBroadcastDetailDto](#schema-signalbroadcastdetaildto) with `Location: /api/signal-broadcasts/{id}`; `200` with the earlier broadcast when `idempotencyKey` replays it.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

A broadcast that finds no waiting event is stored as `completed` with `totalDeliveryCount: 0` and queues no job. A name with a [catalog entry](#signal-catalog) is checked against it before the open-broadcast count: `400` for a payload that does not fit, an archived entry, or, in `required` mode, a name without an entry; `403` with `code` `signal_catalog_forbidden` for a caller the entry does not allow. See the [catalog checks](#signals) above.

```http
POST /api/signal-broadcasts HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "name": "claims.policy-changed",
  "workflowKey": "example-signal-catch-policy-change",
  "payload": { "version": 7, "effectiveDate": "2027-01-01" },
  "idempotencyKey": "policy-7"
}
```

A broadcast to every family sends `"allWorkflows": true` in place of `workflowKey`. To reach only the order with one business key, or only one instance:

```json
{ "name": "warehouse.price-update", "workflowKey": "example-signal-boundaries-recall", "businessKey": "ORD-2001", "payload": { "unitPrice": 12.5 } }
```

```json
{ "name": "warehouse.price-update", "instanceId": 42, "payload": { "unitPrice": 12.5 } }
```

A signal that is useless when it arrives late sets `expiresAfter`; deliveries that have not run ten minutes after the throw are skipped, and the response's `expiresAt` says when that is:

```json
{ "name": "warehouse.product-recall", "workflowKey": "example-signal-boundaries-recall", "payload": { "reason": "Supplier recall" }, "expiresAfter": "PT10M" }
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 202 Accepted
Location: /api/signal-broadcasts/42
Content-Type: application/json

{
  "id": 42,
  "name": "claims.policy-changed",
  "workflowKey": "example-signal-catch-policy-change",
  "allWorkflows": false,
  "businessKey": null,
  "instanceId": null,
  "status": "delivering",
  "totalDeliveryCount": 3,
  "pendingCount": 3,
  "deliveredCount": 0,
  "skippedCount": 0,
  "failedCount": 0,
  "cancelledCount": 0,
  "thrownBy": "admin@example.com",
  "thrownByKind": "user",
  "thrownByRoles": ["admin"],
  "payload": { "version": 7, "effectiveDate": "2027-01-01" },
  "recipientsByWorkflowKey": [{ "workflowKey": "example-signal-catch-policy-change", "count": 3 }],
  "recipientsTruncated": false,
  "cancelledBy": null,
  "cancellationReason": null,
  "createdAt": "2026-11-16T10:00:00Z",
  "updatedAt": "2026-11-16T10:00:00Z",
  "completedAt": null,
  "cancelledAt": null,
  "expiresAt": null,
  "expiredCount": 0
}
```

### GET /api/signal-broadcasts

List broadcasts, newest first, without payloads.

**Access:** Signal administrator, or a signal client with `signals.read`, which sees only its own broadcasts. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `name` | query | string | No | Exact signal name. |
| `workflowKey` | query | string | No | Exact workflow family named by the throw, or the family of the instance it named; broadcasts to all workflows have none. |
| `status` | query | string | No | `delivering`, `completed`, `completedWithIssues`, `expired`, or `cancelled`; another value returns `400`. |
| `thrownByKind` | query | array of string | No | Repeatable: `user`, `client`, or `instance`. Keeps only broadcasts with one of the given thrower kinds; without it every kind is listed. Another value returns `400` with `Unknown thrownByKind 'x'; use user, client, or instance.` |
| `page` | query | integer (int32) | No | Default 1. |
| `pageSize` | query | integer (int32) | No | Default 50; clamped to 1–200. |

**Body:** none.

**Success:** `200` [PagedResultOfSignalBroadcastSummaryDto](#schema-pagedresultofsignalbroadcastsummarydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/signal-broadcasts?name=claims.policy-changed&pageSize=25 HTTP/1.1
Host: localhost:5017
X-Client-Id: policy-service
X-Client-Secret: CLIENT_SECRET
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 25,
  "totalCount": 0
}
```

### GET /api/signal-broadcasts/{id}

Get one broadcast with its counters, payload, and recipients per workflow family.

**Access:** Signal administrator, or a signal client with `signals.read` for a broadcast it threw. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Broadcast ID. |

**Body:** none.

**Success:** `200` [SignalBroadcastDetailDto](#schema-signalbroadcastdetaildto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

Poll this route to follow a broadcast while it is `delivering`.

```http
GET /api/signal-broadcasts/42 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

The response has the shape of the throw response above, with current counters.

### GET /api/signal-broadcasts/{id}/deliveries

List a broadcast's deliveries in ascending ID.

**Access:** Signal administrator, or a signal client with `signals.read` for a broadcast it threw. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Broadcast ID. |
| `status` | query | string | No | `pending`, `delivered`, `skipped`, `failed`, or `cancelled`; another value returns `400`. |
| `instanceId` | query | integer (int64) | No | Only the delivery to this instance, or the start that created it. |
| `kind` | query | string | No | `wait` or `start`; another value returns `400`. |
| `page` | query | integer (int32) | No | Default 1. |
| `pageSize` | query | integer (int32) | No | Default 50; clamped to 1–200. |

**Body:** none.

**Success:** `200` [PagedResultOfSignalDeliveryDto](#schema-pagedresultofsignaldeliverydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/signal-broadcasts/42/deliveries?status=failed HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [
    {
      "id": 901,
      "broadcastId": 42,
      "instanceId": 101,
      "workflowKey": "example-signal-catch-policy-change",
      "workflowDefinitionId": 7,
      "signalNodeId": 2,
      "attachedToNodeId": null,
      "cancelActivity": true,
      "status": "failed",
      "resultCode": "signal_payload_invalid",
      "resultDescription": "Signal catch event #2 output mapping 'policyVersion' ...",
      "attemptCount": 1,
      "createdAt": "2026-11-16T10:00:00Z",
      "updatedAt": "2026-11-16T10:00:02Z",
      "completedAt": "2026-11-16T10:00:02Z"
    }
  ],
  "page": 1,
  "pageSize": 50,
  "totalCount": 1
}
```

### POST /api/signal-broadcasts/{id}/cancel

Cancel a broadcast's pending deliveries.

**Access:** Signal administrator, or a signal client with `signals.throw` for a broadcast it threw. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Broadcast ID. |

**JSON body:** [CancelSignalBroadcastRequest](#schema-cancelsignalbroadcastrequest). Optional.

**Success:** `200` [SignalBroadcastDetailDto](#schema-signalbroadcastdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

The broadcast's thrower may always cancel it. Anyone else, when the name has a [catalog entry](#signal-catalog), needs the entry's throw rules now, or gets `403` with `code` `signal_catalog_forbidden`, for example `Cancelling signal 'warehouse.product-recall' needs one of the roles its catalog entry lists: recall-manager.`; an archived entry does not stop a cancel.

Every pending delivery becomes `cancelled` with `broadcast_cancelled`, and the broadcast becomes `cancelled`. A delivery already in its own transaction finishes normally, and the waits that were not delivered stay subscribed. A broadcast that is still `delivering` can be cancelled whether or not its `expiresAt` has passed; whichever of a cancel and an expiry's settle holds the broadcast's row first decides the status. Repeating the request on a cancelled broadcast changes nothing and returns it; a broadcast that already finished, `expired` included, returns `409`.

```http
POST /api/signal-broadcasts/42/cancel HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "reason": "Wrong policy version"
}
```

The response is the broadcast with `status: "cancelled"` and updated counters.

### POST /api/signal-broadcasts/{id}/retry-failed

Return a broadcast's failed deliveries to pending and queue them again.

**Access:** Signal administrator, or a signal client with `signals.throw` for a broadcast it threw. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Broadcast ID. |

**JSON body:** [RetrySignalDeliveriesRequest](#schema-retrysignaldeliveriesrequest). Required JSON object.

**Success:** `200` [SignalBroadcastDetailDto](#schema-signalbroadcastdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

When the name has a [catalog entry](#signal-catalog), the caller needs its throw rules, its thrower included: an archived entry returns `400` with `Signal 'warehouse.product-recall' is archived in the signal catalog and cannot be thrown.`, and a caller the entry does not allow returns `403` with `code` `signal_catalog_forbidden`, such as `Retrying signal 'warehouse.product-recall' needs one of the roles its catalog entry lists: recall-manager.` These checks run before the broadcast's state is read.

Allowed only for a `completedWithIssues` broadcast, with its current `updatedAt`, before its `expiresAt`. A missing `expectedUpdatedAt` returns `400`; any other status, `expired` included, a stale `expectedUpdatedAt`, or no failed delivery returns `409`. Once the expiry has passed, checked with the database's clock under the broadcast's row lock, the retry returns `409` with `Signal broadcast #57 expired at 2026-11-23T09:10:00Z; its failed deliveries cannot be retried. Throw the signal again to reach the waits that are still open.` and changes nothing. Otherwise the broadcast returns to `delivering` with its original `expiresAt`, so a retried delivery that runs after it ends as `broadcast_expired` and the broadcast finishes as `expired`. Each retried delivery moves to the workflow version its instance runs now, its `workflowDefinitionId` changes to match, and a new `signalBroadcastDeliver` job is queued for each of those versions. So retrying after moving the instances to a version with corrected mappings applies those mappings, and a retry does not depend on the version that was current at the throw, which may since have been deleted. A delivery whose wait has ended meanwhile is skipped.

```http
POST /api/signal-broadcasts/42/retry-failed HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedUpdatedAt": "2026-11-16T10:00:02Z"
}
```

The response is the broadcast with `status: "delivering"` and the retried deliveries counted as pending.

### GET /api/signal-subscriptions/summary

Count the active signal waits by signal name and workflow family, and the families that a signal starts. It writes nothing and takes no lock.

**Access:** Signal administrator only; managed API clients are refused. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `name` | query | string | No | Exact signal name. |
| `workflowKey` | query | string | No | Exact workflow family. |
| `businessKey` | query | string | No | Only the waits of the family's instance with this business key, trimmed and then compared exactly. Requires `workflowKey`. |
| `instanceId` | query | integer (int64) | No | Only the waits of this instance. Not combined with `workflowKey` or `businessKey`. |

A blank value means no filter. `businessKey` without `workflowKey`, `instanceId` with either, an `instanceId` below 1, and a `businessKey` longer than 300 characters return `400`. Unlike a throw, an unknown instance or a family that has not enabled business keys counts nothing instead of returning `400`. A family that only starts on a name is listed with a `count` of 0 and a `startCount` of 1; with `businessKey` or `instanceId`, no start is counted. Rows are ordered by name and family in the database's order, and waits and starts are merged before the list is cut at 200 rows, so every row returned counts both.

**Body:** none.

**Success:** `200` [SignalSubscriptionSummaryDto](#schema-signalsubscriptionsummarydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

The counts describe this moment; a throw counts again when it runs.

```http
GET /api/signal-subscriptions/summary?name=claims.policy-changed HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [
    { "name": "claims.policy-changed", "workflowKey": "example-signal-catch-policy-change", "count": 3, "startCount": 0 }
  ],
  "truncated": false
}
```

## Signal catalog

The signal catalog is a deployment-wide list of signal names. An entry gives a name a description, a closed payload contract of typed fields, and the rules for who may throw it. Saving and publishing a workflow definition, reactivating an instance, and throwing, cancelling, or retrying through the [signal routes](#signals) are checked against a name's entry; running instances, deliveries, starts, and workflows' throws never read the catalog. See [using the signal catalog](developer-guide.md#use-the-signal-catalog) and the definition rules in [signal catalog checks](node-reference.md#signal-catalog-checks).

- **Access.** Signal catalog readers list and read entries: a JWT user with a role from `Settings.RequiredRole`, `Signals.RequiredRole`, or `Workflow.RequiredRole`, or a managed API client with `signals.read` or `signals.throw`, which sends exactly one of each client header; a bearer token with client headers returns `400`. Only settings administrators create, change, archive, and reactivate entries and use the usage, preview, and uncataloged-name routes; clients cannot. Names, contracts, and roles are not secrets.
- **Entry.** An entry has these members; requests use them as listed, and responses add the read-only ones:

  | Member | Rule |
  | --- | --- |
  | `name` | Required on create; the [signal-name rule](node-reference.md#signal-configuration). It is the route key and cannot change. Unique among active and archived entries, compared exactly. |
  | `description` | Optional; trimmed, blank means null; at most 1,000 characters. |
  | `fields` | Optional, at most 100, in the order given: the only members a throw may send. |
  | `fields[].name` | 1 to 100 letters, digits, `_`, or `-`, starting with a letter or `_`; unique ignoring letter case, as payload entry names are. A throw and a mapping path match it exactly. |
  | `fields[].dataType` | `string`, `number`, `boolean`, `date`, `datetime`, or `json`. A `json` field accepts any value and leaves its inside unchecked. |
  | `fields[].isArray`, `fields[].required` | Booleans, default false. A required field must be sent in every throw. No field may be JSON null: a throw leaves out an optional field it has no value for ([why](node-reference.md#signal-catalog-checks)). |
  | `fields[].description` | Optional; trimmed, blank means null; at most 300 characters. |
  | `throwRoles` | Optional; at most 100 roles, each trimmed, nonblank, and at most 300 characters, repeats in another letter case removed. They narrow who may throw, cancel, or retry the name: a user needs a role from `Signals.RequiredRole` **and**, when the list is not empty, one of these. Add each role to `Signals.RequiredRole` as well, or only users who hold both can throw. Empty narrows nothing. |
  | `allowClients` | Default true. Whether managed API clients with `signals.throw` may throw and retry the name; a client's roles are never checked. |
  | `allowWorkflows` | Default true. Whether a published workflow's signal throw or end event may throw the name, checked when a definition is published. Entry roles never apply to workflows. |
  | `status`, `archivedAt` | Response only: `active` or `archived`, and when the entry was archived. |
  | `canThrow` | Response only: whether the caller could throw the name now. For a user: the entry is active, the user holds a role from `Signals.RequiredRole`, and one of `throwRoles` when it lists any. For a client: the entry is active, the client has `signals.throw`, and `allowClients` is true. |
  | `createdAt`, `createdBy`, `updatedAt`, `updatedBy` | Response only. `updatedAt` is the fence that changes send back as `expectedUpdatedAt`. A managed API client gets `createdBy` and `updatedBy` as null: it reads the contract, not which administrators wrote it. |

- **Validation.** Request bodies are strict: an unknown member, such as `alowClients`, or a number for a boolean fails binding with its path. Content is checked before any lock, and the first problem returns `400`:

  | Problem | Message |
  | --- | --- |
  | Name missing or invalid | The [signal-name](node-reference.md#signal-configuration) messages a throw gives. |
  | Description too long | `description can have at most 1000 characters.` |
  | Too many fields | `fields can have at most 100 entries.` |
  | A field is null | `Field 2 cannot be null.` |
  | Field name | `Field 3 name must be 1 to 100 letters, digits, '_', or '-', starting with a letter or '_'.` |
  | Repeated field, ignoring letter case | `Field 'Reason' appears more than once.`, naming the later spelling |
  | Field type | `Field 'reason' dataType must be string, number, boolean, date, datetime, or json.` |
  | Field description | `Field 'reason' description can have at most 300 characters.` |
  | Roles | `throwRoles can have at most 100 roles.`, `A throw role cannot be blank.`, or `A throw role can have at most 300 characters.` |
  | Missing fence on a change | `expectedUpdatedAt is required.` |

  A change (`PUT`) replaces everything but the name, so it must state `fields`, `throwRoles`, `allowClients`, and `allowWorkflows`, with `[]` for no fields or roles: a body that leaves one out fails binding with `Missing required properties: 'allowClients'.` and its path, instead of widening who may throw the name or emptying its contract. `description` may be left out, which removes it. On create, all four may be left out and default to none, none, true, and true.

- **Live versions.** A live version is a published version, or one with a running instance. Creating, changing, or reactivating an entry checks, under the name's exclusive lock, every live version that uses the name against the candidate, at the publication rules of [signal catalog checks](node-reference.md#signal-catalog-checks), only for the signal events that use that name. Another name's problem in the same version never blocks it. The write reads the live versions in pages of 50 and stops once it has found a sixth problem, then refuses with `409`, listing the first five:

  ```text
  Signal catalog entry 'claims.policy-changed' does not fit live workflow versions: example-signal-catch-policy-change v1 (#7): Signal catch event #2 mapping to 'policyVersion' is number, but the catalog entry of 'claims.policy-changed' defines 'version' as string.
  ```

  Each problem is `<workflowKey> v<version> (#<workflowDefinitionId>): <problem>`, at most five, separated by spaces, and when there are more the message ends with `There are more problems; review the entry to see them all.` [`POST /api/signal-catalog/preview`](#post-apisignal-catalogpreview) lists them all. Change the versions first, wait until they are no longer live, or keep the entry compatible: a `json` field and an optional field accept more than a strict field. Drafts that are not live are checked when they are saved again or published. A change that touches only descriptions, roles, or `allowClients` cannot fail the check, which still runs.
- **Archive.** An archived name cannot be thrown through the API or used by a saved definition, in either mode, and cannot be retried; a cancel is not affected. Archiving is refused with `409` while any of these exists, in this order: `Signal catalog entry 'claims.policy-changed' cannot be archived: 1 published workflow version uses it; 1 workflow version with running instances uses it; 1 signal wait is open for it; 1 workflow family starts on it; 1 broadcast of it is still delivering.` Only the reasons that apply are listed, and a count above one reads `use` and `are`, such as `3 published workflow versions use it` and `12 signal waits are open for it`. Archiving an archived entry, or reactivating an active one, returns it unchanged whatever the value of `expectedUpdatedAt`, which must still be sent (`400` without it). Nothing is deleted: an archived name stays reserved, and reactivating it checks the live versions again.
- **Concurrency.** Changes send the exact `updatedAt` last read as `expectedUpdatedAt`. A stale value returns `409` with `Signal catalog entry 'claims.policy-changed' was changed by another request; reload and try again.` Changing an archived entry returns `409` with `Signal catalog entry 'claims.policy-changed' is archived; reactivate it before changing it.` A taken name returns `409` with `Signal catalog entry 'claims.policy-changed' already exists.` Each change logs one information line with the name and the caller.
- **Names in routes.** `{name}` is the exact signal name. A name that breaks the name rule returns `404` from the entry routes. A signal name may end with `.`, and some reverse proxies and URL normalizers remove a trailing dot from a path segment; such names work through Kestrel and through proxies that keep the path as sent. Prefer names that end with a letter or digit.
- **Mode.** [`Signals.CatalogMode`](engine-settings.md#signalscatalogmode) is `optional` by default: names without an entry keep working, and existing requests get the same responses. In `required` mode, publishing a definition that uses a name without an entry, and throwing such a name through the API, return `400`; drafts still save and published definitions keep running. The list and uncataloged-name routes report the mode in effect.
- **Compatibility.** A client that throws a name which gains an entry with `allowClients` false starts to get `403` on throws and retries, and a user without the entry's roles gets `403` on throws, retries, and cancels of other throwers' broadcasts. Before narrowing a name, list its broadcasts with `GET /api/signal-broadcasts?name=...&thrownByKind=user&thrownByKind=client` to see who throws it.

### GET /api/signal-catalog/entries

List entries ordered by name, with the catalog mode in effect and the roles of `Signals.RequiredRole`; a managed API client gets an empty `signalRoles`, because it throws without roles.

**Access:** Signal catalog reader. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `name` | query | string | No | Keeps names that start with this text, compared exactly; trimmed. |
| `status` | query | string | No | `active` or `archived`; without it both are listed. Another value returns `400` with `status must be active or archived.` |
| `page` | query | integer (int32) | No | Default 1. |
| `pageSize` | query | integer (int32) | No | Default 50; clamped to 1–200. |

**Body:** none.

**Success:** `200` [SignalCatalogListDto](#schema-signalcataloglistdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/signal-catalog/entries?status=active&name=warehouse. HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [
    {
      "name": "warehouse.product-recall",
      "description": "A supplier recalled a product. Open orders for it stop.",
      "status": "active",
      "fields": [
        { "name": "reason", "dataType": "string", "isArray": false, "required": true, "description": "Why the product was recalled." },
        { "name": "skus", "dataType": "string", "isArray": true, "required": true, "description": null },
        { "name": "details", "dataType": "json", "isArray": false, "required": false, "description": "Supplier data, passed on unchanged." }
      ],
      "throwRoles": ["recall-manager"],
      "allowClients": false,
      "allowWorkflows": true,
      "canThrow": false,
      "createdAt": "2026-11-24T09:00:00Z",
      "createdBy": "alice",
      "updatedAt": "2026-11-24T09:00:00Z",
      "updatedBy": "alice",
      "archivedAt": null
    }
  ],
  "page": 1,
  "pageSize": 50,
  "totalCount": 1,
  "mode": "optional",
  "signalRoles": ["admin"]
}
```

### GET /api/signal-catalog/entries/{name}

Read one entry, active or archived.

**Access:** Signal catalog reader. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `name` | path | string | Yes | The exact signal name. |

**Body:** none.

**Success:** `200` [SignalCatalogEntryDto](#schema-signalcatalogentrydto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found when the name has no entry. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/signal-catalog/entries/warehouse.product-recall HTTP/1.1
Host: localhost:5017
X-Client-Id: recall-service
X-Client-Secret: CLIENT_SECRET
```

The response is the entry, with `canThrow` computed for the caller.

### POST /api/signal-catalog/entries

Create an entry. It must fit every live version that already uses the name.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateSignalCatalogEntryRequest](#schema-createsignalcatalogentryrequest). At most 1 MiB.

**Success:** `201` [SignalCatalogEntryDto](#schema-signalcatalogentrydto) with `Location: /api/signal-catalog/entries/{name}`.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict for a taken name or live versions that would not fit; `413` Payload Too Large. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/signal-catalog/entries HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "name": "warehouse.product-recall",
  "description": "A supplier recalled a product. Open orders for it stop.",
  "fields": [
    { "name": "reason", "dataType": "string", "required": true, "description": "Why the product was recalled." },
    { "name": "skus", "dataType": "string", "isArray": true, "required": true },
    { "name": "details", "dataType": "json", "description": "Supplier data, passed on unchanged." }
  ],
  "throwRoles": ["recall-manager"],
  "allowClients": false
}
```

The response is the created entry, as in the list example.

### PUT /api/signal-catalog/entries/{name}

Replace an active entry's description, fields, throw roles, and switches. The name cannot change. `fields`, `throwRoles`, `allowClients`, and `allowWorkflows` are required, with `[]` for none, so a body that leaves one out returns `400` (`Missing required properties: ...`) rather than widening who may throw the name; a left-out `description` removes it.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `name` | path | string | Yes | The exact signal name. |

**JSON body:** [UpdateSignalCatalogEntryRequest](#schema-updatesignalcatalogentryrequest). At most 1 MiB.

**Success:** `200` [SignalCatalogEntryDto](#schema-signalcatalogentrydto) with a later `updatedAt`.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict for a stale `expectedUpdatedAt`, an archived entry, or live versions that would not fit; `413` Payload Too Large. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/signal-catalog/entries/warehouse.product-recall HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedUpdatedAt": "2026-11-24T09:00:00Z",
  "description": "A supplier recalled a product. Open orders for it stop.",
  "fields": [
    { "name": "reason", "dataType": "string", "required": true },
    { "name": "skus", "dataType": "string", "isArray": true, "required": true },
    { "name": "details", "dataType": "json" }
  ],
  "throwRoles": ["recall-manager", "warehouse-lead"],
  "allowClients": false
}
```

### POST /api/signal-catalog/entries/{name}/archive

Archive an entry that nothing uses.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `name` | path | string | Yes | The exact signal name. |

**JSON body:** [SignalCatalogLifecycleRequest](#schema-signalcataloglifecyclerequest).

**Success:** `200` [SignalCatalogEntryDto](#schema-signalcatalogentrydto) with `status: "archived"`; an archived entry is returned unchanged.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict for a stale `expectedUpdatedAt` or while something uses the name. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/signal-catalog/entries/warehouse.product-recall/archive HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{ "expectedUpdatedAt": "2026-11-24T09:05:00Z" }
```

Response when a published version uses the name and one of its instances waits for it:

```http
HTTP/1.1 409 Conflict
Content-Type: application/json

{ "error": "Signal catalog entry 'warehouse.product-recall' cannot be archived: 1 published workflow version uses it; 1 workflow version with running instances uses it; 1 signal wait is open for it." }
```

### POST /api/signal-catalog/entries/{name}/reactivate

Make an archived entry active again. Every live version that uses the name must fit it, as for a change.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `name` | path | string | Yes | The exact signal name. |

**JSON body:** [SignalCatalogLifecycleRequest](#schema-signalcataloglifecyclerequest).

**Success:** `200` [SignalCatalogEntryDto](#schema-signalcatalogentrydto) with `status: "active"`; an active entry is returned unchanged.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict for a stale `expectedUpdatedAt` or live versions that would not fit. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/signal-catalog/entries/warehouse.product-recall/reactivate HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{ "expectedUpdatedAt": "2026-11-24T10:00:00Z" }
```

### GET /api/signal-catalog/entries/{name}/usage

Count what uses a name, which are the five things that block archiving it, and page the workflow versions that use it. Writes nothing and takes no lock.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `name` | path | string | Yes | The exact signal name. |
| `page` | query | integer (int32) | No | Default 1; the page of `versions`. |
| `pageSize` | query | integer (int32) | No | Default 50; clamped to 1–200. |

**Body:** none.

**Success:** `200` [SignalCatalogUsageDto](#schema-signalcatalogusagedto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found when the name has no entry. See [error envelopes](#errors-and-concurrency) and the family rules above.

`versions` lists every version that uses the name, drafts included, newest first, with the signal events that use it. The counts are those that block archiving: published versions, versions with a running instance, open signal waits, families whose published default starts on the name, and broadcasts of it still delivering.

```http
GET /api/signal-catalog/entries/warehouse.product-recall/usage HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example:

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "name": "warehouse.product-recall",
  "publishedVersionCount": 1,
  "runningVersionCount": 1,
  "activeWaitCount": 2,
  "startingFamilyCount": 0,
  "deliveringBroadcastCount": 0,
  "versions": {
    "items": [
      { "workflowDefinitionId": 12, "workflowKey": "example-signal-boundaries-recall", "workflowName": "Signal Example 02 - Recall and Price Updates on a Shipment", "version": 1, "isPublished": true, "nodeIds": [3] }
    ],
    "page": 1,
    "pageSize": 50,
    "totalCount": 1
  }
}
```

### POST /api/signal-catalog/preview

Check a candidate entry against the live versions that use its name, without a lock and without writing. Use it before a create, change, or reactivation, which refuse any problem it lists.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateSignalCatalogEntryRequest](#schema-createsignalcatalogentryrequest): the entry as it would be, name included. At most 1 MiB. Its content is validated as a create's is.

**Success:** `200` [SignalCatalogImpactDto](#schema-signalcatalogimpactdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `413` Payload Too Large. See [error envelopes](#errors-and-concurrency) and the family rules above.

The problems are in version and node order, at most 200, with `truncated` when there are more. An empty list with `truncated: false` means that the write would pass the check now; it can still be refused if a version changes in between.

```http
POST /api/signal-catalog/preview HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "name": "claims.policy-changed",
  "fields": [
    { "name": "version", "dataType": "string", "required": true },
    { "name": "effectiveDate", "dataType": "date" }
  ]
}
```

Response example:

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "name": "claims.policy-changed",
  "liveVersionCount": 1,
  "problems": [
    {
      "workflowDefinitionId": 7,
      "workflowKey": "example-signal-catch-policy-change",
      "workflowName": "Signal Example 01 - Wait for a Policy Change",
      "version": 1,
      "nodeId": 2,
      "message": "Signal catch event #2 mapping to 'policyVersion' is number, but the catalog entry of 'claims.policy-changed' defines 'version' as string."
    }
  ],
  "truncated": false
}
```

### GET /api/signal-catalog/uncataloged-names

List the names that live versions use without an entry, the work to do before setting `Signals.CatalogMode` to `required`.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` [UncatalogedSignalNameListDto](#schema-uncatalogedsignalnamelistdto).
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

Only live versions count: published versions and versions with a running instance. Names are ordered by name, at most 200, with `truncated` when there are more, each with the number of live versions that use it. Names thrown only through the API leave no trace in definitions; the [broadcast list](#get-apisignal-broadcasts) shows them.

```http
GET /api/signal-catalog/uncataloged-names HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example:

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [
    { "name": "orders.cancelled", "versionCount": 2 }
  ],
  "truncated": false,
  "mode": "optional"
}
```

## User tasks

The inbox exposes exact `userTaskId` values. Fetch the personal task and honor `capabilities`; discover actions with `/flows`, then submit only the chosen flow inputs. An item with no available action can remain in its SQL inbox page with disabled capabilities. Visibility conditions are rechecked under the normal operation locks, and hidden personal-task operations return `404`. Claiming is separate from assignment: claim/unclaim have no JSON body; assignment uses the task’s exact `updatedAt`.

`manage` reads are visible to assignment managers or role managers for the relevant immutable definition; use returned `canManageAssignment` and `canManageRoles`. `status` accepts `active` (default), `pending`, or `open` (active and pending); `ownership` accepts `assigned`, `claimed`, or `unassigned`. An empty manager result is valid. Assignment endpoints require assignment-manager permission, while `/roles` requires role-manager permission independently.

Role replacement supplies the complete task role list and every editable selectable non-default action role list, with `expectedRolePolicyId`. Lists are limited to 100 entries and 300 Unicode scalars per trimmed role, normalized and deduplicated case-insensitively. Explicit empty lists are unrestricted. A role edit preserves ownership and completion history. For a multi-instance child, use the execution-level role endpoint rather than the normal-task endpoint.

### GET /api/user-tasks/manage

List open tasks visible to assignment or role managers.

**Access:** Task assignment manager or task role manager (results filtered by definition). See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `instanceId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `businessKey` | query | string | No | Optional exact selector; omission does not add this filter. |
| `nodeId` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `nodeExternalId` | query | string | No | Optional exact selector; omission does not add this filter. |
| `owner` | query | string | No | Optional owner username filter. |
| `ownership` | query | string | No | assigned, claimed, or unassigned. |
| `status` | query | string | No | active (default), pending, or open. |
| `var` | query | array of string | No | Repeated `var=name:value` filter. Exact, case-insensitive match on an instance variable's latest scalar value. Multiple entries are AND-combined. Array/object variables never match. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfManagedUserTaskDto](#schema-pagedresultofmanagedusertaskdto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `403` Forbidden (missing OIDC API scope). See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/user-tasks/manage?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/user-tasks/manage/search

Search manageable user tasks with advanced variable predicates.

**Access:** Task assignment manager or task role manager (results filtered by definition). See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [ManageableUserTaskSearchRequest](#schema-manageableusertasksearchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [PagedResultOfManagedUserTaskDto](#schema-pagedresultofmanagedusertaskdto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-tasks/manage/search HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "workflowKey": "example-api-approval",
  "status": "open",
  "ownership": "unassigned",
  "variableFilter": {
    "requestReference": {
      "$exists": true
    }
  },
  "page": 1,
  "pageSize": 50
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/user-tasks/{taskId}

Read one personal user task and the caller’s capabilities.

**Access:** Task actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [UserTaskDto](#schema-usertaskdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/user-tasks/301 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 301,
  "instanceId": 101,
  "tokenId": 201,
  "nodeId": 2,
  "nodeName": "Review",
  "roles": [
    "Reviewer"
  ],
  "requiresClaim": true,
  "status": "active",
  "claimedBy": "reviewer@example.com",
  "capabilities": {
    "claimedByMe": true,
    "canClaim": false,
    "canUnclaim": true,
    "canAct": true
  },
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### GET /api/user-tasks/{taskId}/flows

Discover currently available selectable actions for a personal task.

**Access:** Task actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` array of [SequenceFlowModel](#schema-sequenceflowmodel).
**Errors:** `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

Only actionable selectable flows are returned; engine-only multi-instance fallback/outcome flows are omitted. Discover again after claiming or refreshing state.

```http
GET /api/user-tasks/301/flows HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[
  {
    "id": 201,
    "name": "Approve",
    "sourceRef": 2,
    "targetRef": 3,
    "roles": [
      "Reviewer"
    ],
    "variables": [
      {
        "id": 2,
        "name": "reviewNote",
        "dataType": "string",
        "isArray": false,
        "nullable": false,
        "required": true
      }
    ],
    "condition": null,
    "isDefault": false,
    "isSelectable": true
  }
]
```

### POST /api/user-tasks/{taskId}/claim

Claim an active pooled task for the authenticated actor.

A successful ownership change appends one `taskClaim` instance-history row in the same transaction. Its payload includes `operation: "claimed"`, `previousClaimedBy`, `newClaimedBy`, and `authority: "user"`. The row has no sequence-flow ID and its source and target are the task node. An already-owned retry, denied request, or losing concurrent claim does not create a history row.

**Access:** Task actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [UserTaskDto](#schema-usertaskdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-tasks/301/claim HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 301,
  "instanceId": 101,
  "tokenId": 201,
  "nodeId": 2,
  "nodeName": "Review",
  "roles": [
    "Reviewer"
  ],
  "requiresClaim": true,
  "status": "active",
  "claimedBy": "reviewer@example.com",
  "capabilities": {
    "claimedByMe": true,
    "canClaim": false,
    "canUnclaim": true,
    "canAct": true
  },
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/user-tasks/{taskId}/unclaim

Release a claim as its owner or an authorized recovery actor.

A successful release appends one `taskClaim` history row with `operation: "unclaimed"`, `previousClaimedBy`, `newClaimedBy: null`, and authority `user`, `unclaimOverride`, or `userDelegation`. Delegated releases retain the actual caller in `performedBy` and `actorClaims`, with the represented owner in `actingFor` and grant in `delegationId`. Releasing an already unclaimed task writes no additional row. Assignment-related claim clearing remains part of the existing `taskAssignment` event.

**Access:** Task actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [UserTaskDto](#schema-usertaskdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-tasks/301/unclaim HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 301,
  "instanceId": 101,
  "tokenId": 201,
  "nodeId": 2,
  "nodeName": "Review",
  "roles": [
    "Reviewer"
  ],
  "requiresClaim": true,
  "status": "active",
  "claimedBy": null,
  "capabilities": {
    "claimedByMe": false,
    "canClaim": true,
    "canUnclaim": false,
    "canAct": false
  },
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/user-tasks/{taskId}/assign

Assign or reassign waiting work to the requested actor.

**Access:** Task assignment manager. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [AssignUserTaskRequest](#schema-assignusertaskrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserTaskAssignmentAckDto](#schema-usertaskassignmentackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-tasks/301/assign HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "actorId": "reviewer@example.com",
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Assign regional reviewer"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "userTaskId": 301,
  "instanceId": 101,
  "operation": "assigned",
  "previousOwnership": "unassigned",
  "previousOwner": null,
  "currentOwnership": "assigned",
  "currentOwner": "reviewer@example.com",
  "requiresClaim": true,
  "requiresAssignment": false,
  "changed": true,
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/user-tasks/{taskId}/unassign

Remove a waiting task’s explicit owner through assignment management.

**Access:** Task assignment manager. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UnassignUserTaskRequest](#schema-unassignusertaskrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserTaskAssignmentAckDto](#schema-usertaskassignmentackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-tasks/301/unassign HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Return to assignment pool"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "userTaskId": 301,
  "instanceId": 101,
  "operation": "unassigned",
  "previousOwnership": "assigned",
  "previousOwner": "reviewer@example.com",
  "currentOwnership": "unassigned",
  "currentOwner": null,
  "requiresClaim": true,
  "requiresAssignment": false,
  "changed": true,
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### GET /api/user-tasks/{taskId}/roles

Read the immutable effective role policy of a normal waiting task.

**Access:** Task role manager. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [UserTaskRolePolicyDto](#schema-usertaskrolepolicydto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/user-tasks/301/roles HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "instanceId": 101,
  "tokenId": 201,
  "nodeId": 2,
  "nodeName": "Review",
  "userTaskId": 301,
  "multiInstanceExecutionId": null,
  "rolePolicyId": 501,
  "roles": [
    "Reviewer"
  ],
  "flows": [
    {
      "flowId": 201,
      "name": "Approve",
      "roles": [
        "Reviewer"
      ]
    }
  ],
  "activeTaskCount": 1,
  "pendingTaskCount": 0
}
```

### POST /api/user-tasks/{taskId}/roles

Replace the role snapshot of a waiting normal user task.

**Access:** Task role manager. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [ChangeUserTaskRolesRequest](#schema-changeusertaskrolesrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserTaskRolesChangeAckDto](#schema-usertaskroleschangeackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-tasks/301/roles HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedRolePolicyId": 501,
  "roles": [
    "Reviewer"
  ],
  "flows": [
    {
      "flowId": 201,
      "roles": [
        "Reviewer"
      ]
    }
  ],
  "reason": "Update review team"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "changed": true,
  "policy": {
    "instanceId": 101,
    "tokenId": 201,
    "nodeId": 2,
    "nodeName": "Review",
    "userTaskId": 301,
    "multiInstanceExecutionId": null,
    "rolePolicyId": 502,
    "roles": [
      "Reviewer"
    ],
    "flows": [
      {
        "flowId": 201,
        "name": "Approve",
        "roles": [
          "Reviewer"
        ]
      }
    ],
    "activeTaskCount": 1,
    "pendingTaskCount": 0
  }
}
```

### POST /api/user-tasks/{taskId}/flows/{flowId}

Complete this exact work item by taking a discovered flow.

**Access:** Task actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `flowId` | path | integer (int32) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [TakeFlowRequest](#schema-takeflowrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserTaskActionAckDto](#schema-usertaskactionackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-tasks/301/flows/201 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "variables": {
    "reviewNote": "Approved after review"
  }
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "userTaskId": 301,
  "instanceId": 101,
  "taskStatus": "completed",
  "instanceStatus": "completed",
  "selectedFlowId": 201,
  "currentNodeId": 3,
  "currentNodeName": "Approved",
  "currentNodeExternalId": null,
  "multiInstance": null,
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

## Multi-instance executions

These are parent-execution endpoints. `/flows` discovers authorized immediate interrupts and taking one requires both captured node and action roles but no child assignment or claim. An interrupt cancels unfinished children and advances the parent once; stale competing actions return `409`. Ordinary votes use `/api/user-tasks/{taskId}/flows/{flowId}`. Role reads/edits require task-role-manager permission and replace the parent plus every unfinished active/pending child atomically; completed child history is preserved. The same complete-list and optimistic-policy rules apply as for normal tasks.

The `/flows` and `/roles` resources remain human-only. Automatic execution IDs, the bodies of multi-instance service tasks, script tasks, and call activities, are inapplicable and return `404` there. Read automatic bodies through the item routes below; their items are never user tasks and have no claim, assignment, role, or completion operation. Recovery uses the existing [job and incident operations](#jobs-and-incidents). See [automatic multi-instance properties](node-reference.md#automatic-multi-instance-properties) for authoring and the [developer guide](developer-guide.md#process-a-collection-with-automatic-multi-instance) for integration.

### GET /api/multi-instance-executions/{executionId}/items

Returns a `PagedResult` of payload-free automatic-item summaries ordered by `itemIndex`, then `id`. Authentication and actor validation match instance detail. A human execution ID or missing execution returns `404`; unauthenticated requests to a matching route return `401`. Nonpositive execution IDs and malformed numeric query parameters return `400`; a path ID that cannot match the int64 route constraint returns `404`. Query `page` defaults to 1 and is clamped to at least 1; `pageSize` defaults to 50 and is clamped to 1–200. `totalCount` is calculated in PostgreSQL before paging. An empty automatic execution returns an empty page with count zero.

Each summary has the following camel-case wire fields:

| Fields | JSON type | Meaning |
| --- | --- | --- |
| `id`, `instanceId`, `multiInstanceExecutionId` | integer (int64) | Stable item, owning instance, and owning body identities. |
| `itemIndex` | integer | Immutable zero-based position in the copied collection. |
| `activityKind` | string | `serviceTask`, `scriptTask`, or `callActivity`. |
| `status`, `phase` | string | Persisted item lifecycle and execution/publication phase. |
| `createdAt`, `updatedAt` | date-time string | Item creation and latest transition. |
| `startedAt`, `completedAt` | null or date-time string | Actual start and settlement; unstarted items retain null start time. |
| `jobId`, `incidentId`, `nodeExecutionId` | null or integer (int64) | Latest retained item job, open item incident, and retained node visit. For a call item the job and incident are those of its `callStart` (owned by the parent) or its `callResume` (owned by the child), found through the item's call invocation. Correlations may disappear through retention. |
| `canReadPayload` | boolean | Current caller meets the body's node-activity read scope. Show payload controls only while true; detail rechecks permission. |
| `callInvocationId`, `childInstanceId` | null or integer (int64) | A call item's invocation, from its admission, and the child instance it started, once that exists. Null for service and script items and for a call item not yet admitted. The child keeps its own read authorization. |

The list never includes the copied element, local result, frozen context, staged shared writes, or candidate publication values. Job/incident IDs confer no Operations authority; those routes still require [Job operator permission](#http-conventions-and-authentication).

### GET /api/multi-instance-executions/{executionId}/items/{itemId}

Returns `{ "summary": { ... }, "item": ..., "variables": ..., "errorCode": ..., "errorDescription": ... }`, where `summary` has the fields above. `item` is the exact element copied at body initialization and `variables` is the committed local-result JSON object, or null before a committed result. Diagnostics are nullable bounded strings; a REST item whose call or mapping failed has an `errorDescription` that names the HTTP status, or says no response arrived, and never holds request or response data. Staging inputs, successful-but-unpublished candidates, HTTP headers, and unrelated shared reads are never returned.

This payload read additionally requires the same scope as node-execution detail: a role from `NodeExecution.RequiredRole` (blank/missing defaults to `admin`) or the body's immutable definition version's `taskAssignmentRoles`. The SQL query applies this scope before selecting payloads. A mismatched body/item pair, human execution, missing resource, or out-of-scope resource returns `404`; unauthenticated requests to a matching route return `401`, and nonpositive IDs return `400`. A path ID that cannot match the int64 route constraint returns `404`. There is no item mutation or skip route and no new retry authority. Existing incident retry keeps its eligibility/conflict response of `409`.

A shared collection element deliberately copied into `item`, or an explicitly authored aggregate result, is workflow payload under this read permission. It does not grant direct access to live shared-catalog values or their history.

Job and incident summaries add nullable `automaticMultiInstanceItemId` without changing Operations permissions. Only `multiInstanceItem` jobs carry it; a call item's call messages leave it null, because their call invocation owns the item. Incident correlation is available while its originating job is retained. Parent-call and outgoing-call summaries add nullable `multiInstanceExecutionId`, `automaticMultiInstanceItemId`, and `itemIndex`; ordinary calls omit them. An outgoing call of a multi-instance item also has `pinnedChildDefinitionId` and `pinnedChildDefinitionVersion`, the target version its body pinned for every item when it started; they are set before the item's child exists, while `childDefinitionId` and `childDefinitionVersion` stay null until it does. Call-body execution positions use the automatic progress collection, rather than arbitrarily presenting one item invocation as the whole body's call.

Instance detail also adds `automaticMultiInstances`, separate from the human-only `multiInstance` and `multiInstances`. Every progress object contains `executionId`, `tokenId`, `nodeId`, `activityKind`, `mode`, `status`, `phase`, `totalCount`, `completedCount`, `activeCount`, `pendingCount`, `failedCount`, `cancelledCount`, `effectiveConcurrency`, `admissionBlocked`, nullable `admissionBlockedReason`, `createdAt`, `updatedAt`, and nullable `completedAt`. It contains no item payloads. Execution positions retain `multiInstanceExecutionId` and add nullable `multiInstanceActivityKind`, in instance detail and in instance-list, version-change and variable-update candidate positions alike; an automatic body is named only on the position of the token activation that owns it, so a token that re-entered the node shows none until its own body exists. Clients resolve automatic IDs against `automaticMultiInstances`. An automatic version-change blocker (`automatic_multi_instance_open`) carries the open body's execution ID as `runtimeId`; a queued entry or async-after continuation blocks with no ID. Node activity accepts `executionKind=automaticActivityItem` and adds nullable `automaticMultiInstanceItemId` to summary/detail; automatic rows do not populate human `multiInstance` detail.

Progress additionally exposes nullable `controlJobId`, `controlIncidentId`, and
`controlIncidentType` for the current generation's open dispatch/completion
incident, and, for a call body, nullable `pinnedChildDefinitionVersion`: the target
version every item calls, null for an empty call body and for service and script bodies. These are payload-free correlations and grant no Operations authority.
They clear when that incident is resolved or superseded; item counts and
`admissionBlocked` retain their separate meanings. An aggregate-publication
incident can therefore appear with every item completed and no failed items.
Execution positions correlate automatic bodies by token, node **and activation**;
a new entry waiting to initialize never inherits the previous body's ID.

Automatic item node-activity records preserve incoming-flow evidence and the
causal completion actor, including selected audit claims. Calls use the fixed
`callActivity` actor without caller claims. Item shared writes appear in the
owning node execution's `sharedVariableChanges` while that audit visit is retained.
An incident retry preserves saved candidates and inputs; only an explicit
`output_version_conflict` retry relaxes the saved output-version fence. Retrying
another incident does not authorize replacing an intervening value.

### GET /api/multi-instance-executions/{executionId}/flows

Discover parent-level interrupt actions for an active multi-instance execution.

**Access:** Task actor; parent interrupts do not require child ownership/claim. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `executionId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` array of [SequenceFlowModel](#schema-sequenceflowmodel).
**Errors:** `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

Requires both node and interrupt-flow roles; no active assigned child or claim is needed.

```http
GET /api/multi-instance-executions/401/flows HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### POST /api/multi-instance-executions/{executionId}/flows/{flowId}

Take an immediate parent interrupt and cancel unfinished children.

**Access:** Task actor; parent interrupts do not require child ownership/claim. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `executionId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `flowId` | path | integer (int32) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [TakeFlowRequest](#schema-takeflowrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [InstanceDetailDto](#schema-instancedetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

Success returns the updated instance detail. This interrupts the parent, unlike a child vote.

```http
POST /api/multi-instance-executions/401/flows/201 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "variables": {
    "reviewNote": "Approved after review"
  }
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "workflow": {
    "id": 11,
    "workflowKey": "example-api-approval",
    "name": "API approval example",
    "version": 1,
    "isPublished": true,
    "isDefault": true
  },
  "status": "completed",
  "currentNodeId": 3,
  "currentNodeName": "Approved",
  "businessKey": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### GET /api/multi-instance-executions/{executionId}/roles

Read the effective role policy shared by unfinished multi-instance work.

**Access:** Task role manager. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `executionId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [UserTaskRolePolicyDto](#schema-usertaskrolepolicydto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/multi-instance-executions/401/roles HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "instanceId": 101,
  "tokenId": 201,
  "nodeId": 2,
  "nodeName": "Review",
  "userTaskId": 301,
  "multiInstanceExecutionId": null,
  "rolePolicyId": 501,
  "roles": [
    "Reviewer"
  ],
  "flows": [
    {
      "flowId": 201,
      "name": "Approve",
      "roles": [
        "Reviewer"
      ]
    }
  ],
  "activeTaskCount": 1,
  "pendingTaskCount": 0
}
```

### POST /api/multi-instance-executions/{executionId}/roles

Replace roles for a waiting multi-instance execution and all unfinished work items.

**Access:** Task role manager. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `executionId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [ChangeUserTaskRolesRequest](#schema-changeusertaskrolesrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserTaskRolesChangeAckDto](#schema-usertaskroleschangeackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/multi-instance-executions/401/roles HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedRolePolicyId": 501,
  "roles": [
    "Reviewer"
  ],
  "flows": [
    {
      "flowId": 201,
      "roles": [
        "Reviewer"
      ]
    }
  ],
  "reason": "Update review team"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "changed": true,
  "policy": {
    "instanceId": 101,
    "tokenId": 201,
    "nodeId": 2,
    "nodeName": "Review",
    "userTaskId": 301,
    "multiInstanceExecutionId": null,
    "rolePolicyId": 502,
    "roles": [
      "Reviewer"
    ],
    "flows": [
      {
        "flowId": 201,
        "name": "Approve",
        "roles": [
          "Reviewer"
        ]
      }
    ],
    "activeTaskCount": 1,
    "pendingTaskCount": 0
  }
}
```

## Task distribution

Authenticate using the workflow family’s configured distribution credentials. The `workflowKey` route boundary cannot be overridden by body/query data; malformed or unauthorized credentials return `401`, and unavailable family/task results can return `404`. These operations bypass personal inbox visibility and do not impersonate a task actor. Lists cover distributable active tasks; selectors include exact task/instance/version, owner and ownership (`assigned`, `claimed`, `unassigned`). Assignment/unassignment require the last returned `updatedAt` and never complete work. Optional `includeVariables` defaults to false.

### GET /api/task-distribution/workflows/{workflowKey}/tasks

List tasks available to the authenticated workflow-family distributor.

**Access:** Distributor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | Stable authored workflow-family key; URL-encode. |
| `X-Client-Id` | header | string | Yes | Required configured workflow-family distributor credential. |
| `X-Client-Secret` | header | string | Yes | Required configured workflow-family distributor credential. |
| `taskId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `instanceId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `businessKey` | query | string | No | Optional exact selector; omission does not add this filter. |
| `nodeId` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `nodeExternalId` | query | string | No | Optional exact selector; omission does not add this filter. |
| `owner` | query | string | No | Optional owner username filter. |
| `ownership` | query | string | No | assigned, claimed, or unassigned. |
| `var` | query | array of string | No | Repeated `var=name:value` filter. Exact, case-insensitive match on an instance variable's latest scalar value. Multiple entries are AND-combined. Array/object variables never match. |
| `includeVariables` | query | boolean | No | When true, each returned item includes a `variables` object containing the latest value for every instance variable. Defaults to false. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfManagedUserTaskDto](#schema-pagedresultofmanagedusertaskdto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/task-distribution/workflows/example-api-approval/tasks?pageSize=50 HTTP/1.1
Host: localhost:5017
X-Client-Id: example-client
X-Client-Secret: CLIENT_SECRET
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/task-distribution/workflows/{workflowKey}/tasks/search

Search distributable tasks with advanced variable predicates.

**Access:** Distributor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | Stable authored workflow-family key; URL-encode. |
| `X-Client-Id` | header | string | Yes | Required configured workflow-family distributor credential. |
| `X-Client-Secret` | header | string | Yes | Required configured workflow-family distributor credential. |

**JSON body:** [DistributableUserTaskSearchRequest](#schema-distributableusertasksearchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [PagedResultOfManagedUserTaskDto](#schema-pagedresultofmanagedusertaskdto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `404` Not Found; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/task-distribution/workflows/example-api-approval/tasks/search HTTP/1.1
Host: localhost:5017
X-Client-Id: example-client
X-Client-Secret: CLIENT_SECRET
Content-Type: application/json

{
  "ownership": "unassigned",
  "variableFilter": {
    "requestReference": {
      "$exists": true
    }
  },
  "includeVariables": true,
  "page": 1,
  "pageSize": 50
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/task-distribution/workflows/{workflowKey}/tasks/{taskId}/assign

Assign or reassign a task within the authenticated distribution family.

**Access:** Distributor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | Stable authored workflow-family key; URL-encode. |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `X-Client-Id` | header | string | Yes | Required configured workflow-family distributor credential. |
| `X-Client-Secret` | header | string | Yes | Required configured workflow-family distributor credential. |

**JSON body:** [AssignUserTaskRequest](#schema-assignusertaskrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserTaskAssignmentAckDto](#schema-usertaskassignmentackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/task-distribution/workflows/example-api-approval/tasks/301/assign HTTP/1.1
Host: localhost:5017
X-Client-Id: example-client
X-Client-Secret: CLIENT_SECRET
Content-Type: application/json

{
  "actorId": "reviewer@example.com",
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Assign regional reviewer"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "userTaskId": 301,
  "instanceId": 101,
  "operation": "assigned",
  "previousOwnership": "unassigned",
  "previousOwner": null,
  "currentOwnership": "assigned",
  "currentOwner": "reviewer@example.com",
  "requiresClaim": true,
  "requiresAssignment": false,
  "changed": true,
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/task-distribution/workflows/{workflowKey}/tasks/{taskId}/unassign

Unassign a task within the authenticated distribution family.

**Access:** Distributor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | Stable authored workflow-family key; URL-encode. |
| `taskId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `X-Client-Id` | header | string | Yes | Required configured workflow-family distributor credential. |
| `X-Client-Secret` | header | string | Yes | Required configured workflow-family distributor credential. |

**JSON body:** [UnassignUserTaskRequest](#schema-unassignusertaskrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserTaskAssignmentAckDto](#schema-usertaskassignmentackdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/task-distribution/workflows/example-api-approval/tasks/301/unassign HTTP/1.1
Host: localhost:5017
X-Client-Id: example-client
X-Client-Secret: CLIENT_SECRET
Content-Type: application/json

{
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Return to assignment pool"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "userTaskId": 301,
  "instanceId": 101,
  "operation": "unassigned",
  "previousOwnership": "assigned",
  "previousOwner": "reviewer@example.com",
  "currentOwnership": "unassigned",
  "currentOwner": null,
  "requiresClaim": true,
  "requiresAssignment": false,
  "changed": true,
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

## Node execution activity

Visibility is SQL-filtered by immutable workflow version before count/order/page: a caller needs its assignment-manager role or the deployment node-activity role. No visible versions means an empty page; an out-of-scope detail is `404`. This grants no mutation rights. Search the committed lifecycle ledger from its deployment cutover, not a reconstructed history of all earlier visits.

Statuses: `pending`, `active`, `completed`, `cancelled`, `faulted`, `merged`. Execution kinds: `node`, `userTaskItem`, `automaticActivityItem` (one item of a multi-instance service, script, or call body). Node types are the JSON `type` values in the [node catalog](node-reference.md#node-catalog). These values match ignoring letter case, and an unknown value returns `400`. Repeated node types, statuses, instance statuses, and completion reasons are OR-combined within their group; different groups are AND-combined. Date `From` bounds are inclusive and `To` bounds exclusive; duration bounds are milliseconds and nonnegative. IDs must be positive; `itemIndex` may be zero. Sort fields: `id`, `instanceId`, `workflowId`, `nodeId`, `createdAt`, `startedAt`, `updatedAt`, `completedAt`, `duration`/`durationMilliseconds`; default `updatedAt DESC, id DESC`, nulls last. Detail variable changes are attributed to that execution, while search filters use the instance’s latest values. Completion-reason vocabulary is listed in the schema notes below.

### GET /api/node-executions

Search node executions across workflow versions and instances.

**Access:** Node-activity reader. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `executionId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `instanceId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `workflowVersion` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `businessKey` | query | string | No | Optional exact selector; omission does not add this filter. |
| `tokenId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `userTaskId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `multiInstanceExecutionId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `gatewayBranchId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `itemIndex` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `executionKind` | query | string | No | Optional exact selector; omission does not add this filter. |
| `nodeId` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `nodeName` | query | string | No | Optional exact selector; omission does not add this filter. |
| `nodeExternalId` | query | string | No | Optional exact selector; omission does not add this filter. |
| `nodeType` | query | array of string | No | Optional repeated filter; see family semantics. |
| `status` | query | array of string | No | Optional lifecycle status filter; see family vocabulary. |
| `instanceStatus` | query | array of string | No | Optional repeated filter; see family semantics. |
| `completionReason` | query | array of string | No | Optional repeated filter; see family semantics. |
| `isMultiInstance` | query | boolean | No | Optional exact selector; omission does not add this filter. |
| `isCutoverSeeded` | query | boolean | No | Optional exact selector; omission does not add this filter. |
| `owner` | query | string | No | Optional owner username filter. |
| `startedBy` | query | string | No | Optional exact selector; omission does not add this filter. |
| `completedBy` | query | string | No | Optional exact selector; omission does not add this filter. |
| `enteredViaFlowId` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `selectedFlowId` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `exitedViaFlowId` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `aggregateFlowId` | query | integer (int32) | No | Optional exact selector; omission does not add this filter. |
| `createdFrom` | query | string (date-time) | No | Optional inclusive ISO 8601 timestamp bound. |
| `createdTo` | query | string (date-time) | No | Optional exclusive ISO 8601 timestamp bound. |
| `startedFrom` | query | string (date-time) | No | Optional inclusive ISO 8601 timestamp bound. |
| `startedTo` | query | string (date-time) | No | Optional exclusive ISO 8601 timestamp bound. |
| `updatedFrom` | query | string (date-time) | No | Optional inclusive ISO 8601 timestamp bound. |
| `updatedTo` | query | string (date-time) | No | Optional exclusive ISO 8601 timestamp bound. |
| `completedFrom` | query | string (date-time) | No | Optional inclusive ISO 8601 timestamp bound. |
| `completedTo` | query | string (date-time) | No | Optional exclusive ISO 8601 timestamp bound. |
| `minDurationMilliseconds` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `maxDurationMilliseconds` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `var` | query | array of string | No | Repeated `var=name:value` filter. Exact, case-insensitive match on an instance variable's latest scalar value. Multiple entries are AND-combined. Array/object variables never match. |
| `sort` | query | array of string | No | Repeat field:asc or field:desc, at most three; allowed fields depend on endpoint. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfNodeExecutionSummaryDto](#schema-pagedresultofnodeexecutionsummarydto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `403` Forbidden (missing OIDC API scope). See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/node-executions?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/node-executions/search

Search node executions with advanced variable predicates.

**Access:** Node-activity reader. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [NodeExecutionSearchBodyRequest](#schema-nodeexecutionsearchbodyrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [PagedResultOfNodeExecutionSummaryDto](#schema-pagedresultofnodeexecutionsummarydto).
**Errors:** `400` Bad Request, including [`search_too_broad`](#search-time-limit); `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/node-executions/search HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "workflowKey": "example-api-approval",
  "statuses": [
    "completed"
  ],
  "variableFilter": {
    "requestReference": {
      "$eq": "REQ-DEMO-001"
    }
  },
  "sort": [
    {
      "field": "updatedAt",
      "direction": "desc"
    }
  ],
  "page": 1,
  "pageSize": 50
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/node-executions/{id}

Get one authorized node execution.

Detail includes `startedByClaims` and `completedByClaims`, independent snapshots for the visit's causal starting and completing actors. They use the same claim-name-to-string-array shape and null/empty distinction as history `actorClaims`. Claims are detail-only: node-activity list/search results do not include them. A claim or unclaim does not replace either visit snapshot. See [audit configuration and retention](deployment.md#selected-claim-audit).

**Access:** Node-activity reader. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [NodeExecutionDetailDto](#schema-nodeexecutiondetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/node-executions/101 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "instanceId": 101,
  "workflowId": 11,
  "workflowKey": "example-api-approval",
  "workflowName": "API approval example",
  "workflowVersion": 1,
  "tokenId": 201,
  "userTaskId": 301,
  "executionKind": "node",
  "nodeId": 2,
  "nodeName": "Review",
  "nodeType": "userTask",
  "status": "completed",
  "instanceStatus": "completed",
  "completionReason": "userAction",
  "isMultiInstance": false,
  "selectedFlowId": 201,
  "variableChanges": [],
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "isCutoverSeeded": false
}
```

## Jobs and incidents

Every route in this section requires the Job operator role, including endpoints whose OpenAPI metadata does not repeat `401`/`403`. Lists and attempts use opaque cursors. Operational DTOs expose bounded metadata and failure summaries, not job snapshots or persisted external-response bodies. A resolved incident may remain after its completed job has been pruned, so `IncidentDetailDto.job` may be null.

Job statuses: `queued`, `running`, `resultReady`, `retry`, `completed`, `incident`, `cancelled`, `skipped`. Kinds: `asyncBefore`, `asyncAfter`, `timer`, `timerStart`, `timerBoundary`, `conditionalWake`, `multiInstanceStart`, `multiInstanceItem`, `multiInstanceDispatch`, `multiInstanceComplete`, `callStart`, `callResume`, `callCancel`, `administrativeBatchPrepare`, `administrativeBatchExecute`, `instanceVersionChangeBatchPrepare`, `instanceVersionChangeBatchExecute`, `instanceVariableUpdateBatchPrepare`, `instanceVariableUpdateBatchExecute`, `signalBroadcastDeliver`. A `signalBroadcastDeliver` job delivers the pending deliveries of one [signal broadcast](#signals) for one workflow definition; it names no instance or token, and its row names the definition's initial start event only as an anchor. The four `multiInstance*` kinds belong to [automatic multi-instance bodies](#multi-instance-executions): `multiInstanceStart` initializes a call body (a service or script body initializes in its `asyncBefore` job), `multiInstanceItem` runs one REST or script item, and `multiInstanceDispatch` and `multiInstanceComplete` admit items and publish the result. Incident statuses: `open`, `resolved`; `type` is the recorded failure category, including `automatic_loop_limit`; `call_capacity_exceeded`, a call refused at the root's open-call limit, or a multi-instance call body's dispatch with nothing in flight while that limit holds its items back, where retrying repeats admission; `output_version_conflict`, an output that changed since the job read it, where retrying an automatic item's or body's incident publishes its saved result over the newer value without running the item again; `job_conflict`, a conflict in a job that still owns its work, whose `details` give the cause; and `timer_schedule_failed`, a timer start whose first due time cannot be computed, such as a cron schedule whose zone the Worker cannot resolve, where retrying schedules the timer start again. A timer-start job for a cron schedule never completes its subscription; a failure to calculate its next occurrence rolls the firing back and the job retries, then opens a `job_execution_failed` incident. Repeated filters are supplied as repeated query parameters. Retry fences the original activation and queues work; it does not immediately finish the workflow. A no-longer-retryable incident/job returns `409`.

### GET /api/jobs

Search durable workflow jobs.

**Access:** Job operator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `instanceId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `tokenId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `status` | query | array of string | No | Optional lifecycle status filter; see family vocabulary. |
| `kind` | query | array of string | No | Optional repeated filter; see family semantics. |
| `dueFrom` | query | string (date-time) | No | Optional inclusive ISO 8601 timestamp bound. |
| `dueTo` | query | string (date-time) | No | Optional exclusive ISO 8601 timestamp bound. |
| `cursor` | query | string | No | Opaque previous response nextCursor; omit for first page. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfJobSummaryDto](#schema-pagedresultofjobsummarydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/jobs?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/jobs/statistics

Get durable workflow queue statistics.

`runnableDepth`, `oldestRunnableDueAt`, and `queueLagSeconds` leave out the `signalBroadcastDeliver` jobs with the phase `deliverShare`: the share jobs of a [split signal broadcast](deployment.md#signal-events), which a Worker holds back on purpose while its share slots are busy. `activeLeaseCount` still counts the ones running. A broadcast's pending deliveries are on its own routes and in the Worker's signal gauges.

**Access:** Job operator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` [JobQueueStatisticsDto](#schema-jobqueuestatisticsdto).
**Errors:** `400` Invalid query or identifier; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/jobs/statistics HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "runnableDepth": 0,
  "oldestRunnableDueAt": null,
  "queueLagSeconds": 0,
  "timerControlRunnableCount": 0,
  "activeLeaseCount": 0,
  "openIncidentCount": 0,
  "observedAt": "2026-09-09T10:00:00Z"
}
```

### GET /api/jobs/{jobId}

Get durable workflow job metadata.

**Access:** Job operator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `jobId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [JobDetailDto](#schema-jobdetaildto).
**Errors:** `400` Invalid query or identifier; `401` Unauthorized; `403` Job operator role required; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/jobs/801 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 801,
    "instanceId": 101,
    "workflowDefinitionId": 11,
    "workflowKey": "example-api-approval",
    "tokenId": 201,
    "nodeId": 4,
    "nodeName": "Wait 30 seconds",
    "nodeType": "intermediateTimerCatchEvent",
    "kind": "timer",
    "phase": "timer",
    "queueClass": "control",
    "status": "queued",
    "attemptCount": 0,
    "dueAt": "2026-09-09T10:00:30Z",
    "leaseExpiresAt": null,
    "incidentId": null,
    "createdAt": "2026-09-09T10:00:00Z",
    "updatedAt": "2026-09-09T10:00:00Z",
    "completedAt": null
  },
  "activationId": "11111111-1111-4111-8111-111111111111",
  "workerId": null,
  "leaseGeneration": 1,
  "startedAt": "2026-09-09T10:00:00Z",
  "resultReadyAt": "2026-09-09T10:00:00Z",
  "lastFailureCode": null,
  "lastFailureDescription": null
}
```

### GET /api/jobs/{jobId}/attempts

List bounded attempt history for one job.

**Access:** Job operator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `jobId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `cursor` | query | string | No | Opaque previous response nextCursor; omit for first page. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfJobAttemptDto](#schema-pagedresultofjobattemptdto).
**Errors:** `400` Invalid query or identifier; `401` Unauthorized; `403` Job operator role required. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/jobs/801/attempts?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/incidents

Search workflow incidents.

**Access:** Job operator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `instanceId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `status` | query | array of string | No | Optional lifecycle status filter; see family vocabulary. |
| `type` | query | array of string | No | Optional repeated filter; see family semantics. |
| `cursor` | query | string | No | Opaque previous response nextCursor; omit for first page. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfIncidentSummaryDto](#schema-pagedresultofincidentsummarydto).
**Errors:** `400` Invalid query or identifier; `401` Unauthorized; `403` Job operator role required. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/incidents?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/incidents/{incidentId}

Get one workflow incident.

**Access:** Job operator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `incidentId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [IncidentDetailDto](#schema-incidentdetaildto).
**Errors:** `400` Invalid query or identifier; `401` Unauthorized; `403` Job operator role required; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/incidents/901 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 901,
    "jobId": 801,
    "instanceId": 101,
    "workflowDefinitionId": 11,
    "workflowKey": "example-api-approval",
    "nodeId": 4,
    "nodeName": "Automatic continuation",
    "type": "automatic_loop_limit",
    "status": "open",
    "summary": "Automatic transition hop limit reached",
    "createdAt": "2026-09-09T10:00:00Z",
    "updatedAt": "2026-09-09T10:00:00Z",
    "resolvedAt": null
  },
  "job": null,
  "details": null,
  "resolvedBy": null
}
```

### POST /api/incidents/{incidentId}/retry

Resolve an incident by queueing its fenced job for retry.

**Access:** Job operator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `incidentId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [RetryIncidentResultDto](#schema-retryincidentresultdto).
**Errors:** `400` Invalid query or identifier; `401` Unauthorized; `403` Job operator role required; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/incidents/901/retry HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "incidentId": 901,
  "jobId": 801,
  "incidentStatus": "resolved",
  "jobStatus": "queued",
  "dueAt": "2026-09-09T10:00:00Z"
}
```

## Instance administrative actions

Use these routes to discover active human-task positions for one instance and immediately execute a selectable authored action. **Access:** workflow administrator with a nonblank actor. Authentication and the current `Workflow.RequiredRole` permission are checked for discovery and execution. Ordinary inbox, task-addressed, legacy instance-action, and multi-instance interrupt routes keep their existing permissions; a request cannot enable an override by supplying an administrator flag or audit identifiers.

Direct overrides ignore task/action roles, assignment, claims, inbox visibility, and the selected flow's condition. They preserve declared required/type/array/input validation, downstream routing, and runtime limits. Default and engine-only flows cannot be selected. Parallel positions are addressed separately; an authored continuation may still cancel a broader scope. Timer-boundary overrides use [administrative batches](#administrative-action-batches).

For multi-instance parents, `forceParent` cancels unfinished children without recording votes, then traverses the selected flow once. `completeAllChildren` completes every unfinished active/pending child with the same selected flow and inputs, records their administrative results, suppresses aggregate routing until all are closed, then traverses that selected flow once. Both modes preserve previously completed children. The current affected-task limit is `WorkflowBatchActions.MaxAffectedTasks`, capped at 10,000.

### GET /api/instances/{id}/administrative-actions

List the instance's active ordinary tasks and multi-instance parents independently of personal inbox eligibility. A multi-instance parent appears once; its affected-task count includes unfinished active and pending children. The database applies the instance filter, count, ordering, and paging. Positions with no selectable direct flow have an empty `actions` array. A known instance with no active positions returns an empty page. Pages beyond the result set return empty `items` and the exact `totalCount`, including page values up to the `int32` maximum.

**Access:** workflow administrator with nonblank actor.

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Exact workflow-instance ID. |
| `page` | query | integer (int32) | No | Defaults to 1; values below 1 become 1. |
| `pageSize` | query | integer (int32) | No | Defaults to 50; clamped to 1–200. |

**Body:** none.

**Success:** `200` [PagedResultOfInstanceAdministrativeActionPositionDto](#schema-pagedresultofinstanceadministrativeactionpositiondto). Each item combines the exact position, its concurrency values, and action definitions including typed input fields. Current variable values are not included by this endpoint. Ordering is position update time descending, position kind, then position ID descending.

**Errors:** `400` invalid instance identifier; `401` unauthenticated or blank actor; `403` workflow-administrator role missing; `404` instance missing. See [error envelopes](#errors-and-concurrency).

```http
GET /api/instances/101/administrative-actions?page=1&pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response excerpt for the [admin-action example](../examples/basics/10-admin-action.json); use the complete linked schemas and values from your actual response:

```json
{
  "items": [{
    "position": {
      "positionKind": "userTask", "positionId": 301, "instanceId": 101,
      "tokenId": 201, "tokenActivationId": "e8a84055-97a8-47eb-b67b-8c8f9580c10d",
      "workflowDefinitionId": 11, "nodeId": 2, "nodeName": "approval1",
      "positionUpdatedAt": "2026-09-10T10:00:00Z", "affectedTaskCount": 1
    },
    "actions": [
      { "flowId": 102, "name": "approval", "targetNodeId": 3, "targetNodeName": "approval2", "variables": [] },
      { "flowId": 106, "name": "cancel", "targetNodeId": 4, "targetNodeName": "end", "variables": [] }
    ]
  }],
  "page": 1, "pageSize": 50, "totalCount": 1
}
```

### POST /api/instances/{id}/administrative-actions

Execute one exact displayed position/action immediately. The server locks the instance and runtime state before creating an audit batch/item, rechecks the exact workflow, token activation, position timestamp, and affected count, and commits execution plus a completed one-item audit atomically. A failed transaction leaves neither a workflow change nor a partial audit. No administrative preparation/execution jobs are created; authored asynchronous steps still require the Worker normally.

**Access:** workflow administrator with nonblank actor; permission is checked again on submission.

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Instance that owns the selected position and token. |

**JSON body:** [ExecuteInstanceAdministrativeActionRequest](#schema-executeinstanceadministrativeactionrequest), limited to 1 MiB. Copy all concurrency values from discovery. `sourceNodeId` is the position's `nodeId`; `flowId` comes from its `actions`. An ordinary task uses `positionKind: "userTask"`; a multi-instance parent uses `"multiInstanceExecution"` and requires an explicit mode. Actor identity, roles, batch/item IDs, and timer identity are server-owned.

**Success:** `200` [AdministrativeActionResultDto](#schema-administrativeactionresultdto), containing refreshed instance detail, the selected position, affected-task count, and the completed audit batch ID. Open that audit through the role-protected [batch detail route](#get-apiadministrative-action-batchesbatchid).

**Errors:** `400` missing/invalid inputs or mode, unsupported/default flow, over-limit selection, or downstream domain failure; `401` unauthenticated or blank actor; `403` current workflow-administrator role missing; `404` missing instance/position/token or cross-instance position/token; `409` stale workflow version, active position, activation, timestamp, or affected count; `413` oversized request; `415` unsupported media type. Refresh after a conflict and require a new selection. Concurrent duplicate submissions advance the position once; there is no direct-action idempotency key or automatic replay.

```http
POST /api/instances/101/administrative-actions HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedWorkflowDefinitionId": 11,
  "sourceNodeId": 2,
  "positionKind": "userTask",
  "positionId": 301,
  "flowId": 102,
  "expectedTokenId": 201,
  "expectedTokenActivationId": "e8a84055-97a8-47eb-b67b-8c8f9580c10d",
  "expectedPositionUpdatedAt": "2026-09-10T10:00:00Z",
  "expectedAffectedTaskCount": 1,
  "multiInstanceMode": null,
  "reason": "Approved operational correction",
  "variables": {}
}
```

Response excerpt:

```json
{
  "instance": { "id": 101, "status": "running" },
  "positionKind": "userTask",
  "positionId": 301,
  "affectedTaskCount": 1,
  "administrativeActionBatchId": 401
}
```

## Administrative action batches

**Authorization:** every route in this family requires workflow-administrator permission and a nonblank authenticated actor, including catalogs, candidate search, batch/item reads, creation, confirmation, cancellation, and retries of completed commands. `Workflow.RequiredRole` is a comma-separated, case-insensitive role list; missing/blank defaults to `admin`, and a custom value replaces that default. Catalog/candidate discovery and execution deliberately bypass normal task role, claim, assignment, and inbox-visibility checks. Administrative selections remain typed flow-input operations and are audited. For immediate execution of one position, use [instance administrative actions](#instance-administrative-actions).

The Worker rechecks the current setting for each preparation item against the stored preparer's roles, and for each execution item against the stored confirmer's roles. Unauthorized preparation becomes `ineligible`; unauthorized execution becomes `skipped` with `errorCode: "authentication_changed"`. Stored roles are snapshots, not a live identity-provider lookup. Role-setting changes affect subsequent checks, not an already authorized executing transaction, committed successes, or committed `asyncAfter` continuations. This is a breaking access change for previously authenticated non-admin batch clients; see [upgrade rules](deployment.md#upgrade-and-compatibility-rules).

Discover an exact workflow version, source user-task node, and action. `actionKind` is `directFlow` or `timerBoundary`; position references use `userTask` or `multiInstanceExecution`. `multiInstanceMode` is `forceParent` or `completeAllChildren` where applicable. `selection.mode` is `explicit` with `positions`, or `allMatching` with a candidate-search snapshot and optional exclusions. Supply an appropriate `boundaryNodeId` for a timer action. Freeze the population with POST, poll until `ready`, inspect items/issues, and confirm using the exact eligible-item count, affected-task count, and batch timestamp. Confirmation queues independent transactions; later staleness can skip an item. Cancellation stops unstarted work and cannot reverse successes.

Requests are limited to 1 MiB for candidate search and creation. A batch is bounded by `WorkflowBatchActions.MaxAffectedTasks`, at most 10,000 affected tasks. Reasons are at most 1,000 Unicode scalars; optional idempotency keys are at most 300 characters. Batch statuses: `preparing`, `ready`, `queued`, `running`, `completed`, `completedWithIssues`, `cancelled`, `failed`; item statuses: `preparing`, `eligible`, `ineligible`, `queued`, `succeeded`, `skipped`, `failed`, `cancelled`. Preparation/execution requires the Worker.

`multiInstanceMode` is required for a direct-flow action on a multi-instance parent. It must be absent/null for ordinary tasks and for every timer-boundary action, including a timer attached to a multi-instance task.

### GET /api/administrative-actions/workflows

List exact workflow versions containing administrative batch source nodes.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` array of [WorkflowSummaryDto](#schema-workflowsummarydto).
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/administrative-actions/workflows HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### GET /api/workflows/{workflowId}/administrative-actions/nodes

List ordinary and multi-instance user-task source nodes in an exact workflow version.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` array of [AdministrativeActionSourceNodeDto](#schema-administrativeactionsourcenodedto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/workflows/11/administrative-actions/nodes HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### GET /api/workflows/{workflowId}/nodes/{sourceNodeId}/administrative-actions

List direct flows and attached timer-boundary actions without normal task authorization filtering.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `sourceNodeId` | path | integer (int32) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` array of [AdministrativeActionSummaryDto](#schema-administrativeactionsummarydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/workflows/11/nodes/2/administrative-actions HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### POST /api/administrative-actions/candidates/search

Search active ordinary-task and multi-instance execution positions at an exact node. Pages beyond the result set return empty `items` and the exact `totalCount`, including page values up to the `int32` maximum.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [AdministrativeActionCandidateSearchRequest](#schema-administrativeactioncandidatesearchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [PagedResultOfAdministrativeActionCandidateDto](#schema-pagedresultofadministrativeactioncandidatedto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/administrative-actions/candidates/search HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "workflowDefinitionId": 11,
  "sourceNodeId": 2,
  "positionKind": "userTask",
  "includeVariables": true,
  "page": 1,
  "pageSize": 50
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/administrative-action-batches

Freeze a selection and asynchronously prepare an administrative-action batch.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateAdministrativeActionBatchRequest](#schema-createadministrativeactionbatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `202` [AdministrativeActionBatchDetailDto](#schema-administrativeactionbatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/administrative-action-batches HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "workflowDefinitionId": 11,
  "sourceNodeId": 2,
  "actionKind": "directFlow",
  "flowId": 201,
  "boundaryNodeId": null,
  "multiInstanceMode": null,
  "reason": "Approved operational correction",
  "variables": {
    "reviewNote": "Approved by operations"
  },
  "selection": {
    "mode": "explicit",
    "positions": [
      {
        "positionKind": "userTask",
        "positionId": 301
      }
    ],
    "allMatching": null,
    "excludedPositions": null
  },
  "idempotencyKey": "admin-action-001"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 202 Accepted
Location: /api/administrative-action-batches/401
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "preparing",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### GET /api/administrative-action-batches

List durable batches using workflow, actor, status and paging selectors.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `workflowDefinitionId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `status` | query | string | No | Optional lifecycle status filter; see family vocabulary. |
| `preparedBy` | query | string | No | Optional preparation actor filter. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfAdministrativeActionBatchSummaryDto](#schema-pagedresultofadministrativeactionbatchsummarydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/administrative-action-batches?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/administrative-action-batches/{batchId}

Read the frozen request, progress, actor snapshots and durable job references.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [AdministrativeActionBatchDetailDto](#schema-administrativeactionbatchdetaildto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/administrative-action-batches/401 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "ready",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### GET /api/administrative-action-batches/{batchId}/items

List retained per-item preparation and execution results.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `status` | query | string | No | Optional lifecycle status filter; see family vocabulary. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfAdministrativeActionBatchItemDto](#schema-pagedresultofadministrativeactionbatchitemdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/administrative-action-batches/401/items?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/administrative-action-batches/{batchId}/confirm

Idempotently confirm the displayed eligible set and queue independent execution.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [ConfirmAdministrativeActionBatchRequest](#schema-confirmadministrativeactionbatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [AdministrativeActionBatchDetailDto](#schema-administrativeactionbatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/administrative-action-batches/401/confirm HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedEligibleItemCount": 1,
  "expectedAffectedTaskCount": 1,
  "expectedBatchUpdatedAt": "2026-09-09T10:00:00Z"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "queued",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### POST /api/administrative-action-batches/{batchId}/cancel

Stop unstarted items without reversing successful administrative actions.

**Access:** Workflow administrator with nonblank actor. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [CancelAdministrativeActionBatchRequest](#schema-canceladministrativeactionbatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [AdministrativeActionBatchDetailDto](#schema-administrativeactionbatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/administrative-action-batches/401/cancel HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "reason": "Stop remaining work"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "cancelled",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

## Version-change batches

Every route requires workflow-administrator access. Search one exact `sourceWorkflowId`, select explicit instance IDs or `allMatching` with a filter and exclusions, and supply a published `targetWorkflowId` in the same workflow family plus a reason. Candidate selection only finds currently running instances; compatibility is prepared per instance and is rechecked at execution.

Creation returns `202` with a frozen population. Inspect the ready batch and its per-item blockers/warnings, then confirm using all three returned counts (eligible, ineligible, warning) and `expectedBatchUpdatedAt`. The Worker changes instances independently; a batch is not one all-or-nothing transaction. Cancellation does not undo completed switches. Source/target definition IDs and observed instance versions are retained in batch audit. Candidate/create bodies are limited to 1 MiB. Statuses follow the durable prepare/ready/queued/running/completed/completedWithIssues/cancelled/failed lifecycle; item errors and counts identify blocked or stale work.

Capacity is limited by `WorkflowVersionChanges.MaxBatchInstances` to at most 10,000 instances. Reasons are at most 1,000 characters and optional idempotency keys at most 300. Item statuses are `preparing`, `eligible`, `ineligible`, `queued`, `succeeded`, `skipped`, `failed`, `cancelled`.

### POST /api/instance-version-change-batches/candidates/search

Search running instances on one exact source workflow version.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [InstanceVersionChangeCandidateSearchRequest](#schema-instanceversionchangecandidatesearchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [PagedResultOfInstanceVersionChangeCandidateDto](#schema-pagedresultofinstanceversionchangecandidatedto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instance-version-change-batches/candidates/search HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "filter": {
    "sourceWorkflowId": 11
  },
  "includeVariables": false,
  "page": 1,
  "pageSize": 50
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/instance-version-change-batches

Freeze and asynchronously prepare an instance version-change batch.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateInstanceVersionChangeBatchRequest](#schema-createinstanceversionchangebatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `202` [InstanceVersionChangeBatchDetailDto](#schema-instanceversionchangebatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instance-version-change-batches HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "sourceWorkflowId": 11,
  "targetWorkflowId": 12,
  "reason": "Adopt compatible definition",
  "selection": {
    "mode": "explicit",
    "instanceIds": [
      101
    ],
    "filter": null,
    "excludedInstanceIds": null
  },
  "idempotencyKey": "version-change-001"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 202 Accepted
Location: /api/instance-version-change-batches/401
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "preparing",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### GET /api/instance-version-change-batches

List durable batches using workflow, actor, status and paging selectors.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `sourceWorkflowId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `targetWorkflowId` | query | integer (int64) | No | Optional exact selector; omission does not add this filter. |
| `status` | query | string | No | Optional lifecycle status filter; see family vocabulary. |
| `preparedBy` | query | string | No | Optional preparation actor filter. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfInstanceVersionChangeBatchSummaryDto](#schema-pagedresultofinstanceversionchangebatchsummarydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instance-version-change-batches?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/instance-version-change-batches/{batchId}

Read the frozen request, progress, actor snapshots and durable job references.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [InstanceVersionChangeBatchDetailDto](#schema-instanceversionchangebatchdetaildto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instance-version-change-batches/401 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "ready",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### GET /api/instance-version-change-batches/{batchId}/items

List retained per-item preparation and execution results.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `status` | query | string | No | Optional lifecycle status filter; see family vocabulary. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfInstanceVersionChangeBatchItemDto](#schema-pagedresultofinstanceversionchangebatchitemdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instance-version-change-batches/401/items?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/instance-version-change-batches/{batchId}/confirm

Confirm the displayed compatibility result and queue independent execution.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [ConfirmInstanceVersionChangeBatchRequest](#schema-confirminstanceversionchangebatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [InstanceVersionChangeBatchDetailDto](#schema-instanceversionchangebatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instance-version-change-batches/401/confirm HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedEligibleItemCount": 1,
  "expectedIneligibleItemCount": 0,
  "expectedWarningItemCount": 0,
  "expectedBatchUpdatedAt": "2026-09-09T10:00:00Z"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "queued",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### POST /api/instance-version-change-batches/{batchId}/cancel

Cancel unstarted version changes without reversing successful items.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [CancelInstanceVersionChangeBatchRequest](#schema-cancelinstanceversionchangebatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [InstanceVersionChangeBatchDetailDto](#schema-instanceversionchangebatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instance-version-change-batches/401/cancel HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "reason": "Stop remaining version changes"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "cancelled",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

## Variable-update batches

Every route requires workflow-administrator access. This uses the same raw instance-variable semantics as `PATCH /api/instances/{id}/variables`: authored validation is bypassed, null is stored, and conditional waits/boundaries may react. Select one workflow family with optional exact version filters; multiple versions are grouped into separate durable preparation/execution jobs. Explicit instance IDs or a frozen `allMatching` filter plus exclusions define membership.

Candidate search supports structured sorting, cursor paging and optional current values; its allowed instance sort fields are `id`, `createdAt`, `updatedAt`. Creation freezes common variable writes and returns `202`; review plans/warnings, then confirm with eligible/ineligible/warning counts and the exact batch timestamp. Read `jobs` for all per-version job links, not a single assumed job ID. Each item commits independently. Cancellation stops unstarted work without undoing previous updates. Candidate/create bodies are limited to 1 MiB; the Worker must run.

At most 100 variable writes are accepted per operation. Batch expansion is bounded by `WorkflowVariableUpdates.MaxBatchInstances` (at most 10,000 instances), 100,000 total expanded writes, and 100 MiB expanded payload. Batch and item status vocabulary is the same as [administrative action batches](#administrative-action-batches). Variable outcomes are `added` or `updated`; per-version job phases are `prepare` or `execute`.

### POST /api/instance-variable-update-batches/candidates/search

Search running variable-update candidates in one workflow family.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [InstanceVariableUpdateCandidateSearchRequest](#schema-instancevariableupdatecandidatesearchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [PagedResultOfInstanceVariableUpdateCandidateDto](#schema-pagedresultofinstancevariableupdatecandidatedto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instance-variable-update-batches/candidates/search HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "filter": {
    "workflowKey": "example-api-approval"
  },
  "sort": [
    {
      "field": "updatedAt",
      "direction": "desc"
    }
  ],
  "includeVariables": true,
  "pageSize": 50
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/instance-variable-update-batches

Freeze and asynchronously prepare a variable-update batch.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateInstanceVariableUpdateBatchRequest](#schema-createinstancevariableupdatebatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `202` [InstanceVariableUpdateBatchDetailDto](#schema-instancevariableupdatebatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instance-variable-update-batches HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "workflowKey": "example-api-approval",
  "variables": [
    {
      "name": "reviewRequired",
      "value": true
    }
  ],
  "reason": "Correct active requests",
  "selection": {
    "mode": "explicit",
    "instanceIds": [
      101
    ],
    "filter": null,
    "excludedInstanceIds": null
  },
  "idempotencyKey": "variable-batch-001"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 202 Accepted
Location: /api/instance-variable-update-batches/401
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "preparing",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### GET /api/instance-variable-update-batches

List durable batches using workflow, actor, status and paging selectors.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `status` | query | string | No | Optional lifecycle status filter; see family vocabulary. |
| `preparedBy` | query | string | No | Optional preparation actor filter. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfInstanceVariableUpdateBatchSummaryDto](#schema-pagedresultofinstancevariableupdatebatchsummarydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instance-variable-update-batches?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### GET /api/instance-variable-update-batches/{batchId}

Read the frozen request, progress, actor snapshots and durable job references.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [InstanceVariableUpdateBatchDetailDto](#schema-instancevariableupdatebatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instance-variable-update-batches/401 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "ready",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### GET /api/instance-variable-update-batches/{batchId}/items

List retained per-item preparation and execution results.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `status` | query | string | No | Optional lifecycle status filter; see family vocabulary. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfInstanceVariableUpdateBatchItemDto](#schema-pagedresultofinstancevariableupdatebatchitemdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/instance-variable-update-batches/401/items?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/instance-variable-update-batches/{batchId}/confirm

Confirm the prepared population and queue per-version execution jobs.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [ConfirmInstanceVariableUpdateBatchRequest](#schema-confirminstancevariableupdatebatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [InstanceVariableUpdateBatchDetailDto](#schema-instancevariableupdatebatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instance-variable-update-batches/401/confirm HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedEligibleItemCount": 1,
  "expectedIneligibleItemCount": 0,
  "expectedWarningItemCount": 0,
  "expectedBatchUpdatedAt": "2026-09-09T10:00:00Z"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "queued",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

### POST /api/instance-variable-update-batches/{batchId}/cancel

Cancel unstarted items without reversing successful updates.

**Access:** Workflow administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `batchId` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [CancelInstanceVariableUpdateBatchRequest](#schema-cancelinstancevariableupdatebatchrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [InstanceVariableUpdateBatchDetailDto](#schema-instancevariableupdatebatchdetaildto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/instance-variable-update-batches/401/cancel HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "reason": "Stop remaining updates"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "summary": {
    "id": 401,
    "status": "cancelled",
    "totalItemCount": 1,
    "eligibleItemCount": 0,
    "updatedAt": "2026-09-09T10:00:00Z"
  }
}
```

## Delegation

A self-service grant uses the authenticated actor as `delegator`; only the administrator form accepts another delegator. Grants cover finite UTC intervals `[validFrom, validUntil)` for 1–100 distinct stable workflow keys. Names/keys are limited to 300 characters, reasons to 1,000; self-delegation and invalid intervals are rejected. One response item is created per workflow family.

`direction` is `outgoing` (default) or `incoming`. The `state` filter is acceptance state (`notRequired`, `pending`, `accepted`, `rejected`), not computed active/expired status. Only the designated delegate can accept/reject a pending grant; either participant can revoke/withdraw it. Managed routes and delegation-policy reads/writes require Delegation administrator permission. Lifecycle changes require `expectedUpdatedAt`. A missing family policy is represented by default values and null audit fields; use `expectedUpdatedAt: null` when creating its first policy. Policy changes affect new grants rather than rewriting existing captured acceptance requirements. Delegation preserves original assignment/claim ownership and records who acted for whom.

Without a saved family policy, `requiresAcceptance` defaults to false. Creation also requires `validUntil` to be in the future.

### GET /api/user-delegations

List the current actor’s outgoing or incoming standing grants.

**Access:** Bearer with nonblank actor; participant restrictions apply. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `direction` | query | string | No | outgoing (default) or incoming. |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `state` | query | string | No | notRequired, pending, accepted, or rejected. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfUserDelegationDto](#schema-pagedresultofuserdelegationdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope). See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/user-delegations?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/user-delegations

Create a self-service delegation grant for each requested workflow key.

**Access:** Bearer with nonblank actor; participant restrictions apply. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateUserDelegationRequest](#schema-createuserdelegationrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `201` array of [UserDelegationDto](#schema-userdelegationdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden (missing OIDC API scope); `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-delegations HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "delegate": "backup@example.com",
  "workflowKeys": [
    "example-api-approval"
  ],
  "validFrom": "2026-09-09T10:00:00Z",
  "validUntil": "2026-09-16T10:00:00Z",
  "reason": "Scheduled leave"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 201 Created
Location: /api/user-delegations
Content-Type: application/json

[
  {
    "id": 101,
    "delegator": "reviewer@example.com",
    "delegate": "backup@example.com",
    "workflowKey": "example-api-approval",
    "validFrom": "2026-09-09T10:00:00Z",
    "validUntil": "2026-09-16T10:00:00Z",
    "requiresAcceptance": true,
    "acceptanceState": "pending",
    "updatedAt": "2026-09-09T10:00:00Z",
    "isActive": false
  }
]
```

### POST /api/user-delegations/{id}/accept

Accept a pending grant as its designated delegate.

**Access:** Bearer with nonblank actor; participant restrictions apply. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UserDelegationLifecycleRequest](#schema-userdelegationlifecyclerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserDelegationDto](#schema-userdelegationdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-delegations/101/accept HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Confirmed availability"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "delegator": "reviewer@example.com",
  "delegate": "backup@example.com",
  "workflowKey": "example-api-approval",
  "validFrom": "2026-09-09T10:00:00Z",
  "validUntil": "2026-09-16T10:00:00Z",
  "requiresAcceptance": true,
  "acceptanceState": "accepted",
  "revokedAt": null,
  "updatedAt": "2026-09-09T10:00:00Z",
  "isActive": true
}
```

### POST /api/user-delegations/{id}/reject

Reject a pending grant as its designated delegate.

**Access:** Bearer with nonblank actor; participant restrictions apply. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UserDelegationLifecycleRequest](#schema-userdelegationlifecyclerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserDelegationDto](#schema-userdelegationdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-delegations/101/reject HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Confirmed availability"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "delegator": "reviewer@example.com",
  "delegate": "backup@example.com",
  "workflowKey": "example-api-approval",
  "validFrom": "2026-09-09T10:00:00Z",
  "validUntil": "2026-09-16T10:00:00Z",
  "requiresAcceptance": true,
  "acceptanceState": "rejected",
  "revokedAt": null,
  "updatedAt": "2026-09-09T10:00:00Z",
  "isActive": false
}
```

### POST /api/user-delegations/{id}/revoke

Withdraw or revoke a grant as one of its participants.

**Access:** Bearer with nonblank actor; participant restrictions apply. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UserDelegationLifecycleRequest](#schema-userdelegationlifecyclerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserDelegationDto](#schema-userdelegationdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-delegations/101/revoke HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Confirmed availability"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "delegator": "reviewer@example.com",
  "delegate": "backup@example.com",
  "workflowKey": "example-api-approval",
  "validFrom": "2026-09-09T10:00:00Z",
  "validUntil": "2026-09-16T10:00:00Z",
  "requiresAcceptance": true,
  "acceptanceState": "accepted",
  "revokedAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "isActive": false
}
```

### GET /api/user-delegations/manage

Administratively search grants by id, delegator, delegate, workflow and state.

**Access:** Delegation administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `delegationId` | query | integer (int64) | No | Exact grant id, such as the `delegationId` of a [`delegation.granted`](developer-guide.md#lifecycle-webhooks) webhook; must be positive. |
| `delegator` | query | string | No | Optional exact selector; omission does not add this filter. |
| `delegate` | query | string | No | Optional exact selector; omission does not add this filter. |
| `workflowKey` | query | string | No | Stable authored workflow-family key; URL-encode. |
| `state` | query | string | No | notRequired, pending, accepted, or rejected. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfUserDelegationDto](#schema-pagedresultofuserdelegationdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/user-delegations/manage?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/user-delegations/manage

Create grants on behalf of an explicitly named delegator.

**Access:** Delegation administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateManagedUserDelegationRequest](#schema-createmanageduserdelegationrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `201` array of [UserDelegationDto](#schema-userdelegationdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-delegations/manage HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "delegator": "reviewer@example.com",
  "delegate": "backup@example.com",
  "workflowKeys": [
    "example-api-approval"
  ],
  "validFrom": "2026-09-09T10:00:00Z",
  "validUntil": "2026-09-16T10:00:00Z",
  "reason": "Scheduled leave"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 201 Created
Location: /api/user-delegations/manage
Content-Type: application/json

[
  {
    "id": 101,
    "delegator": "reviewer@example.com",
    "delegate": "backup@example.com",
    "workflowKey": "example-api-approval",
    "validFrom": "2026-09-09T10:00:00Z",
    "validUntil": "2026-09-16T10:00:00Z",
    "requiresAcceptance": true,
    "acceptanceState": "pending",
    "updatedAt": "2026-09-09T10:00:00Z",
    "isActive": false
  }
]
```

### POST /api/user-delegations/manage/{id}/revoke

Administratively revoke a delegation grant.

**Access:** Delegation administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UserDelegationLifecycleRequest](#schema-userdelegationlifecyclerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [UserDelegationDto](#schema-userdelegationdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/user-delegations/manage/101/revoke HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedUpdatedAt": "2026-09-09T10:00:00Z",
  "reason": "Confirmed availability"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 101,
  "delegator": "reviewer@example.com",
  "delegate": "backup@example.com",
  "workflowKey": "example-api-approval",
  "validFrom": "2026-09-09T10:00:00Z",
  "validUntil": "2026-09-16T10:00:00Z",
  "requiresAcceptance": true,
  "acceptanceState": "accepted",
  "revokedAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "isActive": false
}
```

### GET /api/user-delegation-policies/{workflowKey}

Read the family’s acceptance policy or its unpersisted default.

**Access:** Delegation administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | Stable authored workflow-family key; URL-encode. |

**Body:** none.

**Success:** `200` [WorkflowDelegationPolicyDto](#schema-workflowdelegationpolicydto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/user-delegation-policies/example-api-approval HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "workflowKey": "example-api-approval",
  "requiresAcceptance": true,
  "createdBy": "admin@example.com",
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedBy": "admin@example.com",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### PUT /api/user-delegation-policies/{workflowKey}

Create or replace the acceptance policy for future grants.

**Access:** Delegation administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `workflowKey` | path | string | Yes | Stable authored workflow-family key; URL-encode. |

**JSON body:** [UpdateWorkflowDelegationPolicyRequest](#schema-updateworkflowdelegationpolicyrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [WorkflowDelegationPolicyDto](#schema-workflowdelegationpolicydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/user-delegation-policies/example-api-approval HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "requiresAcceptance": true,
  "expectedUpdatedAt": null
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "workflowKey": "example-api-approval",
  "requiresAcceptance": true,
  "createdBy": "admin@example.com",
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedBy": "admin@example.com",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

## Settings

The [built-in engine settings reference](engine-settings.md) describes every recognized engine key, value format, default, seed migration, and change timing. This section owns the management HTTP contracts.

All routes require Settings administrator permission. Engine settings have a string `value`, while workflow settings have a raw JSON `value` for the workflow expression context. Creation selects namespace/key (engine) or namespace/name (workflow); updates replace value/description without renaming the setting. For update/delete round-trip the exact timestamp from the list response. Delete takes `expectedUpdatedAt` in the query, not the body. Invalid identifiers, missing values/timestamps are `400`; duplicate/stale operations are `409`. Ordinary engine values are opaque strings, preserving empty/whitespace/multiline content; each setting consumer interprets the value. The protected `Webhooks.CaptureEnabled` setting accepts only trimmed, case-insensitive `true`/`false`, stores lowercase, and cannot be deleted (`400`). Only the canonical namespace `Webhooks` and key `CaptureEnabled` are accepted; alternate casing and dotted-key representations return `400`. Invalid actor-identity configuration can prevent the next API startup. Namespace/key/name are at most 300 characters and description at most 1,000. Changing the actor identity claim setting requires process restart because identity configuration is latched at startup. No per-ID GET route exists: retrieve settings with the list. The engine setting `AiAuthoring.Models` (matched ignoring case) holds the AI assistant's models and keys: these routes do not list it, and creating, updating or deleting it returns `400`. Manage it through [AI models](#ai-models).

Engine-setting writes require a valid authenticated actor resolved by the server (`401` when missing). Responses add nullable, read-only `createdBy` and `updatedBy`: creation sets both; update preserves the creator and records the current actor. Request bodies cannot choose these values. Legacy actors remain null when unknown. AI model create/update/delete also attribute the containing settings row. Failed or stale writes do not change attribution. Ordinary API saves advance update metadata even for same-value or description-only edits; only an actual capture Boolean toggle creates a webhook management audit entry. See [capture settings](engine-settings.md#webhookscaptureenabled).

### GET /api/engine-settings

List settings and their current optimistic timestamps.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` array of [EngineSettingDto](#schema-enginesettingdto).
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/engine-settings HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### POST /api/engine-settings

Create a setting.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateEngineSettingRequest](#schema-createenginesettingrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `201` [EngineSettingDto](#schema-enginesettingdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/engine-settings HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "namespace": "Example",
  "key": "Example.Enabled",
  "value": "true",
  "description": "Example integration feature flag"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 201 Created
Location: /api/engine-settings/1001
Content-Type: application/json

{
  "id": 1001,
  "namespace": "Example",
  "key": "Example.Enabled",
  "value": "true",
  "description": "Example integration feature flag",
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "createdBy": "settings-admin",
  "updatedBy": "settings-admin"
}
```

### PUT /api/engine-settings/{id}

Replace an existing setting value and description.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UpdateEngineSettingRequest](#schema-updateenginesettingrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [EngineSettingDto](#schema-enginesettingdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/engine-settings/1001 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "value": "false",
  "description": "Example integration feature flag",
  "expectedUpdatedAt": "2026-09-09T10:00:00Z"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 1001,
  "namespace": "Example",
  "key": "Example.Enabled",
  "value": "false",
  "description": "Example integration feature flag",
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:01:00Z",
  "createdBy": "settings-admin",
  "updatedBy": "second-admin"
}
```

### DELETE /api/engine-settings/{id}

Delete a setting using its expected timestamp.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `expectedUpdatedAt` | query | string (date-time) | Yes | Required exact timestamp from the last list/read; URL-encode it. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
DELETE /api/engine-settings/1001?expectedUpdatedAt=2026-09-09T10%3A01%3A00Z HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response:

```http
HTTP/1.1 204 No Content
```

### GET /api/workflow-settings

List settings and their current optimistic timestamps.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` array of [WorkflowSettingDto](#schema-workflowsettingdto).
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/workflow-settings HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### POST /api/workflow-settings

Create a setting.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateWorkflowSettingRequest](#schema-createworkflowsettingrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `201` [WorkflowSettingDto](#schema-workflowsettingdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/workflow-settings HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "namespace": "purchase",
  "name": "approvalLimit",
  "value": 1000,
  "description": "Approval threshold"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 201 Created
Location: /api/workflow-settings/1001
Content-Type: application/json

{
  "id": 1001,
  "namespace": "purchase",
  "name": "approvalLimit",
  "value": 1000,
  "description": "Approval threshold",
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### PUT /api/workflow-settings/{id}

Replace an existing setting value and description.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UpdateWorkflowSettingRequest](#schema-updateworkflowsettingrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [WorkflowSettingDto](#schema-workflowsettingdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/workflow-settings/1001 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "value": 1500,
  "description": "Approval threshold",
  "expectedUpdatedAt": "2026-09-09T10:00:00Z"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 1001,
  "namespace": "purchase",
  "name": "approvalLimit",
  "value": 1500,
  "description": "Approval threshold",
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z"
}
```

### DELETE /api/workflow-settings/{id}

Delete a setting using its expected timestamp.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |
| `expectedUpdatedAt` | query | string (date-time) | Yes | Required exact timestamp from the last list/read; URL-encode it. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
DELETE /api/workflow-settings/1001?expectedUpdatedAt=2026-09-09T10%3A00%3A00Z HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response:

```http
HTTP/1.1 204 No Content
```

## AI models

All routes require Settings administrator permission. They manage the models the editor's [AI assistant](#ai-authoring-and-read-only-validation) offers. Each model has a server-generated `id`, a display `name`, the base URL of an OpenAI-compatible chat-completions API (`endpoint`), the provider's model name (`model`), an optional `reasoningEffort`, and a write-only `apiKey`. Keys are accepted in create and update requests and are never returned. The list order is creation order, and the first model is the assistant's default.

The models are stored as one JSON array in the engine setting `AiAuthoring.Models`. The [engine settings](#settings) routes do not list that row and refuse to create, update or delete it. Each model has its own `revision`: updates and deletes send the exact `expectedRevision` from the last list, and a stale revision returns `409`. Field rules are in [CreateAiModelRequest](#schema-createaimodelrequest); violations return `400`, a duplicate name (ignoring case) returns `409`, and an unknown `id` returns `404`. A stored list that is not valid (only possible through direct database edits) returns `409` until it is repaired. Responses set `Cache-Control: no-store`.

Changing a model's `endpoint`, `model` or `reasoningEffort` makes open assistant conversations return `409 checkpoint_configuration_changed`; replacing only the key keeps them. Deleting a model makes later turns that name it return `400 unsupported_model`.

### GET /api/ai-models

List the configured models in order.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` array of [AiModelSettingDto](#schema-aimodelsettingdto).
**Errors:** `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/ai-models HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example:

```http
HTTP/1.1 200 OK
Content-Type: application/json

[
  {
    "id": "5d0c7b3e1f2a4c6e8b9d0a1b2c3d4e5f",
    "name": "GLM-5.3-Flash (OpenCode Zen)",
    "endpoint": "https://opencode.ai/zen/v1/",
    "model": "glm-5.3-flash",
    "reasoningEffort": "high",
    "revision": 1,
    "createdAt": "2026-10-19T10:00:00Z",
    "updatedAt": "2026-10-19T10:00:00Z"
  }
]
```

### POST /api/ai-models

Add a model. The key is stored and never returned.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateAiModelRequest](#schema-createaimodelrequest).

**Success:** `201` [AiModelSettingDto](#schema-aimodelsettingdto) with `Location: /api/ai-models/{id}`.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/ai-models HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "name": "GLM-5.3-Flash (OpenCode Zen)",
  "endpoint": "https://opencode.ai/zen/v1/",
  "model": "glm-5.3-flash",
  "reasoningEffort": "high",
  "apiKey": "PROVIDER_KEY"
}
```

Response example:

```http
HTTP/1.1 201 Created
Location: /api/ai-models/5d0c7b3e1f2a4c6e8b9d0a1b2c3d4e5f
Content-Type: application/json

{
  "id": "5d0c7b3e1f2a4c6e8b9d0a1b2c3d4e5f",
  "name": "GLM-5.3-Flash (OpenCode Zen)",
  "endpoint": "https://opencode.ai/zen/v1/",
  "model": "glm-5.3-flash",
  "reasoningEffort": "high",
  "revision": 1,
  "createdAt": "2026-10-19T10:00:00Z",
  "updatedAt": "2026-10-19T10:00:00Z"
}
```

### PUT /api/ai-models/{id}

Replace a model's settings. A null or blank `apiKey` keeps the stored key.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | string | Yes | The model's `id` from the list. |

**JSON body:** [UpdateAiModelRequest](#schema-updateaimodelrequest).

**Success:** `200` [AiModelSettingDto](#schema-aimodelsettingdto) with the next `revision`.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/ai-models/5d0c7b3e1f2a4c6e8b9d0a1b2c3d4e5f HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "name": "GLM-5.3-Flash (OpenCode Zen)",
  "endpoint": "https://opencode.ai/zen/v1/",
  "model": "glm-5.3-flash",
  "reasoningEffort": "medium",
  "apiKey": null,
  "expectedRevision": 1
}
```

### DELETE /api/ai-models/{id}

Delete a model and its stored key.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | string | Yes | The model's `id` from the list. |
| `expectedRevision` | query | integer (int64) | Yes | The model's exact `revision` from the last list. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
DELETE /api/ai-models/5d0c7b3e1f2a4c6e8b9d0a1b2c3d4e5f?expectedRevision=2 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response:

```http
HTTP/1.1 204 No Content
```

## Business calendars

All routes require Settings administrator permission. They manage the calendars that a timer `timeDuration` (`timer.calendar`) and a user-task `dueDate` duration (`dueDateCalendar`) can name so that they count working time; see [working-time durations](node-reference.md#working-time-durations) for how durations are counted.

- **Content.** A calendar has a `name` (1–100 letters, digits, `.`, `_`, or `-`, starting with a letter or digit), an optional `description` (at most 1,000 characters), an IANA `timeZone` that the server knows, written with its exact casing, `weeklyHours`, and `holidays`.
- **Weekly hours.** Each weekday has up to ten working periods `{ "start": "HH:mm", "end": "HH:mm" }`, in ascending order and not overlapping; an `end` of `24:00` is midnight. The week needs at least one period. Responses list all seven days, with an empty array for a day without hours.
- **Holidays.** At most 1,000 unique dates from 1900-01-01 to 9998-12-31, each with an optional `name` of up to 200 characters and optional `workingHours`. A holiday without hours is closed; with hours, only those count, for example on a half day.
- **Concurrency.** Names are unique ignoring case, and a duplicate returns `409`. The name cannot change. Updates and deletes send the exact `expectedUpdatedAt` from the last list, and a stale value returns `409`. Validation errors return `400` with an `error` text, and an unknown `id` returns `404`.
- **In use.** A calendar that a published workflow definition, a running instance, or an open job uses cannot be deleted; the `409` lists those reasons. A definition that names a calendar is saved, published, or made the default only when that calendar exists, written with its exact casing; otherwise the workflow routes return `400`.
- **Saved due times.** Editing a calendar never changes a due time that a timer or work item already saved.

### GET /api/business-calendars

List every calendar, ordered by name.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` array of [BusinessCalendarDto](#schema-businesscalendardto).
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency).

```http
GET /api/business-calendars HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example:

```http
HTTP/1.1 200 OK
Content-Type: application/json

[
  {
    "id": 1,
    "name": "examples.weekdays",
    "description": "Monday to Friday, 09:00 to 17:00 UTC, without holidays. Used by the example workflows.",
    "timeZone": "Etc/UTC",
    "weeklyHours": {
      "monday": [{ "start": "09:00", "end": "17:00" }],
      "tuesday": [{ "start": "09:00", "end": "17:00" }],
      "wednesday": [{ "start": "09:00", "end": "17:00" }],
      "thursday": [{ "start": "09:00", "end": "17:00" }],
      "friday": [{ "start": "09:00", "end": "17:00" }],
      "saturday": [],
      "sunday": []
    },
    "holidays": [],
    "createdAt": "2026-10-27T16:52:17+00:00",
    "updatedAt": "2026-10-27T16:52:17+00:00"
  }
]
```

### POST /api/business-calendars

Create a calendar.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateBusinessCalendarRequest](#schema-createbusinesscalendarrequest).

**Success:** `201` [BusinessCalendarDto](#schema-businesscalendardto) with `Location: /api/business-calendars/{id}`.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/business-calendars HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "name": "uk-office",
  "description": "London office",
  "timeZone": "Europe/London",
  "weeklyHours": {
    "monday": [{ "start": "09:00", "end": "12:30" }, { "start": "13:30", "end": "17:30" }],
    "tuesday": [{ "start": "09:00", "end": "12:30" }, { "start": "13:30", "end": "17:30" }],
    "wednesday": [{ "start": "09:00", "end": "12:30" }, { "start": "13:30", "end": "17:30" }],
    "thursday": [{ "start": "09:00", "end": "12:30" }, { "start": "13:30", "end": "17:30" }],
    "friday": [{ "start": "09:00", "end": "13:00" }]
  },
  "holidays": [
    { "date": "2026-12-24", "name": "Christmas Eve", "workingHours": [{ "start": "09:00", "end": "12:00" }] },
    { "date": "2026-12-25", "name": "Christmas Day" }
  ]
}
```

Response example:

```http
HTTP/1.1 201 Created
Location: /api/business-calendars/2
Content-Type: application/json

{
  "id": 2,
  "name": "uk-office",
  "description": "London office",
  "timeZone": "Europe/London",
  "weeklyHours": {
    "monday": [{ "start": "09:00", "end": "12:30" }, { "start": "13:30", "end": "17:30" }],
    "tuesday": [{ "start": "09:00", "end": "12:30" }, { "start": "13:30", "end": "17:30" }],
    "wednesday": [{ "start": "09:00", "end": "12:30" }, { "start": "13:30", "end": "17:30" }],
    "thursday": [{ "start": "09:00", "end": "12:30" }, { "start": "13:30", "end": "17:30" }],
    "friday": [{ "start": "09:00", "end": "13:00" }],
    "saturday": [],
    "sunday": []
  },
  "holidays": [
    { "date": "2026-12-24", "name": "Christmas Eve", "workingHours": [{ "start": "09:00", "end": "12:00" }] },
    { "date": "2026-12-25", "name": "Christmas Day", "workingHours": [] }
  ],
  "createdAt": "2026-10-27T17:05:00+00:00",
  "updatedAt": "2026-10-27T17:05:00+00:00"
}
```

### PUT /api/business-calendars/{id}

Replace a calendar's description, time zone, weekly hours, and holidays. The name cannot change. Timers and work items that start afterward use the new content.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The calendar's `id` from the list. |

**JSON body:** [UpdateBusinessCalendarRequest](#schema-updatebusinesscalendarrequest).

**Success:** `200` [BusinessCalendarDto](#schema-businesscalendardto) with a later `updatedAt`.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/business-calendars/2 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "timeZone": "Europe/London",
  "weeklyHours": {
    "monday": [{ "start": "08:30", "end": "16:30" }],
    "tuesday": [{ "start": "08:30", "end": "16:30" }],
    "wednesday": [{ "start": "08:30", "end": "16:30" }],
    "thursday": [{ "start": "08:30", "end": "16:30" }],
    "friday": [{ "start": "08:30", "end": "16:30" }]
  },
  "holidays": [],
  "description": "London office, summer hours",
  "expectedUpdatedAt": "2026-10-27T17:05:00+00:00"
}
```

### DELETE /api/business-calendars/{id}

Delete a calendar that nothing uses.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | The calendar's `id` from the list. |
| `expectedUpdatedAt` | query | string (date-time) | Yes | The calendar's exact `updatedAt` from the last list, URL-encoded. |

**Body:** none.

**Success:** `204` without a response body.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict when the value is stale or the calendar is in use. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
DELETE /api/business-calendars/2?expectedUpdatedAt=2026-10-27T17%3A05%3A00.0000000%2B00%3A00 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response when a published definition uses the calendar:

```http
HTTP/1.1 409 Conflict
Content-Type: application/json

{ "error": "Business calendar 'uk-office' cannot be deleted: 1 published workflow definition(s) use it." }
```

### POST /api/business-calendars/preview

Compute a due time with a calendar that need not be saved, for checking it before saving. Nothing is stored.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [BusinessCalendarPreviewRequest](#schema-businesscalendarpreviewrequest).

**Success:** `200` [BusinessCalendarPreviewDto](#schema-businesscalendarpreviewdto).
**Errors:** `400` Bad Request for invalid content, a start that is not a local date and time, or a duration that a calendar cannot count; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency).

```http
POST /api/business-calendars/preview HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "timeZone": "Europe/London",
  "weeklyHours": {
    "monday": [{ "start": "09:00", "end": "17:00" }],
    "tuesday": [{ "start": "09:00", "end": "17:00" }],
    "wednesday": [{ "start": "09:00", "end": "17:00" }],
    "thursday": [{ "start": "09:00", "end": "17:00" }],
    "friday": [{ "start": "09:00", "end": "17:00" }]
  },
  "holidays": [],
  "start": "2026-03-27T14:00",
  "duration": "P1D"
}
```

Response example, across the London change to summer time:

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "startAt": "2026-03-27T14:00:00+00:00",
  "dueAt": "2026-03-30T13:00:00+00:00",
  "dueAtLocal": "2026-03-30T14:00:00+01:00"
}
```

### GET /api/business-calendars/time-zones

List the IANA time-zone ids this server knows, in ordinal order, for choosing a calendar's time zone. A Linux host lists every IANA zone; a Windows host lists one IANA zone for each Windows zone. Any id the server resolves is accepted, listed or not.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` array of strings.
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency).

```http
GET /api/business-calendars/time-zones HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example:

```http
HTTP/1.1 200 OK
Content-Type: application/json

["Africa/Abidjan", "America/New_York", "Etc/UTC", "Europe/London"]
```

## Shared variables

Catalog list/detail intentionally contains metadata only; fetch values explicitly from `/value`. The immutable contract is key, type, array/nullability, and optional validation. `hasValue:false` means no assigned value and differs from `hasValue:true,value:null` for a nullable variable. `revision` covers catalog changes; `valueRevision` tracks value changes separately. Current-value reads require Shared-variable administrator or a client with read scope; writes allow that administrator or write scope.

Value/description/lifecycle mutations use `expectedRevision` plus optional `requestId` and `reason`. Reuse request IDs only for the same logical mutation. Archival is blocked by published definitions, running instances, or open jobs using the key; inspect `/lifecycle-blockers` first. Archiving retains history and the contract; reactivation restores use. History is an array with page/pageSize queries, not a PagedResult object. List `status` values are `active` and `archived`; `includeArchived` defaults false. Create/value bodies are limited to 1 MiB, lifecycle/metadata bodies to 64 KiB. Keys must be URL-encoded when placed in a path.

To list archived entries, set both `includeArchived=true` and `status=archived`; the default active-only predicate otherwise remains in effect. Detail and current-value reads can return archived entries. Keys are at most 300 Unicode scalars and cannot use reserved context prefixes. Shared-variable validation is at most 4,000 scalars and binds only `value`; permitted explicit null skips validation. Description/reason are at most 1,000 scalars and requestId at most 300.

**Create-null limitation:** in this checkout, POST creation with `hasValue:true,value:null` returns `400` (value required). To initialize an explicit nullable null, create the contract with `hasValue:false`, then PUT `/value` with `value:null` and the returned revision. Current-value reads distinguish that explicit null from unset using `hasValue`. Mutation `requestId` is scoped by caller kind + caller ID across keys; identical retries return the original saved result, while reuse for another operation/key/body returns `409`.

### GET /api/shared-variables

List deployment-wide shared variables.

**Access:** Shared-variable administrator or shared-variable client with read scope. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `search` | query | string | No | Optional catalog search text. |
| `status` | query | string | No | Optional lifecycle status filter; see family vocabulary. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |
| `includeArchived` | query | boolean | No | Default false. |

**Body:** none.

**Success:** `200` [PagedResultOfSharedVariableMetadataDto](#schema-pagedresultofsharedvariablemetadatadto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/shared-variables?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/shared-variables

Create a deployment-wide shared variable.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateSharedVariableRequest](#schema-createsharedvariablerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `201` [SharedVariableMetadataDto](#schema-sharedvariablemetadatadto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/shared-variables HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "key": "approval-limit",
  "dataType": "number",
  "isArray": false,
  "nullable": false,
  "hasValue": true,
  "value": 1000,
  "validation": null,
  "description": "Approval threshold",
  "requestId": "shared-create-001",
  "reason": "Initialize threshold"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 201 Created
Location: /api/shared-variables/approval-limit
Content-Type: application/json

{
  "id": 601,
  "key": "approval-limit",
  "dataType": "number",
  "isArray": false,
  "nullable": false,
  "validation": null,
  "description": "Approval threshold",
  "hasValue": true,
  "status": "active",
  "revision": 1,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "archivedAt": null,
  "valueRevision": 1,
  "historyPrunedAt": null
}
```

### GET /api/shared-variables/{key}

Get a shared variable by its deployment-wide key.

**Access:** Shared-variable administrator or shared-variable client with read scope. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `key` | path | string | Yes | Deployment-wide shared-variable key; URL-encode. |

**Body:** none.

**Success:** `200` [SharedVariableMetadataDto](#schema-sharedvariablemetadatadto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/shared-variables/approval-limit HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 601,
  "key": "approval-limit",
  "dataType": "number",
  "isArray": false,
  "nullable": false,
  "validation": null,
  "description": "Approval threshold",
  "hasValue": true,
  "status": "active",
  "revision": 1,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "archivedAt": null,
  "valueRevision": 1,
  "historyPrunedAt": null
}
```

### PATCH /api/shared-variables/{key}

Update shared-variable description metadata.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `key` | path | string | Yes | Deployment-wide shared-variable key; URL-encode. |

**JSON body:** [UpdateSharedVariableDescriptionRequest](#schema-updatesharedvariabledescriptionrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [SharedVariableMetadataDto](#schema-sharedvariablemetadatadto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PATCH /api/shared-variables/approval-limit HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "description": "Threshold in base currency",
  "expectedRevision": 1,
  "requestId": "shared-description-001",
  "reason": "Clarify units"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 601,
  "key": "approval-limit",
  "dataType": "number",
  "isArray": false,
  "nullable": false,
  "validation": null,
  "description": "Threshold in base currency",
  "hasValue": true,
  "status": "active",
  "revision": 2,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "archivedAt": null,
  "valueRevision": 1,
  "historyPrunedAt": null
}
```

### GET /api/shared-variables/{key}/value

Get the current shared-variable value.

**Access:** Shared-variable administrator or shared-variable client with read scope. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `key` | path | string | Yes | Deployment-wide shared-variable key; URL-encode. |

**Body:** none.

**Success:** `200` [SharedVariableValueDto](#schema-sharedvariablevaluedto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/shared-variables/approval-limit/value HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "key": "approval-limit",
  "hasValue": true,
  "value": 1000,
  "revision": 1,
  "updatedAt": "2026-09-09T10:00:00Z",
  "valueRevision": 1
}
```

### PUT /api/shared-variables/{key}/value

Update a shared-variable value using optimistic concurrency.

**Access:** Shared-variable administrator or shared-variable client with write scope. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `key` | path | string | Yes | Deployment-wide shared-variable key; URL-encode. |

**JSON body:** [UpdateSharedVariableValueRequest](#schema-updatesharedvariablevaluerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [SharedVariableValueDto](#schema-sharedvariablevaluedto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/shared-variables/approval-limit/value HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "value": 1500,
  "expectedRevision": 1,
  "requestId": "shared-value-001",
  "reason": "Update threshold"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "key": "approval-limit",
  "hasValue": true,
  "value": 1500,
  "revision": 2,
  "updatedAt": "2026-09-09T10:00:00Z",
  "valueRevision": 2
}
```

### POST /api/shared-variables/{key}/archive

Archive an unused shared variable.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `key` | path | string | Yes | Deployment-wide shared-variable key; URL-encode. |

**JSON body:** [ArchiveSharedVariableRequest](#schema-archivesharedvariablerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [SharedVariableMetadataDto](#schema-sharedvariablemetadatadto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/shared-variables/approval-limit/archive HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedRevision": 2,
  "requestId": "shared-archive-001",
  "reason": "No longer referenced"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 601,
  "key": "approval-limit",
  "dataType": "number",
  "isArray": false,
  "nullable": false,
  "validation": null,
  "description": "Approval threshold",
  "hasValue": true,
  "status": "archived",
  "revision": 3,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "archivedAt": "2026-09-09T10:00:00Z",
  "valueRevision": 1,
  "historyPrunedAt": null
}
```

### POST /api/shared-variables/{key}/reactivate

Reactivate an archived shared variable.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `key` | path | string | Yes | Deployment-wide shared-variable key; URL-encode. |

**JSON body:** [ReactivateSharedVariableRequest](#schema-reactivatesharedvariablerequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [SharedVariableMetadataDto](#schema-sharedvariablemetadatadto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/shared-variables/approval-limit/reactivate HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedRevision": 3,
  "requestId": "shared-reactivate-001",
  "reason": "Resume use"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 601,
  "key": "approval-limit",
  "dataType": "number",
  "isArray": false,
  "nullable": false,
  "validation": null,
  "description": "Approval threshold",
  "hasValue": true,
  "status": "active",
  "revision": 4,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "archivedAt": null,
  "valueRevision": 1,
  "historyPrunedAt": null
}
```

### GET /api/shared-variables/{key}/history

List immutable revisions for a shared variable.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `key` | path | string | Yes | Deployment-wide shared-variable key; URL-encode. |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` array of [SharedVariableRevisionDto](#schema-sharedvariablerevisiondto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

Success is a plain revision array despite the page/pageSize query; it is not wrapped in PagedResult.

```http
GET /api/shared-variables/approval-limit/history?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

[]
```

### GET /api/shared-variables/{key}/lifecycle-blockers

Inspect blockers that prevent shared-variable archival.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `key` | path | string | Yes | Deployment-wide shared-variable key; URL-encode. |

**Body:** none.

**Success:** `200` [SharedVariableLifecycleBlockersDto](#schema-sharedvariablelifecycleblockersdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/shared-variables/approval-limit/lifecycle-blockers HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "publishedDefinitionCount": 0,
  "runningInstanceCount": 0,
  "openJobCount": 0,
  "reasons": [],
  "canArchive": true
}
```

## Shared-variable clients

JWT Shared-variable administrator permission is required for every route. Client IDs are administrator-chosen, case-sensitive and immutable. Allowed scopes are `shared-variables.read`, `shared-variables.write`, `signals.throw`, and `signals.read`; they are explicit separate permissions. The two signal scopes let the same client throw signals and read its own broadcasts through the [signal routes](#signals), and either one lets it read the [signal catalog](#signal-catalog). Creation and secret rotation return a generated secret exactly once with `Cache-Control: no-store` and `Pragma: no-cache`. Metadata reads cannot recover it. Update replaces displayName/scopes/expiresAt with `expectedRevision`; revoked clients cannot be used. An optional `expiresAt` must be in the future; it may carry any UTC offset and is stored and returned in UTC. Rotation grace is 0–168 hours, default 24. Revocation immediately invalidates all active secrets. All request bodies are limited to 64 KiB.

### GET /api/shared-variable-clients

List managed shared-variable API clients.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `page` | query | integer (int32) | No | Default 1; see the endpoint family for numbered versus cursor paging. |
| `pageSize` | query | integer (int32) | No | Default 50; maximum 200. |

**Body:** none.

**Success:** `200` [PagedResultOfSharedVariableClientDto](#schema-pagedresultofsharedvariableclientdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/shared-variable-clients?pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "items": [],
  "page": 1,
  "pageSize": 50,
  "totalCount": 0
}
```

### POST /api/shared-variable-clients

Create a managed API client and return its secret once.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateSharedVariableClientRequest](#schema-createsharedvariableclientrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `201` [CreateSharedVariableClientResult](#schema-createsharedvariableclientresult).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/shared-variable-clients HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "clientId": "threshold-service",
  "displayName": "Threshold integration",
  "scopes": [
    "shared-variables.read",
    "shared-variables.write"
  ],
  "expiresAt": null
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 201 Created
Location: /api/shared-variable-clients/701
Cache-Control: no-store
Pragma: no-cache
Content-Type: application/json

{
  "client": {
    "id": 701,
    "clientId": "threshold-service",
    "displayName": "Threshold integration",
    "scopes": [
      "shared-variables.read",
      "shared-variables.write"
    ],
    "status": "active",
    "revision": 1,
    "expiresAt": null,
    "createdAt": "2026-09-09T10:00:00Z",
    "updatedAt": "2026-09-09T10:00:00Z",
    "revokedAt": null
  },
  "clientSecret": "ONE_TIME_GENERATED_SECRET"
}
```

### GET /api/shared-variable-clients/{id}

Get managed shared-variable API-client metadata.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**Body:** none.

**Success:** `200` [SharedVariableClientDto](#schema-sharedvariableclientdto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/shared-variable-clients/701 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 701,
  "clientId": "threshold-service",
  "displayName": "Threshold integration",
  "scopes": [
    "shared-variables.read"
  ],
  "status": "active",
  "revision": 1,
  "expiresAt": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "revokedAt": null
}
```

### PUT /api/shared-variable-clients/{id}

Update API-client metadata and scopes using optimistic concurrency.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [UpdateSharedVariableClientRequest](#schema-updatesharedvariableclientrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [SharedVariableClientDto](#schema-sharedvariableclientdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/shared-variable-clients/701 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "displayName": "Threshold integration",
  "scopes": [
    "shared-variables.read"
  ],
  "expiresAt": null,
  "expectedRevision": 1
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 701,
  "clientId": "threshold-service",
  "displayName": "Threshold integration",
  "scopes": [
    "shared-variables.read"
  ],
  "status": "active",
  "revision": 2,
  "expiresAt": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "revokedAt": null
}
```

### POST /api/shared-variable-clients/{id}/rotate

Rotate an API-client secret with a zero-to-seven-day grace period.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [RotateSharedVariableClientSecretRequest](#schema-rotatesharedvariableclientsecretrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [RotateSharedVariableClientSecretResult](#schema-rotatesharedvariableclientsecretresult).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/shared-variable-clients/701/rotate HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedRevision": 1,
  "gracePeriodHours": 24
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Cache-Control: no-store
Pragma: no-cache
Content-Type: application/json

{
  "client": {
    "id": 701,
    "clientId": "threshold-service",
    "displayName": "Threshold integration",
    "scopes": [
      "shared-variables.read"
    ],
    "status": "active",
    "revision": 2,
    "expiresAt": null,
    "createdAt": "2026-09-09T10:00:00Z",
    "updatedAt": "2026-09-09T10:00:00Z",
    "revokedAt": null
  },
  "clientSecret": "ONE_TIME_GENERATED_REPLACEMENT_SECRET"
}
```

### POST /api/shared-variable-clients/{id}/revoke

Immediately revoke an API client and every active secret.

**Access:** Shared-variable administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | integer (int64) | Yes | Required route identifier; use the actual returned ID. |

**JSON body:** [RevokeSharedVariableClientRequest](#schema-revokesharedvariableclientrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [SharedVariableClientDto](#schema-sharedvariableclientdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` Conflict; `413` Payload Too Large; `415` Unsupported Media Type. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/shared-variable-clients/701/revoke HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "expectedRevision": 2,
  "reason": "Retire integration"
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "id": 701,
  "clientId": "threshold-service",
  "displayName": "Threshold integration",
  "scopes": [
    "shared-variables.read"
  ],
  "status": "revoked",
  "revision": 3,
  "expiresAt": null,
  "createdAt": "2026-09-09T10:00:00Z",
  "updatedAt": "2026-09-09T10:00:00Z",
  "revokedAt": "2026-09-09T10:00:00Z"
}
```

## Retention

Settings administrator permission is required; mutations additionally require a nonblank actor. Categories are `workflowHistory`, `variableHistory`, `nodeActivity`, `administrativeAudits`, `sharedVariableHistory`, `completedJobs`, `resolvedIncidents`, `webhookDeliveries`, `lifecycleEvents`, and `signalBroadcasts`. `retentionDays:null` means keep forever. `signalBroadcasts` ages a finished [signal broadcast](#signals) from its completion and removes it with its payload, deliveries, and job links; a broadcast that is still delivering or has a pending delivery stays protected. `webhookDeliveries` ages from settlement and removes succeeded or discarded deliveries with their attempts; pending, retrying, leased, and failed deliveries stay protected. `lifecycleEvents` ages from the event time and removes only fanned-out events that no delivery references. Neither touches workflow history or reactivation eligibility. Updates use `expectedRevision`. Each instance history policy (`workflowHistory`, `variableHistory`, `nodeActivity`, `administrativeAudits`) carries `processedThrough`: the finish time up to which retention has dealt with finished instances, scanning them in finish order from a saved position; null before its first scan and for the other categories. Preview evaluates a proposed period without saving or deleting, counting what the next runs would meet: for the instance tables, rows of finished instances after the position, so rows that earlier runs left because they are protected are not counted. It samples at most 10,000 rows a table and answers within 3 seconds; reaching either limit, or a lock held too long, returns the counts so far with `isLowerBound: true`, never an error. `/runs` queues or joins a cleanup run using saved policies and returns `202 Location: /api/retention`. The Worker applies bounded deletion and load protection; a run that ends with a category at its turn (`budgetReached`) makes the next run due at once. Pruning instance-owned history permanently prevents reactivation; retained current state and protected audit references are not an instruction to purge an entire workflow.

### GET /api/retention

Get retention policies and cleanup progress.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `200` [RetentionStatusDto](#schema-retentionstatusdto).
**Errors:** `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
GET /api/retention HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "policies": [
    {
      "category": "workflowHistory",
      "retentionDays": 240,
      "revision": 4,
      "updatedAt": "2026-09-01T08:00:00Z",
      "updatedBy": "admin@example.com",
      "isInitialized": true,
      "processedThrough": "2026-01-12T16:41:07.215Z"
    }
  ],
  "currentRun": null,
  "lastRun": null,
  "nextScheduledAt": null,
  "workerLastSeenAt": "2026-09-09T10:00:00Z"
}
```

### PUT /api/retention/policies/{category}

Update a retention period with an optimistic policy revision.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `category` | path | string | Yes | Retention category listed in the family introduction. |

**JSON body:** [UpdateRetentionPolicyRequest](#schema-updateretentionpolicyrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [RetentionPolicyDto](#schema-retentionpolicydto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
PUT /api/retention/policies/completedJobs HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "retentionDays": 90,
  "expectedRevision": 1
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "category": "completedJobs",
  "retentionDays": 90,
  "revision": 2,
  "updatedAt": "2026-09-09T10:00:00Z",
  "updatedBy": "admin@example.com",
  "isInitialized": true
}
```

### POST /api/retention/preview

Preview eligible and protected rows without saving or deleting.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [PreviewRetentionRequest](#schema-previewretentionrequest). Required JSON object; field presence, nullability and defaults are in the linked schema.

**Success:** `200` [RetentionPreviewDto](#schema-retentionpreviewdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency) and the family rules above.

```http
POST /api/retention/preview HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "category": "completedJobs",
  "retentionDays": 90
}
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "category": "completedJobs",
  "cutoff": "2026-06-11T10:00:00Z",
  "tables": [],
  "isLowerBound": false,
  "observedAt": "2026-09-09T10:00:00Z"
}
```

### POST /api/retention/runs

Queue or join cleanup using the saved retention policies.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**Body:** none.

**Success:** `202` [RetentionRunDto](#schema-retentionrundto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict. See [error envelopes](#errors-and-concurrency) and the family rules above.

No request body. This is an asynchronous cleanup request, not an immediate purge.

```http
POST /api/retention/runs HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (object bodies may be excerpts; see the full linked schema):

```http
HTTP/1.1 202 Accepted
Location: /api/retention
Content-Type: application/json

{
  "id": "11111111-1111-4111-8111-111111111111",
  "status": "queued",
  "requestedAt": "2026-09-09T10:00:00Z",
  "requestedBy": "admin@example.com",
  "startedAt": null,
  "completedAt": null,
  "message": null,
  "categories": []
}
```

## Lifecycle webhooks

All routes require Settings administrator permission, including reads and secret rotation. They manage subscriptions that send committed lifecycle events to external receivers, signed according to [Standard Webhooks](https://www.standardwebhooks.com/). The event catalog, payloads, signature verification, retries, and receiver guidance are in the [developer guide](developer-guide.md#lifecycle-webhooks); operations are in [deployment](deployment.md#lifecycle-webhooks).

- **Authority.** A subscription's optional `workflowKey` filters which events match; it grants no authority, and workflow managers cannot manage webhooks.
- **Validation.** `name` is 1–200 characters; `description` at most 1,000. `endpointUrl` is an absolute HTTPS URL of at most 2,048 characters without user information or a fragment, on port 443 unless the operator's allowlist names its host and port. A query string is allowed so tokenized catch URLs work. An IP-literal or `localhost` destination must be public or allowlisted. `eventTypes` is a nonempty list of the fifteen [subscribable types](developer-guide.md#event-catalog); duplicates collapse, the list is stored in catalog order, and `webhook.test` is refused. `workflowKey` must name an existing workflow family exactly. `maxConcurrency` is 1–16, default 4.
- **Confidential URLs.** The full URL can carry a receiver token. Only these settings-administrator reads return it; logs, metrics, audit entries, and error text use the scheme, host, and port (`origin`).
- **States.** Subscriptions are created `paused` (reason `administrator`) so you can configure the receiver and send a test first. `active` subscriptions match new events. A paused subscription holds captured work and matches nothing new; resume never backfills the gap. The Worker pauses a subscription itself on `410 Gone` (reason `receiverGone`) or after 72 hours of continuous receiver backoff (`receiverUnavailable`). `archived` is irreversible: outstanding deliveries are discarded in bounded batches and its keys retire. Only reads remain: edit, pause, resume, test, rotate, and revoke return `409`. So do single and bulk retry and discard of its deliveries, which the Worker discards itself; their list items and detail report `canRetry` and `canDiscard` as `false`. At most 100 subscriptions may be non-archived.
- **Secrets.** Create and rotate return a `whsec_`-prefixed Base64 secret exactly once with `Cache-Control: no-store`; no route returns it again. The server generates 256-bit secrets and stores them only as certificate-protected Data Protection payloads.
- **Revisions.** Management changes use the subscription's `revision` as `expectedRevision`; a stale value returns `409`. Pause takes no revision because pausing is always safe. A changed URL, event set, or family creates an immutable destination revision used only by events captured afterward. Deliveries use their own `revision` for retry and discard.
- **Paging and filters.** Lists use numbered pages (default 50, maximum 200) with exact database counts. A page whose offset, `(page - 1) * pageSize`, exceeds 2,147,483,647 returns `400`. Subscriptions are ordered by creation time, newest first; deliveries by event time, newest first; attempts by number. `from` is inclusive and `to` exclusive; both accept any UTC offset and compare instants. `failureCode` must be one of the [failure codes](#get-apiwebhook-deliveries). Each GET route accepts only its documented query parameters, each at most once and matched without regard to case. Invalid filters, an unknown or repeated query parameter, and any `sort` parameter return `400` rather than being ignored.
- **Key protection.** When the webhook key-ring certificate is missing or unusable, create, rotate, test, resume, and retry return `503`; reads still work.

### GET /api/webhook-event-types

The lifecycle event catalog: schema version, envelope fields, each type's data fields in body order, and the database capture switch, read-only on this endpoint. Edit `Webhooks.CaptureEnabled` through the [settings API](#settings). `capture.changedAt` and `capture.changedBy` describe the latest setting edit, including a same-value or description-only edit.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none; any query parameter returns `400`.

**Body:** none.

**Success:** `200` [WebhookEventCatalogDto](#schema-webhookeventcatalogdto).
**Errors:** `400` Bad Request (a query parameter); `401` Unauthorized; `403` Forbidden. See [error envelopes](#errors-and-concurrency).

```http
GET /api/webhook-event-types HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

Response example (excerpt):

```http
HTTP/1.1 200 OK
Content-Type: application/json

{
  "schemaVersion": 1,
  "envelopeFields": [
    { "name": "schemaVersion", "type": "integer", "nullable": false, "description": "The body schema version; 1 in this release." }
  ],
  "eventTypes": [
    {
      "type": "task.assigned",
      "description": "A non-null assignee was first set or changed to a different actor. Unassignment and claims are excluded.",
      "subscribable": true,
      "dataFields": [
        { "name": "userTaskId", "type": "integer", "nullable": false, "description": "The work item. A multi-instance child is its own work item." }
      ]
    }
  ],
  "capture": { "enabled": false, "changedAt": "2026-11-07T09:00:00+00:00", "changedBy": null }
}
```

### GET /api/webhook-subscriptions

List subscriptions with their current destination, signing-key metadata, receiver health, and outstanding queue counts.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `page` | query | integer (int32) | No | Default 1. |
| `pageSize` | query | integer (int32) | No | Default 50; 1–200. |

**Body:** none.

**Success:** `200` [PagedResultOfWebhookSubscriptionDto](#schema-webhooksubscriptiondto) (`items` of WebhookSubscriptionDto), newest first by creation time.
**Errors:** `400` Bad Request (invalid or too large a page, or any other query parameter, including `sort`); `401` Unauthorized; `403` Forbidden.

```http
GET /api/webhook-subscriptions?page=1&pageSize=50 HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

### POST /api/webhook-subscriptions

Create a paused subscription with its first destination revision and signing key, and return the signing secret once.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Parameters:** none.

**JSON body:** [CreateWebhookSubscriptionRequest](#schema-createwebhooksubscriptionrequest).

**Success:** `201` [WebhookSecretResultDto](#schema-webhooksecretresultdto) with `Location: /api/webhook-subscriptions/{id}` and `Cache-Control: no-store`.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `409` Conflict (100 non-archived subscriptions); `503` key protection unavailable.

```http
POST /api/webhook-subscriptions HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{
  "name": "CRM task feed",
  "description": "Task assignments for the CRM work queue",
  "endpointUrl": "https://crm.example.com/flowbit/events",
  "eventTypes": ["task.created", "task.assigned", "task.completed", "task.cancelled"],
  "workflowKey": "purchase-review",
  "maxConcurrency": 4
}
```

Response example (excerpt):

```http
HTTP/1.1 201 Created
Location: /api/webhook-subscriptions/019a5e2d-6d40-7000-8000-0000000000aa
Cache-Control: no-store
Content-Type: application/json

{
  "subscription": {
    "id": "019a5e2d-6d40-7000-8000-0000000000aa",
    "name": "CRM task feed",
    "state": "paused",
    "pauseReason": "administrator",
    "maxConcurrency": 4,
    "revision": 1,
    "destination": {
      "revisionId": 12,
      "configurationRevision": 1,
      "endpointUrl": "https://crm.example.com/flowbit/events",
      "origin": "https://crm.example.com:443",
      "eventTypes": ["task.created", "task.assigned", "task.completed", "task.cancelled"],
      "workflowKey": "purchase-review"
    },
    "signingKeys": [{ "id": "019a5e2d-6d40-7000-8000-0000000000bb", "status": "current" }]
  },
  "keyId": "019a5e2d-6d40-7000-8000-0000000000bb",
  "secret": "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"
}
```

### GET /api/webhook-subscriptions/{id}

Read one subscription with every destination revision and how many outstanding deliveries still target each.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | Yes | Subscription id. |

**Success:** `200` [WebhookSubscriptionDetailDto](#schema-webhooksubscriptiondetaildto).
**Errors:** `400` Bad Request (a query parameter); `401` Unauthorized; `403` Forbidden; `404` Not Found.

### PUT /api/webhook-subscriptions/{id}

Replace the name, description, URL, event set, workflow family, and maximum concurrency. Only a changed URL, event set, or family creates a destination revision, and it applies to events captured from then on; queued deliveries keep their captured destination. State changes use the routes below.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | Yes | Subscription id. |

**JSON body:** [UpdateWebhookSubscriptionRequest](#schema-updatewebhooksubscriptionrequest).

**Success:** `200` [WebhookSubscriptionDto](#schema-webhooksubscriptiondto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` stale `expectedRevision` or archived.

### POST /api/webhook-subscriptions/{id}/pause

Pause a subscription. It takes no body or expected revision: pausing is always safe, and repeating it changes nothing, including after an automatic pause. A request already sent cannot be recalled.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Success:** `200` [WebhookSubscriptionDto](#schema-webhooksubscriptiondto).
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` archived.

### POST /api/webhook-subscriptions/{id}/resume

Activate a paused subscription, including after an automatic pause, and clear its receiver backoff. Events committed while it was paused are not backfilled.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**JSON body:** [WebhookRevisionRequest](#schema-webhookrevisionrequest).

**Success:** `200` [WebhookSubscriptionDto](#schema-webhooksubscriptiondto). Resuming an active subscription returns it unchanged.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` stale revision, archived, or no usable signing key; `503` key protection unavailable.

```http
POST /api/webhook-subscriptions/019a5e2d-6d40-7000-8000-0000000000aa/resume HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{ "expectedRevision": 1 }
```

### POST /api/webhook-subscriptions/{id}/test

Queue one signed `webhook.test` event for this subscription only. It is delivered even while the subscription is paused, so you can verify the receiver before activating it.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Success:** `202` [WebhookTestResultDto](#schema-webhooktestresultdto) with `Location: /api/webhook-deliveries/{deliveryId}`.
**Errors:** `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` archived or a test still outstanding; `503` key protection unavailable.

### POST /api/webhook-subscriptions/{id}/rotate-secret

Install a new current signing key and return its secret once. With a positive `overlapSeconds` (default 3,600; at most 86,400) the old key becomes `previous` and every request carries a second `v1` signature until the overlap ends. `0` retires the old key immediately. A second rotation during an overlap returns `409` unless the previous key is revoked first.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**JSON body:** [RotateWebhookSecretRequest](#schema-rotatewebhooksecretrequest).

**Success:** `200` [WebhookSecretResultDto](#schema-webhooksecretresultdto) with `Cache-Control: no-store`.
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` stale revision, archived, or overlap in progress; `503` key protection unavailable.

```http
POST /api/webhook-subscriptions/019a5e2d-6d40-7000-8000-0000000000aa/rotate-secret HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{ "expectedRevision": 3, "overlapSeconds": 3600 }
```

### POST /api/webhook-subscriptions/{id}/revoke-previous-secret

Stop signing with the previous key before its overlap ends. Requests already sent may still carry its signature.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**JSON body:** [WebhookRevisionRequest](#schema-webhookrevisionrequest).

**Success:** `200` [WebhookSubscriptionDto](#schema-webhooksubscriptiondto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` stale revision, archived, or no previous key.

### POST /api/webhook-subscriptions/{id}/archive

Archive irreversibly. The gate commits at once; the Worker then discards outstanding deliveries in bounded batches, fences active leases, and retires both keys. Repeating archive returns the archived subscription without new work.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**JSON body:** [WebhookRevisionRequest](#schema-webhookrevisionrequest). `expectedRevision` must always be a positive integer; when the subscription is already archived its value is not compared with the current revision.

**Success:** `202` [WebhookSubscriptionDto](#schema-webhooksubscriptiondto); `archiveSettledAt` is set once the discard work finishes.
**Errors:** `400` Bad Request (including a missing, zero, or negative `expectedRevision`, even when already archived); `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` stale revision.

### POST /api/webhook-subscriptions/{id}/deliveries/retry

Retry up to 1,000 matching failed deliveries of an active subscription, oldest first, each in a new retry generation. The request is safe to repeat; `hasMore` says whether more failed deliveries still match.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**JSON body:** [WebhookBulkDeliveryRequest](#schema-webhookbulkdeliveryrequest). Every field is optional; an empty object matches every failed delivery of the subscription.

**Success:** `200` [WebhookBulkDeliveryResultDto](#schema-webhookbulkdeliveryresultdto).
**Errors:** `400` Bad Request (an invalid filter); `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` the subscription is archived, not active, or has no usable key; `503` key protection unavailable.

```http
POST /api/webhook-subscriptions/019a5e2d-6d40-7000-8000-0000000000aa/deliveries/retry HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
Content-Type: application/json

{ "failureCode": "receiver_rejected", "from": "2026-11-07T00:00:00Z" }
```

Response example:

```http
HTTP/1.1 200 OK
Content-Type: application/json

{ "matched": 37, "changed": 37, "skipped": 0, "hasMore": false }
```

### POST /api/webhook-subscriptions/{id}/deliveries/discard

Discard up to 1,000 matching pending, scheduled, and failed deliveries, oldest first. Deliveries being sent are skipped and counted in `skipped`. Use `revisionId` to discard the outstanding work of a decommissioned destination. An archived subscription returns `409`: the Worker discards its outstanding deliveries itself.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**JSON body:** [WebhookBulkDeliveryRequest](#schema-webhookbulkdeliveryrequest).

**Success:** `200` [WebhookBulkDeliveryResultDto](#schema-webhookbulkdeliveryresultdto).
**Errors:** `400` Bad Request (an invalid filter); `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` the subscription is archived.

### GET /api/webhook-deliveries

Search deliveries. Each event becomes one delivery per subscription that matched it when the event was captured. Each item also says whether retry or discard is currently allowed.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `subscriptionId` | query | string (uuid) | No | Exact subscription. |
| `eventId` | query | string (uuid) | No | Exact event (`webhook-id`). |
| `eventType` | query | string | No | One lifecycle event type, including `webhook.test`. |
| `workflowKey` | query | string | No | Exact workflow family; for a signal broadcast event, the family its scope names. |
| `instanceId` | query | integer (int64) | No | Positive instance id; for a signal broadcast event, the instance of an instance scope. |
| `revisionId` | query | integer (int64) | No | Destination revision the delivery captured. |
| `state` | query | string | No | `pending`, `retryScheduled`, `delivering`, `succeeded`, `failed`, or `discarded`. |
| `failureCode` | query | string | No | Exact [failure code](developer-guide.md#delivery-outcomes) of a failed delivery: `receiver_rejected`, `receiver_gone`, `redirect_refused`, `tls_error`, `destination_denied`, `signing_unavailable`, `response_headers_too_large`, `attempts_exhausted`, `deadline_exceeded`, or `retry_after_beyond_deadline`; any other value returns `400`. Retryable outcomes such as `timeout` are never failure codes: a generation they use up fails with one of the last three. |
| `from` | query | string (date-time) | No | Inclusive event-time lower bound; any UTC offset. URL-encode a `+` as `%2B`. |
| `to` | query | string (date-time) | No | Exclusive event-time upper bound; any UTC offset. |
| `page` | query | integer (int32) | No | Default 1. |
| `pageSize` | query | integer (int32) | No | Default 50; 1–200. |

**Success:** `200` paged result of [WebhookDeliveryDto](#schema-webhookdeliverydto), newest first by event time.
**Errors:** `400` Bad Request (an invalid filter or page, `from` not earlier than `to`, or an unknown, repeated, or `sort` query parameter); `401` Unauthorized; `403` Forbidden.

```http
GET /api/webhook-deliveries?subscriptionId=019a5e2d-6d40-7000-8000-0000000000aa&state=failed HTTP/1.1
Host: localhost:5017
Authorization: Bearer TOKEN
```

### GET /api/webhook-deliveries/{id}

Read one delivery with its exact external event body (the bytes receivers verify), captured destination, retry budget, safe failure code, and whether retry or discard is allowed. Internal recipient identifiers are never returned.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**Success:** `200` [WebhookDeliveryDetailDto](#schema-webhookdeliverydetaildto).
**Errors:** `400` Bad Request (a query parameter); `401` Unauthorized; `403` Forbidden; `404` Not Found (including after retention removed it).

### GET /api/webhook-deliveries/{id}/attempts

List a delivery's attempts by number: acquisition and send-intent times, outcome, HTTP status, duration, and the ids of the keys that signed. An attempt without a send intent was released before any request. Response bodies are never stored.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

| Parameter | Location | Type | Required | Meaning / default |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | Yes | Delivery id. |
| `page` | query | integer (int32) | No | Default 1. |
| `pageSize` | query | integer (int32) | No | Default 50; 1–200. |

**Success:** `200` paged result of [WebhookDeliveryAttemptDto](#schema-webhookdeliveryattemptdto), by attempt number.
**Errors:** `400` Bad Request (an invalid or too large page, or any other query parameter, including `sort`); `401` Unauthorized; `403` Forbidden; `404` Not Found.

### POST /api/webhook-deliveries/{id}/retry

Queue a failed delivery in a new retry generation with its original event id, body, and captured destination; its earlier attempts remain. Requires an active subscription (a paused one for a test delivery) and a usable signing key. A stale revision, including a double click, returns `409` and queues nothing.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**JSON body:** [WebhookRevisionRequest](#schema-webhookrevisionrequest) with the delivery's `revision`.

**Success:** `202` [WebhookDeliveryActionResultDto](#schema-webhookdeliveryactionresultdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` subscription archived or not active, stale revision, or not failed; `503` key protection unavailable.

### POST /api/webhook-deliveries/{id}/discard

Settle a pending, scheduled, or failed delivery as discarded; it is never sent. A delivery being sent returns `409`; only archive fences an active lease. A delivery of an archived subscription returns `409`: the Worker discards its outstanding deliveries itself.

**Access:** Settings administrator. See [authentication](#http-conventions-and-authentication).

**JSON body:** [WebhookRevisionRequest](#schema-webhookrevisionrequest) with the delivery's `revision`.

**Success:** `200` [WebhookDeliveryActionResultDto](#schema-webhookdeliveryactionresultdto).
**Errors:** `400` Bad Request; `401` Unauthorized; `403` Forbidden; `404` Not Found; `409` subscription archived, stale revision, being sent, or already settled.

## Shared JSON schemas

These are the JSON contracts shared by the endpoints above. For request schemas, **Required** identifies required inputs to the operation; **No** means omission is allowed, or the field is conditionally required as described. In particular, StartInstanceRequest has optional individual selectors but requires exactly one of workflowId/workflowKey. Nullable fields accept null only where the surrounding business rule permits it. Definition-model properties have defaults, while node-specific graph/configuration requirements are described in [BPMN support](bpmn-support.md). Response tables mark core fields; optional null properties may be omitted as noted. Numeric values are emitted as JSON numbers; .NET input binding also accepts numeric strings for numeric fields represented that way in OpenAPI. All date-time values use ISO 8601 offsets.

The tables use running development OpenAPI for wire types and source DTOs/handlers for semantic requirements and defaults. OpenAPI marks all positional record constructor parameters required even when actual request deserialization permits omission; the request tables correct that metadata. The default slim start schema is included explicitly because OpenAPI registers only one of the two `201` start response representations. Expand a schema to see every property.

<a id="schema-actorcontextdto"></a>

<details>
<summary>ActorContextDto</summary>

The server-resolved identity used for authenticated workflow operations.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `user` | null or string | Yes | — |
| `roles` | array of string | Yes | Actual normalized roles of the authenticated actor. An empty array means the actor has no role claims. |

</details>

<a id="schema-administrativeactionbatchdetaildto"></a>

<details>
<summary>AdministrativeActionBatchDetailDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `summary` | [AdministrativeActionBatchSummaryDto](#schema-administrativeactionbatchsummarydto) | Yes | — |
| `action` | [AdministrativeActionSummaryDto](#schema-administrativeactionsummarydto) | Yes | — |
| `commonVariables` | object | Yes | — |
| `selection` | [JsonElement](#schema-jsonelement) | Yes | — |
| `preparedByRoles` | array of string | Yes | — |
| `confirmedByRoles` | array of string or null | Yes | — |
| `issues` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `preparationJobId` | null or integer (int64) | Yes | — |
| `executionJobId` | null or integer (int64) | Yes | — |
| `cancelledBy` | null or string | Yes | — |
| `cancellationReason` | null or string | Yes | — |
| `preparedAt` | null or string (date-time) | Yes | — |
| `confirmedAt` | null or string (date-time) | Yes | — |
| `startedAt` | null or string (date-time) | Yes | — |
| `cancelledAt` | null or string (date-time) | Yes | — |

</details>

<a id="schema-administrativeactionbatchitemdto"></a>

<details>
<summary>AdministrativeActionBatchItemDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `batchId` | integer (int64) | Yes | — |
| `positionKind` | string | Yes | — |
| `positionId` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `userTaskId` | null or integer (int64) | Yes | Exact runtime child/normal work-item database ID. |
| `multiInstanceExecutionId` | null or integer (int64) | Yes | — |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `tokenActivationId` | string (uuid) | Yes | — |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `sourceNodeId` | integer (int32) | Yes | — |
| `flowId` | integer (int32) | Yes | — |
| `capturedPositionUpdatedAt` | string (date-time) | Yes | — |
| `timerSubscriptionId` | null or integer (int64) | Yes | — |
| `timerJobId` | null or integer (int64) | Yes | — |
| `capturedTimerOccurrence` | null or integer (int64) | Yes | — |
| `capturedTimerStatus` | null or string | Yes | — |
| `capturedTimerSubscriptionUpdatedAt` | null or string (date-time) | Yes | — |
| `affectedTaskCount` | integer (int32) | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `issues` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `result` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `errorCode` | null or string | Yes | — |
| `errorDescription` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `preparedAt` | null or string (date-time) | Yes | — |
| `startedAt` | null or string (date-time) | Yes | — |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-administrativeactionbatchselectiondto"></a>

<details>
<summary>AdministrativeActionBatchSelectionDto</summary>

mode explicit uses positions; mode allMatching uses allMatching plus optional excludedPositions. Each positionKind/positionId pair identifies exact normal task or MI parent work.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `mode` | string | Yes | explicit or allMatching. |
| `positions` | array of [AdministrativeActionPositionReferenceDto](#schema-administrativeactionpositionreferencedto) or null | No | — |
| `allMatching` | null or [AdministrativeActionCandidateSearchRequest](#schema-administrativeactioncandidatesearchrequest) | No | — |
| `excludedPositions` | array of [AdministrativeActionPositionReferenceDto](#schema-administrativeactionpositionreferencedto) or null | No | — |

</details>

<a id="schema-administrativeactionbatchsummarydto"></a>

<details>
<summary>AdministrativeActionBatchSummaryDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowVersion` | integer (int32) | Yes | — |
| `sourceNodeId` | integer (int32) | Yes | — |
| `sourceNodeName` | string | Yes | — |
| `actionKind` | string | Yes | — |
| `flowId` | integer (int32) | Yes | — |
| `boundaryNodeId` | null or integer (int32) | Yes | — |
| `multiInstanceMode` | null or string | Yes | — |
| `reason` | null or string | Yes | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `preparedBy` | string | Yes | — |
| `confirmedBy` | null or string | Yes | — |
| `totalItemCount` | integer (int32) | Yes | — |
| `totalAffectedTaskCount` | integer (int32) | Yes | — |
| `eligibleItemCount` | integer (int32) | Yes | — |
| `ineligibleItemCount` | integer (int32) | Yes | — |
| `queuedItemCount` | integer (int32) | Yes | — |
| `succeededItemCount` | integer (int32) | Yes | — |
| `skippedItemCount` | integer (int32) | Yes | — |
| `failedItemCount` | integer (int32) | Yes | — |
| `cancelledItemCount` | integer (int32) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-administrativeactioncandidatedto"></a>

<details>
<summary>AdministrativeActionCandidateDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `positionKind` | string | Yes | — |
| `positionId` | integer (int64) | Yes | — |
| `userTaskId` | null or integer (int64) | Yes | Exact runtime child/normal work-item database ID. |
| `multiInstanceExecutionId` | null or integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `tokenActivationId` | string (uuid) | Yes | — |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowVersion` | integer (int32) | Yes | — |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `businessKey` | null or string | Yes | — |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeExternalId` | null or string | Yes | — |
| `positionUpdatedAt` | string (date-time) | Yes | — |
| `affectedTaskCount` | integer (int32) | Yes | — |
| `timerBoundaries` | array of [AdministrativeTimerBoundaryStateDto](#schema-administrativetimerboundarystatedto) | Yes | — |
| `variables` | null or object | No | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |

</details>

<a id="schema-administrativeactioncandidatesearchrequest"></a>

<details>
<summary>AdministrativeActionCandidateSearchRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `sourceNodeId` | integer (int32) | Yes | — |
| `positionKind` | null or string | No | — |
| `positionId` | null or integer (int64) | No | — |
| `instanceId` | null or integer (int64) | No | Runtime workflow-instance database ID. |
| `businessKey` | null or string | No | — |
| `variableFilter` | null or [JsonElement](#schema-jsonelement) | No | Optional typed latest-instance-value predicate; see Filtering and pagination. |
| `excludedPositions` | array of [AdministrativeActionPositionReferenceDto](#schema-administrativeactionpositionreferencedto) or null | No | — |
| `includeVariables` | null or boolean | No | Default false. |
| `page` | null or integer (int32) | No | Default 1. |
| `pageSize` | null or integer (int32) | No | Default 50, maximum 200. |

</details>

<a id="schema-administrativeactionpositionreferencedto"></a>

<details>
<summary>AdministrativeActionPositionReferenceDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `positionKind` | string | Yes | userTask or multiInstanceExecution. |
| `positionId` | integer (int64) | Yes | — |

</details>

<a id="schema-administrativeactionsourcenodedto"></a>

<details>
<summary>AdministrativeActionSourceNodeDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowVersion` | integer (int32) | Yes | — |
| `nodeId` | integer (int32) | Yes | — |
| `name` | string | Yes | — |
| `externalId` | null or string | Yes | — |
| `isMultiInstance` | boolean | Yes | — |

</details>

<a id="schema-administrativeactionresultdto"></a>

<details>
<summary>AdministrativeActionResultDto</summary>

Result of one committed direct instance administrative action. The audit batch contains one succeeded item and is already completed.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instance` | [InstanceDetailDto](#schema-instancedetaildto) | Yes | Actual instance state after routing, including execution positions and history. |
| `positionKind` | string | Yes | `userTask` or `multiInstanceExecution`. |
| `positionId` | integer (int64) | Yes | Selected ordinary-task or parent-execution ID. |
| `affectedTaskCount` | integer (int32) | Yes | One ordinary task or the number of unfinished children affected. |
| `administrativeActionBatchId` | integer (int64) | Yes | Server-created audit reference; use batch detail/items for audit. |

</details>

<a id="schema-executeinstanceadministrativeactionrequest"></a>

<details>
<summary>ExecuteInstanceAdministrativeActionRequest</summary>

All identifiers are positive. The server derives actor identity, roles, and audit IDs. The maximum request body is 1 MiB.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedWorkflowDefinitionId` | integer (int64) | Yes | Exact immutable definition ID from `position.workflowDefinitionId`. |
| `sourceNodeId` | integer (int32) | Yes | Authored source ID from `position.nodeId`. |
| `positionKind` | string | Yes | Exactly `userTask` or `multiInstanceExecution`. |
| `positionId` | integer (int64) | Yes | Exact displayed ordinary-task or parent-execution ID. |
| `flowId` | integer (int32) | Yes | Selectable non-default direct flow from the position's `actions`. |
| `expectedTokenId` | integer (int64) | Yes | `position.tokenId`. |
| `expectedTokenActivationId` | string (uuid) | Yes | Nonempty `position.tokenActivationId`. |
| `expectedPositionUpdatedAt` | string (date-time) | Yes | Exact `position.positionUpdatedAt`, not a client timestamp. |
| `expectedAffectedTaskCount` | integer (int32) | Yes | Positive displayed count; must still match under the runtime locks. |
| `multiInstanceMode` | null or string | No | Required for a multi-instance parent: `forceParent` or `completeAllChildren`; absent/null for an ordinary task. |
| `reason` | null or string | No | Optional trimmed reason, at most 1,000 Unicode scalar values. |
| `variables` | null or object | No | Declared action input name/value map. Required fields must be supplied; unknown/duplicate names and invalid typed values are rejected. |

</details>

<a id="schema-instanceadministrativeactionpositiondto"></a>

<details>
<summary>InstanceAdministrativeActionPositionDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `position` | [AdministrativeActionCandidateDto](#schema-administrativeactioncandidatedto) | Yes | Active ordinary task or one multi-instance parent, including immutable-version and concurrency values. |
| `actions` | array of [AdministrativeActionSummaryDto](#schema-administrativeactionsummarydto) | Yes | Selectable, non-default direct flows; may be empty. Timer actions are excluded. |

</details>

<a id="schema-pagedresultofinstanceadministrativeactionpositiondto"></a>

<details>
<summary>PagedResultOfInstanceAdministrativeActionPositionDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InstanceAdministrativeActionPositionDto](#schema-instanceadministrativeactionpositiondto) | Yes | Positions on this page. |
| `page` | integer (int32) | Yes | One-based numbered page. |
| `pageSize` | integer (int32) | Yes | Maximum positions per page, 1–200. |
| `totalCount` | integer (int64) | Yes | Database count of all matching active positions. |
| `nextCursor` | null or string | No | Omitted for this numbered-page endpoint. |

</details>

<a id="schema-administrativeactionsummarydto"></a>

<details>
<summary>AdministrativeActionSummaryDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowVersion` | integer (int32) | Yes | — |
| `actionKind` | string | Yes | — |
| `flowId` | integer (int32) | Yes | — |
| `flowExternalId` | null or string | Yes | — |
| `name` | string | Yes | — |
| `sourceNodeId` | integer (int32) | Yes | — |
| `sourceNodeName` | string | Yes | — |
| `targetNodeId` | integer (int32) | Yes | — |
| `targetNodeName` | string | Yes | — |
| `targetNodeType` | string | Yes | — |
| `variables` | array of [VariableModel](#schema-variablemodel) | Yes | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `condition` | null or string | No | — |
| `roles` | array of string | No | Role strings; this schema determines whether these represent actor claims or a configured permission list. |
| `boundaryNodeId` | null or integer (int32) | No | — |
| `boundaryNodeName` | null or string | No | — |
| `timer` | null or [TimerDefinitionModel](#schema-timerdefinitionmodel) | No | — |
| `authoredCancelActivity` | null or boolean | No | — |

</details>

<a id="schema-administrativetimerboundarystatedto"></a>

<details>
<summary>AdministrativeTimerBoundaryStateDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `boundaryNodeId` | integer (int32) | Yes | — |
| `timerSubscriptionId` | null or integer (int64) | Yes | — |
| `timerJobId` | null or integer (int64) | Yes | — |
| `status` | null or string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `nextDueAt` | null or string (date-time) | Yes | — |
| `occurrence` | null or integer (int64) | Yes | — |
| `updatedAt` | null or string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `eligible` | boolean | Yes | — |

</details>

<a id="schema-aimodelsettingdto"></a>

<details>
<summary>AiModelSettingDto</summary>

A configured AI model as settings administrators see it. It never contains the API key.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | string | Yes | Stable server-generated identifier; the assistant's `modelId`. |
| `name` | string | Yes | Display name shown to authors. |
| `endpoint` | string | Yes | Normalized base URL of the OpenAI-compatible API. |
| `model` | string | Yes | The provider's model name. |
| `reasoningEffort` | null or string | Yes | `low`, `medium`, `high`, or null when none is sent. |
| `revision` | integer (int64) | Yes | Optimistic concurrency revision, starting at 1. |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp. |

</details>

<a id="schema-archivesharedvariablerequest"></a>

<details>
<summary>ArchiveSharedVariableRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedRevision` | integer (int64) | Yes | Exact current revision from a preceding read. |
| `requestId` | null or string | No | Optional mutation retry identifier; reuse only for the identical logical request. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-assignmentmodel"></a>

<details>
<summary>AssignmentModel</summary>

Represents a variable assignment inside a script task.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `variable` | string | No | The name of the process variable to assign the value to. |
| `expression` | string | No | The expression (NCalc) to evaluate and assign. |

</details>

<a id="schema-assignusertaskrequest"></a>

<details>
<summary>AssignUserTaskRequest</summary>

actorId is nullable in the transport schema but assignment requires a nonblank normalized actor, limited to 300 characters. expectedUpdatedAt is mandatory for concurrency.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `actorId` | null or string | Yes | — |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-businesscalendardto"></a>

<details>
<summary>BusinessCalendarDto</summary>

A business calendar as settings administrators see it.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | Server-generated identifier. |
| `name` | string | Yes | The name workflows use in `timer.calendar` and `dueDateCalendar`; unique ignoring case and fixed after creation. |
| `description` | null or string | Yes | Optional description. |
| `timeZone` | string | Yes | IANA time-zone id in which working periods and holiday dates are read. |
| `weeklyHours` | [BusinessCalendarWeekDto](#schema-businesscalendarweekdto) | Yes | Working periods of each weekday; all seven days are present. |
| `holidays` | array of [BusinessCalendarHolidayDto](#schema-businesscalendarholidaydto) | Yes | Holidays in date order. |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; send it back as `expectedUpdatedAt`. |

</details>

<a id="schema-businesscalendarholidaydto"></a>

<details>
<summary>BusinessCalendarHolidayDto</summary>

A date in the calendar's time zone whose working hours replace the weekday's.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `date` | string (date) | Yes | `yyyy-MM-dd`, from 1900-01-01 to 9998-12-31, unique within the calendar. |
| `name` | null or string | No | Optional label of up to 200 characters. |
| `workingHours` | null or array of [WorkingPeriodDto](#schema-workingperioddto) | No | Omitted or empty: the date is closed. Otherwise only these periods count, for example on a half day. Responses always include the array. |

</details>

<a id="schema-businesscalendarpreviewdto"></a>

<details>
<summary>BusinessCalendarPreviewDto</summary>

The result of a preview.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `startAt` | string (date-time) | Yes | The start as a UTC instant. A local time that the clock skips resolves to the moment the clock jumps; a repeated one to its first occurrence. |
| `dueAt` | string (date-time) | Yes | The due time in UTC. |
| `dueAtLocal` | string (date-time) | Yes | The same due time with the calendar's offset at that moment. |

</details>

<a id="schema-businesscalendarpreviewrequest"></a>

<details>
<summary>BusinessCalendarPreviewRequest</summary>

Computes a due time with a calendar that need not be saved.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `timeZone` | string | Yes | IANA time-zone id, as in [CreateBusinessCalendarRequest](#schema-createbusinesscalendarrequest). |
| `weeklyHours` | [BusinessCalendarWeekDto](#schema-businesscalendarweekdto) | Yes | Working periods of each weekday. |
| `holidays` | null or array of [BusinessCalendarHolidayDto](#schema-businesscalendarholidaydto) | No | Holidays. |
| `start` | string | Yes | Local date and time in the calendar's time zone, `yyyy-MM-ddTHH:mm` or `yyyy-MM-ddTHH:mm:ss`, from 1900 to 9998. |
| `duration` | string | Yes | A duration with whole days and no weeks, such as `P3D`, `PT4H`, or `P1DT4H`. |

</details>

<a id="schema-businesscalendarweekdto"></a>

<details>
<summary>BusinessCalendarWeekDto</summary>

The working periods of each weekday. A missing or empty day has no working hours; the week needs at least one period.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `monday`, `tuesday`, `wednesday`, `thursday`, `friday`, `saturday`, `sunday` | null or array of [WorkingPeriodDto](#schema-workingperioddto) | No | Up to ten periods in ascending order that do not overlap. Responses always include every day. |

</details>

<a id="schema-businesskeymodel"></a>

<details>
<summary>BusinessKeyModel</summary>

Configures the start variable used as a workflow-family business key.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `variable` | string | No | Required scalar string input variable of this start event (message starts use a required mapped field). |
| `uniqueness` | string | No | active (unique among running instances) or all (permanent uniqueness across the workflow family). |

</details>

<a id="schema-callactivityexecutiondto"></a>

<details>
<summary>CallActivityExecutionDto</summary>

One visit to a call activity, with the version it pinned. It never exposes captured values.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `invocationId` | integer (int64) | Yes | The durable identity of this visit. |
| `nodeId` | integer (int32) | Yes | The call node. |
| `nodeName` | null or string | Yes | — |
| `tokenId` | integer (int64) | Yes | The parent token resting at the call. |
| `activationId` | string (uuid) | Yes | The token activation that owns this visit. |
| `state` | string | Yes | `queued`, `running`, `resultReady`, `completed`, `failed`, or `cancelled`. `resultReady` is `running` with a captured result. |
| `outcome` | null or string | Yes | The captured result's outcome once the child has finished: `completed`, `faulted`, or `cancelled`. It is distinct from `childStatus`: an invalid output is `faulted` while the child stays completed. |
| `capacityReserved` | boolean | Yes | Whether the visit holds an admission slot. A queued visit without one was blocked before admission. |
| `childInstanceId` | null or integer (int64) | Yes | Null until the child exists. |
| `childStatus` | null or string | Yes | The child's current status. |
| `openIncidentCount` | integer (int64) | Yes | Open incidents on this visit's own jobs and on the child's durable work. |
| `targetWorkflowKey` | string | Yes | — |
| `childDefinitionId` | null or integer (int64) | Yes | The exact version the visit pinned; null before the child exists. |
| `childDefinitionVersion` | null or integer (int32) | Yes | — |
| `childStartEventId` | null or integer (int32) | Yes | — |
| `createdAt` | string (date-time) | Yes | When the token entered the call. |
| `admittedAt` | null or string (date-time) | Yes | — |
| `startedAt` | null or string (date-time) | Yes | When the child was created. |
| `settledAt` | null or string (date-time) | Yes | — |
| `failureCode` | null or string | Yes | A stable call failure code. |
| `failureDescription` | null or string | Yes | Safe text of at most 1,000 characters. |
| `childFaultCode` | null or string | Yes | The child's error end code, when it faulted there. |
| `automaticMultiInstanceItemId` | null or integer (int64) | No | Automatic-item correlation, omitted for ordinary work. |
| `multiInstanceExecutionId` | null or integer (int64) | No | Owning automatic body, omitted for an ordinary call. |
| `itemIndex` | null or integer (int32) | No | Zero-based automatic item index, omitted for an ordinary call. |

</details>

<a id="schema-callactivitymodel"></a>

<details>
<summary>CallActivityModel</summary>

The configuration of a `callActivity` node. Unknown members and wrong JSON types are refused.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowKey` | string | Yes | Stable key of the family to call. |
| `versionBinding` | null or string | No | Only `publishedDefault`; omitted means the same. |
| `inputMappings` | array of [CallVariableMappingModel](#schema-callvariablemappingmodel) | No | At most 100. `null` is invalid. |
| `outputMappings` | array of [CallVariableMappingModel](#schema-callvariablemappingmodel) | No | At most 100. `null` is invalid. |

</details>

<a id="schema-callcountsdto"></a>

<details>
<summary>CallCountsDto</summary>

Bounded counts of an instance's direct outgoing calls.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `total` | integer (int64) | Yes | — |
| `unsettled` | integer (int64) | Yes | Queued or running calls, including results awaiting delivery. |

</details>

<a id="schema-callerspreviewdto"></a>

<details>
<summary>CallersPreviewDto</summary>

An advisory snapshot of how a family's callers fare against a target version. It reserves nothing and can go stale; the command checks its own rules again.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `mode` | string | Yes | `current`, `candidate`, or `deletion`. |
| `effectiveTargetId` | null or integer (int64) | Yes | The version callers were checked against. |
| `effectiveTargetVersion` | null or integer (int32) | Yes | — |
| `noDefault` | boolean | Yes | True when no published default exists, or would remain after the deletion. |
| `deletionAllowed` | boolean | No | Present only in deletion mode. |
| `deletionBlockers` | array of string | Yes | The existing deletion rules that would refuse the command. |
| `callers` | PagedResult of [WorkflowCallerDto](#schema-workflowcallerdto) | Yes | Returned with the metadata above even when the page is empty. |

</details>

<a id="schema-calltargetvariabledto"></a>

<details>
<summary>CallTargetVariableDto</summary>

One declared input or result of a call target, as the AI assistant receives it. It holds no values.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | — |
| `dataType` | string | Yes | — |
| `isArray` | boolean | Yes | — |
| `required` | boolean | Yes | Whether an input requires a mapping with `required: true`. |
| `mayBeNull` | boolean | Yes | Whether the value can be a whole JSON null. |

</details>

<a id="schema-callvariablemappingmodel"></a>

<details>
<summary>CallVariableMappingModel</summary>

Copies one whole variable through a call. Unknown members and wrong JSON types are refused.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `sourceVariable` | string | Yes | Variable on the source instance. |
| `variable` | string | Yes | Destination; unique within its list ignoring case. |
| `dataType` | string | Yes | `string`, `number`, `boolean`, `date`, `datetime`, or `json`. |
| `isArray` | boolean | No | Defaults to false. |
| `required` | boolean | No | Defaults to false. When true, a missing source or null fails the call. |

</details>

<a id="schema-canceladministrativeactionbatchrequest"></a>

<details>
<summary>CancelAdministrativeActionBatchRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-cancelinstancevariableupdatebatchrequest"></a>

<details>
<summary>CancelInstanceVariableUpdateBatchRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-cancelinstanceversionchangebatchrequest"></a>

<details>
<summary>CancelInstanceVersionChangeBatchRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-cancelsignalbroadcastrequest"></a>

<details>
<summary>CancelSignalBroadcastRequest</summary>

The whole body is optional.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `reason` | null or string | No | Optional cancellation reason, trimmed, at most 1,000 characters; blank means none. Stored as `cancellationReason`. |

</details>

<a id="schema-changeinstanceversionrequest"></a>

<details>
<summary>ChangeInstanceVersionRequest</summary>

Request payload for atomically changing a running instance's workflow version.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `targetWorkflowId` | integer (int64) | Yes | Exact target workflow-version database ID. |
| `expectedSourceWorkflowId` | integer (int64) | Yes | — |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |
| `reason` | string | Yes | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-changeinstanceversionresultdto"></a>

<details>
<summary>ChangeInstanceVersionResultDto</summary>

The updated instance and audit entry returned after a workflow version change.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instance` | [InstanceDetailDto](#schema-instancedetaildto) | Yes | — |
| `versionChange` | [InstanceVersionChangeAuditDto](#schema-instanceversionchangeauditdto) | Yes | — |

</details>

<a id="schema-changeusertaskflowrolesrequest"></a>

<details>
<summary>ChangeUserTaskFlowRolesRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `flowId` | integer (int32) | Yes | — |
| `roles` | array of string | Yes | Replacement action allowlist; same limits and explicit-empty behavior as task roles. |

</details>

<a id="schema-changeusertaskrolesrequest"></a>

<details>
<summary>ChangeUserTaskRolesRequest</summary>

Replaces every editable role list for the specified waiting activation.

Supply all editable action role lists from GET /roles. roles/flows cannot be null; empty role lists are intentionally unrestricted. Lists: at most 100 roles, at most 300 Unicode scalars per normalized role. reason is optional.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedRolePolicyId` | integer (int64) | Yes | Exact current immutable policy ID; complete replacement, with identical-stale retry support. |
| `roles` | array of string | Yes | Replacement task allowlist; explicit empty is unrestricted. At most 100 roles, each at most 300 Unicode scalars after trimming. |
| `flows` | array of [ChangeUserTaskFlowRolesRequest](#schema-changeusertaskflowrolesrequest) | Yes | Every editable selectable non-default action for role replacement. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-completioninfodto"></a>

<details>
<summary>CompletionInfoDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `kind` | string | Yes | — |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeExternalId` | null or string | Yes | — |
| `completedAt` | string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-complexgatewaystatedto"></a>

<details>
<summary>ComplexGatewayStateDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `gatewayNodeId` | integer (int32) | Yes | — |
| `phase` | string | Yes | waitingForStart, waitingForReset, or interruptedDraining. |
| `cycle` | integer (int32) | Yes | — |
| `contributingFlowIds` | array of integer (int32) | Yes | — |
| `remainingFlowIds` | array of integer (int32) | Yes | — |
| `drainingTokenIds` | array of integer (int64) | Yes | — |
| `activeExecutionId` | null or integer (int64) | Yes | — |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |

</details>

<a id="schema-conditionaldefinitionmodel"></a>

<details>
<summary>ConditionalDefinitionModel</summary>

Defines an intermediate conditional catch or conditional boundary event. The condition is an NCalc expression over statically declared, persisted instance variables. A missing delivery mode has the same meaning as `atomic`.

deliveryMode: atomic (default) or durableAsync. Conditions are bounded observable persisted instance-variable expressions; see BPMN support.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `condition` | string | No | — |
| `deliveryMode` | null or string | No | atomic (default) or durableAsync. |

</details>

<a id="schema-confirmadministrativeactionbatchrequest"></a>

<details>
<summary>ConfirmAdministrativeActionBatchRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedEligibleItemCount` | integer (int32) | Yes | — |
| `expectedAffectedTaskCount` | integer (int32) | Yes | — |
| `expectedBatchUpdatedAt` | string (date-time) | Yes | Exact ready-batch summary.updatedAt; do not use a client timestamp. |

</details>

<a id="schema-confirminstancevariableupdatebatchrequest"></a>

<details>
<summary>ConfirmInstanceVariableUpdateBatchRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedEligibleItemCount` | integer (int32) | Yes | — |
| `expectedIneligibleItemCount` | integer (int32) | Yes | — |
| `expectedWarningItemCount` | integer (int32) | Yes | — |
| `expectedBatchUpdatedAt` | string (date-time) | Yes | Exact ready-batch summary.updatedAt; do not use a client timestamp. |

</details>

<a id="schema-confirminstanceversionchangebatchrequest"></a>

<details>
<summary>ConfirmInstanceVersionChangeBatchRequest</summary>

Confirms the exact prepared population using server-returned counts and an optimistic batch timestamp.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedEligibleItemCount` | integer (int32) | Yes | — |
| `expectedIneligibleItemCount` | integer (int32) | Yes | — |
| `expectedWarningItemCount` | integer (int32) | Yes | — |
| `expectedBatchUpdatedAt` | string (date-time) | Yes | Exact ready-batch summary.updatedAt; do not use a client timestamp. |

</details>

<a id="schema-createadministrativeactionbatchrequest"></a>

<details>
<summary>CreateAdministrativeActionBatchRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `sourceNodeId` | integer (int32) | Yes | — |
| `actionKind` | string | Yes | directFlow or timerBoundary. |
| `flowId` | integer (int32) | Yes | — |
| `boundaryNodeId` | null or integer (int32) | No | Required for timerBoundary actions; null for directFlow. |
| `multiInstanceMode` | null or string | No | Required forceParent or completeAllChildren for directFlow on MI; null/omitted for normal tasks and all timerBoundary actions. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `variables` | null or object | No | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `selection` | [AdministrativeActionBatchSelectionDto](#schema-administrativeactionbatchselectiondto) | Yes | — |
| `idempotencyKey` | null or string | No | Optional logical-operation retry key. Not the start-node HTTP idempotency header. |

</details>

<a id="schema-createaimodelrequest"></a>

<details>
<summary>CreateAiModelRequest</summary>

Adds an AI model for the editor assistant.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | Display name shown to authors; 1–100 characters, unique ignoring case. |
| `endpoint` | string | Yes | Base URL of an OpenAI-compatible chat-completions API, at most 2,000 characters. HTTPS, or HTTP on a loopback host; no user information, query, fragment or `chat/completions` suffix. Normalized with a trailing slash. |
| `model` | string | Yes | The provider's model name sent with every request; 1–200 characters. |
| `reasoningEffort` | null or string | No | `low`, `medium`, `high`; null, blank or `none` sends no reasoning effort. |
| `apiKey` | string | Yes | Write-only provider key, 16–4,096 characters without control characters. Never returned. |

</details>

<a id="schema-createbusinesscalendarrequest"></a>

<details>
<summary>CreateBusinessCalendarRequest</summary>

Creates a business calendar.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | 1–100 letters, digits, `.`, `_`, or `-`, starting with a letter or digit; trimmed and unique ignoring case. |
| `timeZone` | string | Yes | An IANA time-zone id that the server knows, written with its exact casing, such as `Europe/London`. Windows ids are rejected. |
| `weeklyHours` | [BusinessCalendarWeekDto](#schema-businesscalendarweekdto) | Yes | Working periods of each weekday. |
| `holidays` | null or array of [BusinessCalendarHolidayDto](#schema-businesscalendarholidaydto) | No | Up to 1,000 holidays. |
| `description` | null or string | No | At most 1,000 characters; blank means none. |

</details>

<a id="schema-createenginesettingrequest"></a>

<details>
<summary>CreateEngineSettingRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `namespace` | null or string | No | — |
| `key` | string | Yes | — |
| `value` | string | Yes | — |
| `description` | null or string | No | — |

</details>

<a id="schema-createinstancevariableupdatebatchrequest"></a>

<details>
<summary>CreateInstanceVariableUpdateBatchRequest</summary>

Freezes and asynchronously prepares a variable-update batch.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `variables` | array of [InstanceVariableWriteDto](#schema-instancevariablewritedto) | Yes | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `selection` | [InstanceVariableUpdateBatchSelectionDto](#schema-instancevariableupdatebatchselectiondto) | Yes | — |
| `idempotencyKey` | null or string | No | Optional logical-operation retry key. Not the start-node HTTP idempotency header. |

</details>

<a id="schema-createinstanceversionchangebatchrequest"></a>

<details>
<summary>CreateInstanceVersionChangeBatchRequest</summary>

Creates and asynchronously prepares a version-change batch.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `sourceWorkflowId` | integer (int64) | Yes | Exact source workflow-version database ID. |
| `targetWorkflowId` | integer (int64) | Yes | Exact target workflow-version database ID. |
| `reason` | string | Yes | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `selection` | [InstanceVersionChangeBatchSelectionDto](#schema-instanceversionchangebatchselectiondto) | Yes | — |
| `idempotencyKey` | null or string | No | Optional logical-operation retry key. Not the start-node HTTP idempotency header. |

</details>

<a id="schema-createmanageduserdelegationrequest"></a>

<details>
<summary>CreateManagedUserDelegationRequest</summary>

Administrative form of delegation creation. The authenticated administrator remains the creation actor while string CreateManagedUserDelegationRequest.Delegator is the represented user.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `delegator` | string | Yes | — |
| `delegate` | string | Yes | — |
| `workflowKeys` | array of string | Yes | — |
| `validFrom` | string (date-time) | Yes | — |
| `validUntil` | string (date-time) | Yes | Required finite instant later than validFrom and in the future. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-createsharedvariableclientrequest"></a>

<details>
<summary>CreateSharedVariableClientRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `clientId` | string | Yes | Trimmed immutable identifier: 3–100 ASCII characters from A–Z, a–z, 0–9, dot, underscore, colon or hyphen. Case-sensitive. |
| `displayName` | string | Yes | Required nonblank name, at most 300 Unicode scalars. |
| `scopes` | array of string | Yes | Nonempty list of exact-case shared-variables.read, shared-variables.write, signals.throw, and/or signals.read. |
| `expiresAt` | null or string (date-time) | No | Null or a future ISO 8601 instant. |

</details>

<a id="schema-createsharedvariableclientresult"></a>

<details>
<summary>CreateSharedVariableClientResult</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `client` | [SharedVariableClientDto](#schema-sharedvariableclientdto) | Yes | — |
| `clientSecret` | string | Yes | Returned only by creation/rotation; never recoverable from metadata. |

</details>

<a id="schema-createsharedvariablerequest"></a>

<details>
<summary>CreateSharedVariableRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `key` | string | Yes | Nonblank key, at most 300 Unicode scalars; reserved sys./config./setting./mi./gateway. prefixes are prohibited. |
| `dataType` | string | Yes | string, number, boolean, date, datetime, or json; arrays use isArray. |
| `isArray` | boolean | No | — Default: `false`. |
| `nullable` | boolean | No | — Default: `false`. |
| `hasValue` | boolean | No | False means unset; true with null is an explicit null value. Default: `false`. |
| `value` | null or [JsonElement](#schema-jsonelement) | No | Conditionally required when hasValue is true; omit when creating an unset variable. See the create-null limitation in Shared variables. |
| `validation` | null or string | No | Optional expression at most 4000 Unicode scalars using the parameter value; no alias-key binding. Explicit permitted null skips validation. NCalc built-in functions must use NCalc's spelling, such as `if` and `Max`; another casing returns `400`, because it would reject every non-null value. |
| `description` | null or string | No | — |
| `requestId` | null or string | No | Optional identifier up to 300 scalars, scoped by caller kind and caller ID across keys. Identical retries return the original result; reuse for a different key/operation/body returns 409. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-createsignalcatalogentryrequest"></a>

<details>
<summary>CreateSignalCatalogEntryRequest</summary>

Creates a [signal catalog](#signal-catalog) entry, and is the candidate of a preview. Every member but the name can change later. Unknown members and wrong JSON types fail binding.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | null or string | Yes | The signal name, under the signal-name rule; required by validation. |
| `description` | null or string | No | What the signal means; at most 1,000 characters; blank means none. |
| `fields` | null or array of [SignalCatalogFieldDto](#schema-signalcatalogfielddto) | No | At most 100 payload fields, in order; null or empty means a throw sends no payload. |
| `throwRoles` | null or array of string | No | At most 100 roles that narrow who may throw, cancel, or retry the name, on top of `Signals.RequiredRole`. |
| `allowClients` | boolean | No | Whether managed API clients may throw the name. Default: `true`. |
| `allowWorkflows` | boolean | No | Whether workflows may throw the name. Default: `true`. |

</details>

<a id="schema-createuserdelegationrequest"></a>

<details>
<summary>CreateUserDelegationRequest</summary>

Creates one standing delegation grant for each requested workflow family. The authenticated caller is always used as the delegator.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `delegate` | string | Yes | — |
| `workflowKeys` | array of string | Yes | — |
| `validFrom` | string (date-time) | Yes | — |
| `validUntil` | string (date-time) | Yes | Required finite instant later than validFrom and in the future. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-createworkflowrequest"></a>

<details>
<summary>CreateWorkflowRequest</summary>

Request payload for creating a new workflow definition.

definition is the complete editor JSON. publish defaults false. The engine validates graph, expressions, role sources, variables and feature availability before saving.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `definition` | [WorkflowModel](#schema-workflowmodel) | Yes | The structural JSON model of the workflow to create. |
| `publish` | boolean | No | Whether to publish this workflow immediately after creation. Default: `false`. |

</details>

<a id="schema-createworkflowsettingrequest"></a>

<details>
<summary>CreateWorkflowSettingRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `namespace` | null or string | No | — |
| `name` | string | Yes | — |
| `value` | [JsonElement](#schema-jsonelement) | Yes | — |
| `description` | null or string | No | — |

</details>

<a id="schema-delegatedtaskaccessdto"></a>

<details>
<summary>DelegatedTaskAccessDto</summary>

Identifies a standing grant used to act on a task while preserving its original assignee or claimant.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `delegationId` | integer (int64) | Yes | — |
| `actingFor` | string | Yes | — |

</details>

<a id="schema-distributableusertasksearchrequest"></a>

<details>
<summary>DistributableUserTaskSearchRequest</summary>

Advanced task-distribution search request.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `taskId` | null or integer (int64) | No | — |
| `instanceId` | null or integer (int64) | No | Runtime workflow-instance database ID. |
| `workflowId` | null or integer (int64) | No | Exact immutable workflow-version database ID. |
| `businessKey` | null or string | No | — |
| `nodeId` | null or integer (int32) | No | — |
| `nodeExternalId` | null or string | No | — |
| `owner` | null or string | No | — |
| `ownership` | null or string | No | — |
| `variableFilter` | null or [JsonElement](#schema-jsonelement) | No | Optional typed latest-instance-value predicate; see Filtering and pagination. |
| `includeVariables` | null or boolean | No | Default false. |
| `page` | null or integer (int32) | No | Default 1. |
| `pageSize` | null or integer (int32) | No | Default 50, maximum 200. |

</details>

<a id="schema-enginesettingdto"></a>

<details>
<summary>EngineSettingDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `namespace` | null or string | Yes | — |
| `key` | string | Yes | — |
| `value` | string | Yes | — |
| `description` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-edit timestamp, including same-value saves; preserve exact precision for optimistic commands. |
| `createdBy` | null or string | Yes | Read-only authenticated actor recorded at creation; null for unknown historical attribution. Preserved on updates. |
| `updatedBy` | null or string | Yes | Read-only authenticated actor of the latest successful edit; null when historically unknown. |

</details>

<a id="schema-executionpositiondto"></a>

<details>
<summary>ExecutionPositionDto</summary>

One durable execution-token position exposed by instance APIs.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeExternalId` | null or string | Yes | — |
| `nodeType` | string | Yes | — |
| `tokenStatus` | string | Yes | active, completed, faulted, cancelled, or merged. |
| `arrivedViaFlowId` | null or integer (int32) | Yes | — |
| `terminationReason` | null or string | Yes | Why the token ended. An uncaught automatic multi-instance body failure uses `multiInstanceFailed`; its stable, value-free fault code identifies the source/result failure. |
| `userTaskId` | null or integer (int64) | Yes | Exact runtime child/normal work-item database ID. |
| `multiInstanceExecutionId` | null or integer (int64) | Yes | — |
| `activationId` | null or string (uuid) | No | — |
| `waitState` | null or string | No | — |
| `waitingJobId` | null or integer (int64) | No | — |
| `waitingTimerSubscriptionId` | null or integer (int64) | No | — |
| `call` | null or [ExecutionPositionCallDto](#schema-executionpositioncalldto) | No | Present while the token waits at a call. |
| `multiInstanceActivityKind` | null or string | No | `userTask` or the automatic activity kind; automatic body progress is in `automaticMultiInstances`. |

</details>

<a id="schema-executionpositioncalldto"></a>

<details>
<summary>ExecutionPositionCallDto</summary>

What a token resting on a call is waiting for. It remains an execution token, not a user task.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `invocationId` | integer (int64) | Yes | — |
| `state` | string | Yes | `queued`, `running`, or `resultReady`. |
| `capacityReserved` | boolean | Yes | False while the call is blocked before admission. |
| `childInstanceId` | null or integer (int64) | Yes | — |

</details>

<a id="schema-faultinfodto"></a>

<details>
<summary>FaultInfoDto</summary>

Business-facing fault information snapshotted when an instance enters an error end event.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `code` | null or string | Yes | Stable authored code, or null for a legacy definition. |
| `description` | string | Yes | Authored description, falling back to the error end node name. |

</details>

<a id="schema-flownodemodel"></a>

<details>
<summary>FlowNodeModel</summary>

Represents a flow node (event, task, gateway) inside a workflow.

Type-specific requirements and defaults are in BPMN support. Missing cancelActivity means interrupting; conditional deliveryMode defaults atomic; synchronous execution is the default unless applicable async flags are enabled.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int32) | No | The unique integer ID of the node. |
| `name` | string | No | The name of the node. |
| `externalId` | null or string | No | The user-defined external ID of the node. |
| `attributes` | array of [WorkflowAttributeModel](#schema-workflowattributemodel) | No | Ordered string metadata attached to this node. |
| `type` | string | No | The type of the flow node (e.g. userTask, serviceTask, gateway, etc.). Default: `"userTask"`. |
| `asyncBefore` | boolean | No | Creates a durable transaction boundary before this task activity is activated. Omitted/false preserves the historical synchronous behavior. Default: `false`. |
| `asyncAfter` | boolean | No | Creates a durable transaction boundary after this task activity completes and before its outgoing sequence flow is traversed. Default: `false`. |
| `job` | null or [JobPolicyModel](#schema-jobpolicymodel) | No | — |
| `timer` | null or [TimerDefinitionModel](#schema-timerdefinitionmodel) | No | — |
| `conditional` | null or [ConditionalDefinitionModel](#schema-conditionaldefinitionmodel) | No | — |
| `cancelActivity` | null or boolean | No | Timer, conditional, and signal boundary events: true interrupts the attached activity; false creates a sibling branch while the activity remains active. Missing values normalize to true. |
| `laneId` | null or integer (int32) | No | The ID of the lane this node resides in. |
| `x` | integer (int32) | No | The X coordinate on the designer canvas. |
| `y` | integer (int32) | No | The Y coordinate on the designer canvas. |
| `roles` | array of string | No | The roles authorized to claim or act on this userTask. |
| `rolesVariable` | null or string | No | Declared string-array variable resolved once when this user task is created. |
| `requiresClaim` | boolean | No | Whether the task requires claiming before actions can be taken. Default: `false`. |
| `claimMode` | string | No | fresh (default), previous, or fromNode; fromNode also requires inheritClaimFromNodeId. Default: `"fresh"`. |
| `inheritClaimFromNodeId` | null or integer (int32) | No | The node ID from which to inherit the claim when claimMode is fromNode. |
| `variables` | array of [VariableModel](#schema-variablemodel) or null | No | Start input declarations. Message starts use typed outputMappings instead of a separate variables declaration section. |
| `service` | null or [ServiceTaskModel](#schema-servicetaskmodel) | No | — |
| `message` | null or [MessageCatchModel](#schema-messagecatchmodel) | No | — |
| `signal` | null or [SignalEventModel](#schema-signaleventmodel) | No | The four signal events only: the signal name with typed payload mappings on `intermediateSignalCatchEvent` and `signalBoundaryEvent`, or with a scope and payload on `intermediateSignalThrowEvent` and `signalEndEvent`. See [signal configuration](node-reference.md#signal-configuration). |
| `businessKey` | null or [BusinessKeyModel](#schema-businesskeymodel) | No | — |
| `idempotency` | null or [IdempotencyModel](#schema-idempotencymodel) | No | — |
| `scriptFormat` | string | No | ncalc (default) or javascript. Default: `"ncalc"`. |
| `assignments` | array of [AssignmentModel](#schema-assignmentmodel) | No | Ordered list of assignments executed in NCalc format. |
| `script` | null or string | No | The JavaScript code body to execute (for script tasks). |
| `usesFlowInfo` | null or boolean | No | Whether a JavaScript script task may read instance-wide sequence-flow evidence through `execution.getFlowInfo`. Null is retained only while loading older definitions so the migrator can infer the historical direct call shape; normalized definitions always carry an explicit value. |
| `assignee` | null or string | No | Optional NCalc expression that resolves the direct task assignee. |
| `requiresAssignment` | boolean | No | Whether this user task must have a direct assignee before it is exposed to, or can be acted on by, workflow users. Default: `false`. |
| `assignmentMode` | string | No | fresh (default), previous, or fromNode; fromNode also requires inheritAssignmentFromNodeId. Default: `"fresh"`. |
| `inheritAssignmentFromNodeId` | null or integer (int32) | No | The user-task node whose latest completed work item supplies an inherited assignment. |
| `inboxVisibilityCondition` | null or string | No | Optional bounded expression evaluated by PostgreSQL to decide whether this user task belongs in a caller's inbox and may be accessed by that caller. Blank values normalize to null. |
| `dueDate` | null or string | No | Optional due date: a fixed ISO-8601 duration counted from work-item creation, a fixed date-time with an offset, or an NCalc expression that gives either one as text. User tasks only. |
| `dueDateCalendar` | null or string | No | Optional name of the [business calendar](#business-calendars) whose working time a `dueDate` duration counts. User tasks only; requires `dueDate`. See [working-time durations](node-reference.md#working-time-durations). |
| `priority` | null or string | No | Optional NCalc expression giving the task's priority as a whole number; higher values are more urgent. User tasks only. |
| `multiInstance` | null or [MultiInstanceModel](#schema-multiinstancemodel) | No | — |
| `attachedToRef` | null or integer (int32) | No | Authored host node ID for the boundary. Allowed hosts depend on error/timer/conditional/signal boundary type; see [boundary host rules](node-reference.md#boundary-host-rules). |
| `errorVariable` | null or string | No | The variable name where the failure reason is written when caught. |
| `errorMatch` | null or [ErrorBoundaryMatchModel](#schema-errorboundarymatchmodel) | No | errorBoundaryEvent on a REST service task only: the HTTP statuses this boundary catches. Absent or null means it catches every failure. |
| `errorCode` | null or string | No | Stable, business-facing fault code thrown by an errorEndEvent. |
| `errorDescription` | null or string | No | Optional public description for the fault thrown by an errorEndEvent. The node name is used at runtime when this value is omitted. |
| `activationCondition` | null or string | No | Complex gateway only: the NCalc expression that decides when the current start/reset phase is enabled. IncomingCount(flowId) and TotalIncomingCount() are available while evaluating this expression. |
| `gatewayRef` | null or integer (int32) | No | Scoped interrupt event only: the split gateway whose nearest active runtime activation is interrupted when this event is entered. |
| `joinCancellation` | null or [JoinCancellationModel](#schema-joincancellationmodel) | No | — |
| `callActivity` | null or [CallActivityModel](#schema-callactivitymodel) | No | `callActivity` nodes only. See the [node reference](node-reference.md#callactivity). |
| `callOnly` | boolean | No | `startEvent` selected by `initialEventId` only. Omitted when false; public start routes refuse such a start. |

</details>

<a id="schema-gatewayexecutiondto"></a>

<details>
<summary>GatewayExecutionDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `gatewayNodeId` | integer (int32) | Yes | — |
| `gatewayType` | string | Yes | — |
| `direction` | string | Yes | split or merge. |
| `phase` | null or string | Yes | start or reset for Complex firings; null for gateway executions without phases. |
| `cycle` | null or integer (int32) | Yes | — |
| `selectedFlowIds` | array of integer (int32) | Yes | — |
| `parentExecutionId` | null or integer (int64) | Yes | — |
| `status` | string | Yes | active, joined, completed, interrupted, or cancelled. |
| `completionReason` | null or string | Yes | — |
| `interruptingNodeId` | null or integer (int32) | Yes | — |
| `interruptingTokenId` | null or integer (int64) | Yes | — |
| `totalBranchCount` | integer (int32) | Yes | — |
| `activeBranchCount` | integer (int32) | Yes | — |
| `completedBranchCount` | integer (int32) | Yes | — |
| `mergedBranchCount` | integer (int32) | Yes | — |
| `interruptedBranchCount` | integer (int32) | Yes | — |
| `cancelledBranchCount` | integer (int32) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-idempotencymodel"></a>

<details>
<summary>IdempotencyModel</summary>

Configures the header-sourced transport retry key for an entry event.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `headerName` | string | No | Required HTTP header used to receive the transport key. |
| `variable` | string | No | Declared implicit required string variable; populate only from the configured HTTP header. |

</details>

<a id="schema-inboxitemdto"></a>

<details>
<summary>InboxItemDto</summary>

Represents a user task in the inbox of an actor.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | integer (int64) | Yes | The database ID of the workflow instance. |
| `userTaskId` | integer (int64) | Yes | The exact work-item ID represented by this inbox row. |
| `multiInstanceExecutionId` | null or integer (int64) | Yes | The owning multi-instance execution, when applicable. |
| `itemIndex` | null or integer (int32) | Yes | The zero-based multi-instance item index. |
| `itemValue` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `assignee` | null or string | Yes | The snapshotted direct username assignment, when present. |
| `multiInstance` | null or [MultiInstanceProgressDto](#schema-multiinstanceprogressdto) | Yes | — |
| `workflowId` | integer (int64) | Yes | The database ID of the workflow version. |
| `workflowName` | string | Yes | The name of the workflow. |
| `businessKey` | null or string | Yes | The normalized domain business key, when configured. |
| `businessKeyUniqueness` | null or string | Yes | The snapshotted active/all uniqueness policy. |
| `currentNodeId` | integer (int32) | Yes | The ID of the current userTask flow node. |
| `currentNodeName` | string | Yes | The name of the current userTask flow node. |
| `currentNodeExternalId` | null or string | Yes | The user-defined external ID of the current flow node. |
| `nodeRoles` | array of string | Yes | The roles allowed to claim/act on this userTask. |
| `requiresClaim` | boolean | Yes | Indicates whether the task must be claimed before taking any actions. |
| `requiresAssignment` | boolean | Yes | Indicates whether an explicit assignee is required before regular users can discover or act on the task. |
| `claimedBy` | null or string | Yes | The username of the actor who has currently claimed the task. |
| `claimedByMe` | boolean | Yes | True if the current caller is the one who claimed this task. |
| `canClaim` | boolean | Yes | True if the current caller is authorized to claim this task based on role constraints. |
| `canAct` | boolean | Yes | True if the current caller is authorized to act on this task. |
| `createdAt` | string (date-time) | Yes | Deprecated alias for TaskCreatedAt. |
| `updatedAt` | string (date-time) | Yes | Deprecated alias for TaskUpdatedAt. |
| `taskCreatedAt` | string (date-time) | Yes | The timestamp when this user-task work item was created. |
| `taskUpdatedAt` | string (date-time) | Yes | The timestamp when this user-task work item was last updated. |
| `instanceCreatedAt` | string (date-time) | Yes | The timestamp when the owning workflow instance was created. |
| `instanceUpdatedAt` | string (date-time) | Yes | The timestamp when the owning workflow instance was last updated. |
| `variables` | null or object | No | Gets the latest instance variable values when explicitly requested. |
| `sharedVariables` | array of [SharedVariableBindingMetadataDto](#schema-sharedvariablebindingmetadatadto) or null | No | — |
| `delegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |
| `dueAt` | null or string (date-time) | No | The due time saved when the work item was created, in UTC. Omitted when the task has none. |
| `priority` | null or integer (int32) | No | The priority saved when the work item was created; higher values are more urgent. Omitted when the task has none. |
| `dueStatus` | null or string | No | `overdue`, `dueSoon`, or `upcoming` for a work item with a due time, computed from the server time and `UserTasks.DueSoonThreshold` when the response is built. Omitted without a due time. |
| `attributes` | array of [WorkflowAttributeModel](#schema-workflowattributemodel) | No | Authored metadata key/value entries; no workflow authorization semantics are implied. |

</details>

<a id="schema-inboxsearchrequest"></a>

<details>
<summary>InboxSearchRequest</summary>

Advanced actor inbox search request.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | null or integer (int64) | No | Runtime workflow-instance database ID. |
| `workflowId` | null or integer (int64) | No | Exact immutable workflow-version database ID. |
| `workflowKey` | null or string | No | Stable authored workflow-family key. |
| `businessKey` | null or string | No | — |
| `nodeId` | null or integer (int32) | No | — |
| `nodeExternalId` | null or string | No | — |
| `dueStatuses` | array of string or null | No | Due statuses to include: `overdue`, `dueSoon`, `upcoming`, or `none` (no due date). A task matching any listed status is included. |
| `dueFrom` | null or string (date-time) | No | Inclusive lower bound on the task's due time. |
| `dueTo` | null or string (date-time) | No | Exclusive upper bound on the task's due time. |
| `minPriority` | null or integer (int32) | No | Inclusive minimum task priority. |
| `maxPriority` | null or integer (int32) | No | Inclusive maximum task priority. |
| `variableFilter` | null or [JsonElement](#schema-jsonelement) | No | Optional typed latest-instance-value predicate; see Filtering and pagination. |
| `sort` | array of [SearchSortDto](#schema-searchsortdto) or null | No | Up to three field/direction clauses; allowed fields depend on endpoint. |
| `includeVariables` | null or boolean | No | Default false. |
| `page` | null or integer (int32) | No | Default 1. |
| `pageSize` | null or integer (int32) | No | Default 50, maximum 200. |

</details>

<a id="schema-incidentdetaildto"></a>

<details>
<summary>IncidentDetailDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `summary` | [IncidentSummaryDto](#schema-incidentsummarydto) | Yes | — |
| `job` | null or [JobSummaryDto](#schema-jobsummarydto) | Yes | — |
| `details` | null or string | Yes | — |
| `resolvedBy` | null or string | Yes | — |

</details>

<a id="schema-incidentsummarydto"></a>

<details>
<summary>IncidentSummaryDto</summary>

Bounded operations projection for an unresolved or historical workflow incident. JobId is the immutable originating job identity; after the configured job retention window a resolved incident can remain without a live job detail until its own retention window expires (initial defaults: 30 and 90 days respectively). Detailed diagnostics are available only from the detail endpoint.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `jobId` | integer (int64) | Yes | — |
| `instanceId` | null or integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `type` | string | Yes | — |
| `status` | string | Yes | open or resolved. |
| `summary` | string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `resolvedAt` | null or string (date-time) | Yes | — |
| `callTargetInstanceId` | integer (int64) | No | On a call message's incident, the instance the message acts on: the parent for `callResume` and the child for `callCancel`. `instanceId` is the sender, which may already have ended. Omitted on every other incident. |
| `automaticMultiInstanceItemId` | null or integer (int64) | No | Automatic-item correlation, omitted for ordinary work. |

</details>

<a id="schema-instancedetaildto"></a>

<details>
<summary>InstanceDetailDto</summary>

Represents full details of a workflow instance, including variable values and history.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | The database ID of the instance. |
| `workflow` | [WorkflowDetailDto](#schema-workflowdetaildto) | Yes | The workflow definition and metadata associated with this instance. |
| `currentNodeId` | integer (int32) | Yes | The ID of the current resting flow node. |
| `currentNodeName` | string | Yes | The name of the current resting flow node. |
| `currentNodeExternalId` | null or string | Yes | The user-defined external ID of the current resting flow node. |
| `status` | string | Yes | The current execution status of the instance. |
| `businessKey` | null or string | Yes | The normalized domain business key, when configured. |
| `businessKeyUniqueness` | null or string | Yes | The snapshotted active/all uniqueness policy. |
| `startedBy` | null or string | Yes | The username of the actor who started the instance. |
| `createdAt` | string (date-time) | Yes | The timestamp when the instance was created. |
| `updatedAt` | string (date-time) | Yes | The timestamp when the instance was last updated. |
| `variables` | array of [InstanceVariableDto](#schema-instancevariabledto) | Yes | The complete list of instance variables and their values. |
| `history` | array of [InstanceHistoryDto](#schema-instancehistorydto) | Yes | The complete execution history of sequence flow hops and resting states. |
| `multiInstance` | null or [MultiInstanceProgressDto](#schema-multiinstanceprogressdto) | Yes | — |
| `userTasks` | null or [UserTaskWorkSummaryDto](#schema-usertaskworksummarydto) | Yes | — |
| `fault` | null or [FaultInfoDto](#schema-faultinfodto) | No | — |
| `finishedAt` | null or string (date-time) | No | — |
| `historyPrunedAt` | null or string (date-time) | No | — |
| `parentCall` | null or [ParentCallSummaryDto](#schema-parentcallsummarydto) | No | The call that started this instance; null for a root. |
| `calls` | null or [CallCountsDto](#schema-callcountsdto) | No | Counts of direct outgoing calls; page through them with `GET /api/instances/{id}/calls`. |
| `lastReactivationTokenId` | null or integer (int64) | No | The root token created by the most recent reactivation, or null when the instance was never reactivated. Execution positions with this token ID or a later one belong to the current run. It remains after history retention. |
| `executionPositions` | array of [ExecutionPositionDto](#schema-executionpositiondto) | No | All exposed token positions; the representative currentNode fields do not imply a single active token. |
| `multiInstances` | array of [MultiInstanceProgressDto](#schema-multiinstanceprogressdto) | No | — |
| `automaticMultiInstances` | array of automatic progress objects | No | Payload-free body counts/concurrency/admission state described under [Multi-instance executions](#multi-instance-executions). Human progress remains in `multiInstance` and `multiInstances`. |
| `gatewayExecutions` | array of [GatewayExecutionDto](#schema-gatewayexecutiondto) | No | — |
| `complexGatewayStates` | array of [ComplexGatewayStateDto](#schema-complexgatewaystatedto) | No | — |
| `completion` | null or [CompletionInfoDto](#schema-completioninfodto) | No | — |
| `versionChanges` | array of [InstanceVersionChangeAuditDto](#schema-instanceversionchangeauditdto) | No | — |
| `variableUpdates` | array of [InstanceVariableUpdateAuditDto](#schema-instancevariableupdateauditdto) | No | Append-only administrative variable-update operations applied to this instance, including the actor, reason, and correlated history rows. |
| `sharedVariables` | array of [SharedVariableBindingMetadataDto](#schema-sharedvariablebindingmetadatadto) | No | — |
| `signalSubscriptions` | array of [SignalSubscriptionDto](#schema-signalsubscriptiondto) | No | The instance's active signal waits, including signal boundaries armed on active hosts, at most 50. Empty for a definition without signal events. |
| `signalSubscriptionCount` | integer (int32) | No | Total active signal waits, which can exceed the listed 50. Default: `0`. |

</details>

<a id="schema-instancediagramhistorycoveragedto"></a>

<details>
<summary>InstanceDiagramHistoryCoverageDto</summary>

Recording and retention coverage for the summary's current-version, all-retained-runs scope. See the [history operation](#get-apiinstancesiddiagram-history) for the reason definitions and counting rules.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `status` | string | Yes | `complete`, `partial`, or `unknown`. Partial takes precedence over unknown when several reasons apply. |
| `reasons` | array of string | Yes | Every applicable reason in deterministic order: `cutover`, `nodeActivityPruned`, `unmappedEvidence`, `conflictingEvidence`, `legacyCoverageUnknown`, `retentionCategoryUnknown`, `multiInstanceEntryUnrecorded`. Empty when coverage is complete. |
| `nodeActivityPrunedAt` | null or string (date-time) | Yes | UTC timestamp of the first actual node-activity deletion, or null when no such deletion is recorded. |

</details>

<a id="schema-instancediagramhistorydto"></a>

<details>
<summary>InstanceDiagramHistoryDto</summary>

Grouped retained node and traversal evidence for one instance's current exact workflow definition. This response contains no workflow JSON, variables, actors, claims, roles, payloads, incidents, or failure text.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowId` | integer (int64) | Yes | Exact immutable workflow-definition database ID displayed by instance detail. |
| `workflowVersion` | integer (int32) | Yes | Version number of that definition. |
| `instanceUpdatedAt` | string (date-time) | Yes | Instance revision read in the same database snapshot as the evidence; match it to displayed detail before applying the summary. |
| `asOf` | string (date-time) | Yes | UTC database snapshot time; the response is not continuously updated. |
| `scope` | string | Yes | Always `currentVersionAllRuns`: the current exact definition across all retained runs. |
| `coverage` | [InstanceDiagramHistoryCoverageDto](#schema-instancediagramhistorycoveragedto) | Yes | Recording and retention coverage, including every applicable reason. |
| `nodes` | array of [InstanceDiagramHistoryNodeDto](#schema-instancediagramhistorynodedto) | Yes | Unique reached node IDs sorted numerically. Empty is a successful result and does not imply complete coverage. |
| `flows` | array of [InstanceDiagramHistoryFlowDto](#schema-instancediagramhistoryflowdto) | Yes | Unique sequence-flow IDs and positive traversal counts sorted numerically. Empty is a successful result and does not imply complete coverage. |

</details>

<a id="schema-instancediagramhistoryflowdto"></a>

<details>
<summary>InstanceDiagramHistoryFlowDto</summary>

One sequence flow with retained traversal evidence attributed to the displayed definition.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `flowId` | integer (int32) | Yes | Authored sequence-flow ID in the displayed definition. |
| `traversalCount` | integer (int64) | Yes | Positive JSON-number count of recorded traversals. Multi-instance children are deduplicated by activation; votes are not additional traversals. |

</details>

<a id="schema-instancediagramhistorynodedto"></a>

<details>
<summary>InstanceDiagramHistoryNodeDto</summary>

One reached node in the displayed definition. Arrival evidence includes pending work and counted incoming traversals; it does not imply successful completion or an available execution-detail record.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `nodeId` | integer (int32) | Yes | Authored flow-node ID in the displayed definition. |

</details>

<a id="schema-instancehistorydto"></a>

<details>
<summary>InstanceHistoryDto</summary>

Represents a single step in the execution history of a workflow instance.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | The unique database ID of the history record. |
| `tokenId` | null or integer (int64) | Yes | The execution token correlated to this history row. |
| `userTaskId` | null or integer (int64) | Yes | The user-task work item correlated to this history row. |
| `multiInstanceExecutionId` | null or integer (int64) | Yes | The multi-instance execution correlated to this row. |
| `itemIndex` | null or integer (int32) | Yes | The zero-based multi-instance item index. |
| `sequenceFlowId` | null or integer (int32) | Yes | Optional. The ID of the sequence flow taken during this step. |
| `fromNodeId` | integer (int32) | Yes | The ID of the source flow node transitioned from. |
| `toNodeId` | integer (int32) | Yes | The ID of the destination flow node transitioned to. |
| `performedBy` | null or string | Yes | The username of the actor who triggered or performed this step. |
| `actorClaims` | null or object of string arrays | No | Selected claims of the actual actor at this event. Repeated values are retained; null/absent means not recorded, `{}` means no selected claims were present. |
| `payload` | null or object | Yes | Optional. The input payload or variables submitted during the transition. |
| `note` | null or string | Yes | Optional. Execution notes describing internal hops or transition kinds. |
| `performedAt` | string (date-time) | Yes | The timestamp when this step was executed. |
| `actingFor` | null or string | No | — |
| `delegationId` | null or integer (int64) | No | — |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `administrativeActionBatchId` | null or integer (int64) | No | — |
| `sharedVariableWrites` | array of [SharedVariableWriteCorrelationDto](#schema-sharedvariablewritecorrelationdto) | No | Value-free shared writes committed by this transition. Shared values are deliberately excluded from the instance-history payload. |

</details>

<a id="schema-instancejobsummarydto"></a>

<details>
<summary>InstanceJobSummaryDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `openCount` | integer (int64) | Yes | — |
| `queuedCount` | integer (int64) | Yes | — |
| `runningCount` | integer (int64) | Yes | — |
| `incidentCount` | integer (int64) | Yes | — |
| `nearestDueAt` | null or string (date-time) | Yes | — |

</details>

<a id="schema-instancereactivationissuedto"></a>

<details>
<summary>InstanceReactivationIssueDto</summary>

A structured finding produced by instance-reactivation validation.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `code` | string | Yes | — |
| `message` | string | Yes | — |
| `nodeId` | null or integer (int32) | No | — |
| `stateId` | null or integer (int64) | No | — |

</details>

<a id="schema-instancereactivationpreviewdto"></a>

<details>
<summary>InstanceReactivationPreviewDto</summary>

The result of a non-mutating check for reactivating a completed or cancelled workflow instance at one of its eligible prior user tasks.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `canReactivate` | boolean | Yes | — |
| `targets` | array of [InstanceReactivationTargetDto](#schema-instancereactivationtargetdto) | Yes | — |
| `blockers` | array of [InstanceReactivationIssueDto](#schema-instancereactivationissuedto) | Yes | — |
| `warnings` | array of [InstanceReactivationIssueDto](#schema-instancereactivationissuedto) | Yes | — |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |

</details>

<a id="schema-instancereactivationtargetdto"></a>

<details>
<summary>InstanceReactivationTargetDto</summary>

A previously visited, top-level ordinary user task that can receive a fresh activation when a terminal workflow instance is reactivated.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeExternalId` | null or string | Yes | — |
| `lastVisitedAt` | string (date-time) | Yes | — |

</details>

<a id="schema-instancesearchrequest"></a>

<details>
<summary>InstanceSearchRequest</summary>

Advanced workflow-instance search request.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `status` | null or string | No | Lifecycle value; see this resource family’s vocabulary. |
| `instanceId` | null or integer (int64) | No | Runtime workflow-instance database ID. |
| `workflowId` | null or integer (int64) | No | Exact immutable workflow-version database ID. |
| `workflowKey` | null or string | No | Stable authored workflow-family key. |
| `businessKey` | null or string | No | — |
| `nodeId` | null or integer (int32) | No | — |
| `nodeExternalId` | null or string | No | — |
| `variableFilter` | null or [JsonElement](#schema-jsonelement) | No | Optional typed latest-instance-value predicate; see Filtering and pagination. |
| `sort` | array of [SearchSortDto](#schema-searchsortdto) or null | No | Up to three field/direction clauses; allowed fields depend on endpoint. |
| `cursor` | null or string | No | Opaque previous nextCursor; omit on first page. |
| `includeVariables` | null or boolean | No | Default false. |
| `page` | null or integer (int32) | No | Default 1. |
| `pageSize` | null or integer (int32) | No | Default 50, maximum 200. |

</details>

<a id="schema-instancesummarydto"></a>

<details>
<summary>InstanceSummaryDto</summary>

Represents a summary of a workflow instance.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | The database ID of the instance. |
| `workflowId` | integer (int64) | Yes | The database ID of the workflow version. |
| `workflowName` | string | Yes | The name of the workflow. |
| `workflowVersion` | integer (int32) | Yes | The version of the workflow definition. |
| `currentNodeId` | integer (int32) | Yes | The ID of the current resting flow node. |
| `currentNodeName` | string | Yes | The name of the current resting flow node. |
| `currentNodeExternalId` | null or string | Yes | The user-defined external ID of the current resting flow node. |
| `status` | string | Yes | The current execution status of the instance. |
| `businessKey` | null or string | Yes | The normalized domain business key, when configured. |
| `businessKeyUniqueness` | null or string | Yes | The snapshotted active/all uniqueness policy. |
| `startedBy` | null or string | Yes | The username of the actor who started the instance. |
| `createdAt` | string (date-time) | Yes | The timestamp when the instance was created. |
| `updatedAt` | string (date-time) | Yes | The timestamp when the instance was last updated. |
| `userTasks` | null or [UserTaskWorkSummaryDto](#schema-usertaskworksummarydto) | Yes | — |
| `variables` | null or object | Yes | Latest instance variable values when explicitly requested; otherwise omitted. |
| `fault` | null or [FaultInfoDto](#schema-faultinfodto) | No | — |
| `executionPositions` | array of [ExecutionPositionDto](#schema-executionpositiondto) | No | All exposed token positions; the representative currentNode fields do not imply a single active token. |
| `completion` | null or [CompletionInfoDto](#schema-completioninfodto) | No | — |
| `jobs` | null or [InstanceJobSummaryDto](#schema-instancejobsummarydto) | No | — |
| `sharedVariables` | array of [SharedVariableBindingMetadataDto](#schema-sharedvariablebindingmetadatadto) or null | No | — |

</details>

<a id="schema-instancevariabledto"></a>

<details>
<summary>InstanceVariableDto</summary>

Represents a variable currently stored in a workflow instance.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | The unique database ID of the variable record. |
| `variableName` | string | Yes | The declared name of the variable. |
| `sourceFlowId` | null or integer (int32) | Yes | Optional. The ID of the sequence flow that was taken when setting this variable. |
| `setBy` | null or string | Yes | The username of the actor or background task that set the variable. |
| `value` | [JsonElement](#schema-jsonelement) | Yes | The JSON value of the variable. |
| `setAt` | string (date-time) | Yes | The timestamp when the variable was set. |
| `actingFor` | null or string | No | — |
| `delegationId` | null or integer (int64) | No | — |
| `instanceVariableUpdateAuditId` | null or integer (int64) | No | — |

</details>

<a id="schema-instancevariableupdateauditdto"></a>

<details>
<summary>InstanceVariableUpdateAuditDto</summary>

Immutable audit for a successful administrative variable update.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `performedBy` | string | Yes | — |
| `performedByRoles` | array of string | Yes | — |
| `reason` | null or string | Yes | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `variables` | array of [InstanceVariableUpdateOutcomeDto](#schema-instancevariableupdateoutcomedto) | Yes | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `performedAt` | string (date-time) | Yes | — |
| `idempotencyKey` | null or string | Yes | Optional logical-operation retry key. Not the start-node HTTP idempotency header. |
| `batchId` | null or integer (int64) | Yes | — |
| `batchItemId` | null or integer (int64) | Yes | — |

</details>

<a id="schema-instancevariableupdatebatchdetaildto"></a>

<details>
<summary>InstanceVariableUpdateBatchDetailDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `summary` | [InstanceVariableUpdateBatchSummaryDto](#schema-instancevariableupdatebatchsummarydto) | Yes | — |
| `selection` | [JsonElement](#schema-jsonelement) | Yes | — |
| `variables` | array of [InstanceVariableWriteDto](#schema-instancevariablewritedto) | Yes | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `preparedByRoles` | array of string | Yes | — |
| `confirmedByRoles` | array of string or null | Yes | — |
| `issues` | array of [InstanceVariableUpdateIssueDto](#schema-instancevariableupdateissuedto) | Yes | — |
| `jobs` | array of [InstanceVariableUpdateBatchJobLinkDto](#schema-instancevariableupdatebatchjoblinkdto) | Yes | — |
| `cancelledBy` | null or string | Yes | — |
| `cancellationReason` | null or string | Yes | — |
| `preparedAt` | null or string (date-time) | Yes | — |
| `confirmedAt` | null or string (date-time) | Yes | — |
| `startedAt` | null or string (date-time) | Yes | — |
| `cancelledAt` | null or string (date-time) | Yes | — |

</details>

<a id="schema-instancevariableupdatebatchitemdto"></a>

<details>
<summary>InstanceVariableUpdateBatchItemDto</summary>

Prepared plan and eventual result for one frozen instance.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `batchId` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `businessKey` | null or string | Yes | — |
| `capturedWorkflowDefinitionId` | integer (int64) | Yes | — |
| `capturedInstanceUpdatedAt` | string (date-time) | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `plan` | array of [InstanceVariableUpdateOutcomePlanDto](#schema-instancevariableupdateoutcomeplandto) | Yes | — |
| `warnings` | array of [InstanceVariableUpdateIssueDto](#schema-instancevariableupdateissuedto) | Yes | — |
| `result` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `updateOperationId` | null or integer (int64) | Yes | — |
| `errorCode` | null or string | Yes | — |
| `errorDescription` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `preparedAt` | null or string (date-time) | Yes | — |
| `startedAt` | null or string (date-time) | Yes | — |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-instancevariableupdatebatchjoblinkdto"></a>

<details>
<summary>InstanceVariableUpdateBatchJobLinkDto</summary>

A durable prepare/execute job associated with one workflow version.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `originalJobId` | integer (int64) | Yes | — |
| `jobId` | null or integer (int64) | Yes | — |
| `phase` | string | Yes | prepare or execute. |
| `workflow` | [WorkflowSummaryDto](#schema-workflowsummarydto) | Yes | — |
| `jobStatus` | null or string | Yes | — |

</details>

<a id="schema-instancevariableupdatebatchselectiondto"></a>

<details>
<summary>InstanceVariableUpdateBatchSelectionDto</summary>

mode explicit uses instanceIds; mode allMatching uses filter plus optional excludedInstanceIds.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `mode` | string | Yes | explicit or allMatching. |
| `instanceIds` | array of integer (int64) or null | No | — |
| `filter` | null or [InstanceVariableUpdateCandidateFilterDto](#schema-instancevariableupdatecandidatefilterdto) | No | — |
| `excludedInstanceIds` | array of integer (int64) or null | No | — |

</details>

<a id="schema-instancevariableupdatebatchsummarydto"></a>

<details>
<summary>InstanceVariableUpdateBatchSummaryDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `preparedBy` | string | Yes | — |
| `confirmedBy` | null or string | Yes | — |
| `reason` | null or string | Yes | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `variableCount` | integer (int32) | Yes | — |
| `workflowDefinitionCount` | integer (int32) | Yes | — |
| `totalItemCount` | integer (int32) | Yes | — |
| `eligibleItemCount` | integer (int32) | Yes | — |
| `ineligibleItemCount` | integer (int32) | Yes | — |
| `warningItemCount` | integer (int32) | Yes | — |
| `queuedItemCount` | integer (int32) | Yes | — |
| `succeededItemCount` | integer (int32) | Yes | — |
| `skippedItemCount` | integer (int32) | Yes | — |
| `failedItemCount` | integer (int32) | Yes | — |
| `cancelledItemCount` | integer (int32) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-instancevariableupdatecandidatedto"></a>

<details>
<summary>InstanceVariableUpdateCandidateDto</summary>

One running instance available to a variable-update batch.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `workflowName` | string | Yes | — |
| `workflowVersion` | integer (int32) | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `businessKey` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `executionPositions` | array of [ExecutionPositionDto](#schema-executionpositiondto) | Yes | All exposed token positions; the representative currentNode fields do not imply a single active token. |
| `variables` | null or object | No | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `jobs` | null or [InstanceJobSummaryDto](#schema-instancejobsummarydto) | No | — |

</details>

<a id="schema-instancevariableupdatecandidatefilterdto"></a>

<details>
<summary>InstanceVariableUpdateCandidateFilterDto</summary>

Server-authoritative filters for variable-update candidates.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `workflowId` | null or integer (int64) | No | Exact immutable workflow-version database ID. |
| `instanceId` | null or integer (int64) | No | Runtime workflow-instance database ID. |
| `businessKey` | null or string | No | — |
| `nodeId` | null or integer (int32) | No | — |
| `nodeExternalId` | null or string | No | — |
| `variableFilter` | null or [JsonElement](#schema-jsonelement) | No | Optional typed latest-instance-value predicate; see Filtering and pagination. |

</details>

<a id="schema-instancevariableupdatecandidatesearchrequest"></a>

<details>
<summary>InstanceVariableUpdateCandidateSearchRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `filter` | [InstanceVariableUpdateCandidateFilterDto](#schema-instancevariableupdatecandidatefilterdto) | Yes | — |
| `sort` | array of [SearchSortDto](#schema-searchsortdto) or null | No | Up to three field/direction clauses; allowed fields depend on endpoint. |
| `cursor` | null or string | No | Opaque previous nextCursor; omit on first page. |
| `includeVariables` | null or boolean | No | Default false. |
| `page` | null or integer (int32) | No | Default 1. |
| `pageSize` | null or integer (int32) | No | Default 50, maximum 200. |

</details>

<a id="schema-instancevariableupdateissuedto"></a>

<details>
<summary>InstanceVariableUpdateIssueDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `code` | string | Yes | — |
| `message` | string | Yes | — |

</details>

<a id="schema-instancevariableupdateoutcomedto"></a>

<details>
<summary>InstanceVariableUpdateOutcomeDto</summary>

The actual result of one append-only variable write.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | — |
| `outcome` | string | Yes | added or updated. |
| `variableId` | integer (int64) | Yes | — |
| `value` | [JsonElement](#schema-jsonelement) | Yes | — |

</details>

<a id="schema-instancevariableupdateoutcomeplandto"></a>

<details>
<summary>InstanceVariableUpdateOutcomePlanDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | — |
| `outcome` | string | Yes | added or updated. |

</details>

<a id="schema-instancevariablewritedto"></a>

<details>
<summary>InstanceVariableWriteDto</summary>

One raw JSON variable value to append to an instance.

name identifies a raw instance variable; value is any JSON including null. This shape is different from a TakeFlowRequest variables object.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | — |
| `value` | [JsonElement](#schema-jsonelement) | Yes | — |

</details>

<a id="schema-instanceversionchangeauditdto"></a>

<details>
<summary>InstanceVersionChangeAuditDto</summary>

An immutable audit entry recording a completed workflow version change.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `sourceWorkflow` | [WorkflowSummaryDto](#schema-workflowsummarydto) | Yes | — |
| `targetWorkflow` | [WorkflowSummaryDto](#schema-workflowsummarydto) | Yes | — |
| `direction` | string | Yes | Sort asc/desc, delegation incoming/outgoing, or version upgrade/downgrade according to schema. |
| `changedBy` | null or string | Yes | — |
| `changedByRoles` | array of string | Yes | — |
| `reason` | string | Yes | Required audit reason for the completed version change. |
| `changedAt` | string (date-time) | Yes | — |
| `batchId` | null or integer (int64) | No | — |
| `batchItemId` | null or integer (int64) | No | — |

</details>

<a id="schema-instanceversionchangebatchdetaildto"></a>

<details>
<summary>InstanceVersionChangeBatchDetailDto</summary>

Full frozen request, actor snapshots, and lifecycle metadata.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `summary` | [InstanceVersionChangeBatchSummaryDto](#schema-instanceversionchangebatchsummarydto) | Yes | — |
| `selection` | [JsonElement](#schema-jsonelement) | Yes | — |
| `preparedByRoles` | array of string | Yes | — |
| `confirmedByRoles` | array of string or null | Yes | — |
| `issues` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `preparationJobId` | null or integer (int64) | Yes | — |
| `executionJobId` | null or integer (int64) | Yes | — |
| `cancelledBy` | null or string | Yes | — |
| `cancellationReason` | null or string | Yes | — |
| `preparedAt` | null or string (date-time) | Yes | — |
| `confirmedAt` | null or string (date-time) | Yes | — |
| `startedAt` | null or string (date-time) | Yes | — |
| `cancelledAt` | null or string (date-time) | Yes | — |

</details>

<a id="schema-instanceversionchangebatchitemdto"></a>

<details>
<summary>InstanceVersionChangeBatchItemDto</summary>

Prepared compatibility and execution result for one instance.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `batchId` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `businessKey` | null or string | Yes | — |
| `capturedSourceWorkflowId` | integer (int64) | Yes | — |
| `capturedInstanceUpdatedAt` | string (date-time) | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `blockers` | array of [InstanceVersionChangeIssueDto](#schema-instanceversionchangeissuedto) | Yes | — |
| `warnings` | array of [InstanceVersionChangeIssueDto](#schema-instanceversionchangeissuedto) | Yes | — |
| `result` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `versionChangeAuditId` | null or integer (int64) | Yes | — |
| `errorCode` | null or string | Yes | — |
| `errorDescription` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `preparedAt` | null or string (date-time) | Yes | — |
| `startedAt` | null or string (date-time) | Yes | — |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-instanceversionchangebatchselectiondto"></a>

<details>
<summary>InstanceVersionChangeBatchSelectionDto</summary>

A frozen candidate population expressed as explicit instance ids or as a server-side filter snapshot plus exclusions.

mode explicit uses instanceIds; mode allMatching uses filter plus optional excludedInstanceIds.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `mode` | string | Yes | explicit or allMatching. |
| `instanceIds` | array of integer (int64) or null | No | — |
| `filter` | null or [InstanceVersionChangeCandidateFilterDto](#schema-instanceversionchangecandidatefilterdto) | No | — |
| `excludedInstanceIds` | array of integer (int64) or null | No | — |

</details>

<a id="schema-instanceversionchangebatchsummarydto"></a>

<details>
<summary>InstanceVersionChangeBatchSummaryDto</summary>

Aggregate lifecycle and progress for one durable batch.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `sourceWorkflow` | [WorkflowSummaryDto](#schema-workflowsummarydto) | Yes | — |
| `targetWorkflow` | [WorkflowSummaryDto](#schema-workflowsummarydto) | Yes | — |
| `direction` | string | Yes | Sort asc/desc, delegation incoming/outgoing, or version upgrade/downgrade according to schema. |
| `reason` | string | Yes | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `preparedBy` | string | Yes | — |
| `confirmedBy` | null or string | Yes | — |
| `totalItemCount` | integer (int32) | Yes | — |
| `eligibleItemCount` | integer (int32) | Yes | — |
| `warningItemCount` | integer (int32) | Yes | — |
| `staleItemCount` | integer (int32) | Yes | — |
| `blockedItemCount` | integer (int32) | Yes | — |
| `ineligibleItemCount` | integer (int32) | Yes | — |
| `queuedItemCount` | integer (int32) | Yes | — |
| `succeededItemCount` | integer (int32) | Yes | — |
| `skippedItemCount` | integer (int32) | Yes | — |
| `failedItemCount` | integer (int32) | Yes | — |
| `cancelledItemCount` | integer (int32) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-instanceversionchangecandidatedto"></a>

<details>
<summary>InstanceVersionChangeCandidateDto</summary>

One running workflow instance eligible for batch selection.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `workflowName` | string | Yes | — |
| `workflowVersion` | integer (int32) | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `businessKey` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `executionPositions` | array of [ExecutionPositionDto](#schema-executionpositiondto) | Yes | All exposed token positions; the representative currentNode fields do not imply a single active token. |
| `variables` | null or object | No | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |

</details>

<a id="schema-instanceversionchangecandidatefilterdto"></a>

<details>
<summary>InstanceVersionChangeCandidateFilterDto</summary>

Server-authoritative filters used to find running instances on one exact workflow definition for a version-change batch.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `sourceWorkflowId` | integer (int64) | Yes | Exact source workflow-version database ID. |
| `instanceId` | null or integer (int64) | No | Runtime workflow-instance database ID. |
| `businessKey` | null or string | No | — |
| `nodeId` | null or integer (int32) | No | — |
| `nodeExternalId` | null or string | No | — |
| `variableFilter` | null or [JsonElement](#schema-jsonelement) | No | Optional typed latest-instance-value predicate; see Filtering and pagination. |

</details>

<a id="schema-instanceversionchangecandidatesearchrequest"></a>

<details>
<summary>InstanceVersionChangeCandidateSearchRequest</summary>

Paged search request for version-change batch candidates.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `filter` | [InstanceVersionChangeCandidateFilterDto](#schema-instanceversionchangecandidatefilterdto) | Yes | — |
| `includeVariables` | null or boolean | No | Default false. |
| `page` | null or integer (int32) | No | Default 1. |
| `pageSize` | null or integer (int32) | No | Default 50, maximum 200. |

</details>

<a id="schema-instanceversionchangeissuedto"></a>

<details>
<summary>InstanceVersionChangeIssueDto</summary>

A structured compatibility finding produced by instance version-change validation.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `code` | string | Yes | — |
| `message` | string | Yes | — |
| `stateType` | null or string | No | — |
| `stateId` | null or integer (int64) | No | — |
| `nodeId` | null or integer (int32) | No | — |
| `flowId` | null or integer (int32) | No | — |
| `variableName` | null or string | No | — |

</details>

<a id="schema-instanceversionchangepreviewdto"></a>

<details>
<summary>InstanceVersionChangePreviewDto</summary>

The result of a non-mutating compatibility check for a workflow version change.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `sourceWorkflow` | [WorkflowSummaryDto](#schema-workflowsummarydto) | Yes | — |
| `targetWorkflow` | [WorkflowSummaryDto](#schema-workflowsummarydto) | Yes | — |
| `direction` | string | Yes | upgrade or downgrade, based on target version number. |
| `compatible` | boolean | Yes | — |
| `blockers` | array of [InstanceVersionChangeIssueDto](#schema-instanceversionchangeissuedto) | Yes | — |
| `warnings` | array of [InstanceVersionChangeIssueDto](#schema-instanceversionchangeissuedto) | Yes | — |
| `expectedSourceWorkflowId` | integer (int64) | Yes | — |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |

</details>

<a id="schema-jobattemptdto"></a>

<details>
<summary>JobAttemptDto</summary>

One separately paged durable-job attempt.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `jobId` | integer (int64) | Yes | — |
| `attemptNumber` | integer (int32) | Yes | — |
| `status` | string | Yes | running, resultReady, completed, failed, leaseLost, or cancelled. |
| `workerId` | null or string | Yes | — |
| `leaseGeneration` | integer (int64) | Yes | — |
| `startedAt` | string (date-time) | Yes | — |
| `finishedAt` | null or string (date-time) | Yes | — |
| `failureCode` | null or string | Yes | — |
| `failureDescription` | null or string | Yes | — |

</details>

<a id="schema-jobdetaildto"></a>

<details>
<summary>JobDetailDto</summary>

Administrative detail for one job without exposing its immutable execution snapshot or persisted result payload.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `summary` | [JobSummaryDto](#schema-jobsummarydto) | Yes | — |
| `activationId` | null or string (uuid) | Yes | — |
| `workerId` | null or string | Yes | — |
| `leaseGeneration` | integer (int64) | Yes | — |
| `startedAt` | null or string (date-time) | Yes | — |
| `resultReadyAt` | null or string (date-time) | Yes | — |
| `lastFailureCode` | null or string | Yes | — |
| `lastFailureDescription` | null or string | Yes | — |

</details>

<a id="schema-jobpolicymodel"></a>

<details>
<summary>JobPolicyModel</summary>

Per-node durable job retry and failure-order policy.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `failureHandling` | string | No | boundaryFirst (default) or retryFirst. Default: `"boundaryFirst"`. |
| `retryDelays` | array of string or null | No | Optional list of up to 10 fixed ISO 8601 durations; policy applies only to durable execution. |

</details>

<a id="schema-jobqueuestatisticsdto"></a>

<details>
<summary>JobQueueStatisticsDto</summary>

Constant-size administrative snapshot of durable queue health. QueueLagSeconds is measured from the oldest currently runnable job. The runnable figures leave out the share jobs of split signal broadcasts, which Workers hold back on purpose while their share slots are busy.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `runnableDepth` | integer (int64) | Yes | — |
| `oldestRunnableDueAt` | null or string (date-time) | Yes | — |
| `queueLagSeconds` | number (double) | Yes | — |
| `timerControlRunnableCount` | integer (int64) | Yes | — |
| `activeLeaseCount` | integer (int64) | Yes | — |
| `openIncidentCount` | integer (int64) | Yes | — |
| `observedAt` | string (date-time) | Yes | — |

</details>

<a id="schema-jobsummarydto"></a>

<details>
<summary>JobSummaryDto</summary>

Bounded operations projection for a durable workflow job. Snapshots, result payloads, stack traces, and attempt collections are intentionally excluded.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `instanceId` | null or integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `tokenId` | null or integer (int64) | Yes | Runtime execution-token database ID. |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeType` | string | Yes | — |
| `kind` | string | Yes | — |
| `phase` | string | Yes | Persisted job phase: asyncBefore, asyncAfter, timer, conditionalWake, a call job kind, or the batch prepare/execute phase as appropriate to kind. |
| `queueClass` | string | Yes | control or activity. |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `attemptCount` | integer (int32) | Yes | — |
| `dueAt` | string (date-time) | Yes | — |
| `leaseExpiresAt` | null or string (date-time) | Yes | — |
| `incidentId` | null or integer (int64) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |
| `automaticMultiInstanceItemId` | null or integer (int64) | No | Automatic-item correlation, omitted for ordinary work. |

</details>

<a id="schema-errorboundarymatchmodel"></a>

<details>
<summary>ErrorBoundaryMatchModel</summary>

The HTTP statuses an error boundary catches. Numeric strings and unknown members are rejected when the request is read. See [HTTP status matching](node-reference.md#http-status-matching).

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `httpStatusCodes` | null or array of integer (int32) | No | Exact statuses from 100 through 599. Null means no exact selectors. |
| `httpStatusRanges` | null or array of [HttpStatusRangeModel](#schema-httpstatusrangemodel) | No | Inclusive status ranges. Null means no range selectors. |

</details>

<a id="schema-httpstatusrangemodel"></a>

<details>
<summary>HttpStatusRangeModel</summary>

An inclusive HTTP status range.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `from` | integer (int32) | Yes | First status, from 100 through 599 and below `to`. |
| `to` | integer (int32) | Yes | Last status, from 100 through 599. |

</details>

<a id="schema-joincancellationmodel"></a>

<details>
<summary>JoinCancellationModel</summary>

Flowbit merge-gateway extension that bounds cancellation to a referenced Parallel, Inclusive, or Complex split activation.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `gatewayRef` | null or integer (int32) | No | The split gateway whose nearest active activation supplies the cancellation scope. Authored definitions require a positive value. |

</details>

<a id="schema-jsonelement"></a>

<details>
<summary>JsonElement</summary>

An arbitrary JSON value (object, array, string, number, Boolean or null), constrained by the surrounding authored or API contract.

Any JSON value.

</details>

<a id="schema-lanemodel"></a>

<details>
<summary>LaneModel</summary>

Represents a swimlane container in a workflow layout.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int32) | No | The unique integer ID of the lane. |
| `name` | string | No | The display name of the lane. |
| `externalId` | null or string | No | An optional external identifier mapping the lane to business structures. |
| `x` | integer (int32) | No | The X coordinate of the lane on the designer canvas. |
| `y` | integer (int32) | No | The Y coordinate of the lane on the designer canvas. |
| `w` | integer (int32) | No | The width of the lane. |
| `h` | integer (int32) | No | The height of the lane. |

</details>

<a id="schema-legacyactionmodel"></a>

<details>
<summary>LegacyActionModel</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int32) | No | — |
| `name` | string | No | — |
| `attributes` | array of [WorkflowAttributeModel](#schema-workflowattributemodel) | No | Authored metadata key/value entries; no workflow authorization semantics are implied. |
| `toStepId` | integer (int32) | No | — |
| `roles` | array of string | No | Role strings; this schema determines whether these represent actor claims or a configured permission list. |
| `variables` | array of [VariableModel](#schema-variablemodel) | No | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |

</details>

<a id="schema-legacystepmodel"></a>

<details>
<summary>LegacyStepModel</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int32) | No | — |
| `name` | string | No | — |
| `attributes` | array of [WorkflowAttributeModel](#schema-workflowattributemodel) | No | Authored metadata key/value entries; no workflow authorization semantics are implied. |
| `type` | string | No | — |
| `phaseId` | null or integer (int32) | No | — |
| `x` | integer (int32) | No | — |
| `y` | integer (int32) | No | — |
| `roles` | array of string | No | Role strings; this schema determines whether these represent actor claims or a configured permission list. |
| `requiresClaim` | boolean | No | — |
| `autoAdvance` | boolean | No | — |
| `nextStepId` | null or integer (int32) | No | — |
| `variables` | array of [VariableModel](#schema-variablemodel) | No | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `actions` | array of [LegacyActionModel](#schema-legacyactionmodel) | No | — |

</details>

<a id="schema-manageableusertasksearchrequest"></a>

<details>
<summary>ManageableUserTaskSearchRequest</summary>

Advanced manager-scoped user-task search request.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `status` | null or string | No | active (default), pending, or open (active and pending). |
| `taskId` | null or integer (int64) | No | — |
| `instanceId` | null or integer (int64) | No | Runtime workflow-instance database ID. |
| `workflowId` | null or integer (int64) | No | Exact immutable workflow-version database ID. |
| `workflowKey` | null or string | No | Stable authored workflow-family key. |
| `businessKey` | null or string | No | — |
| `nodeId` | null or integer (int32) | No | — |
| `nodeExternalId` | null or string | No | — |
| `owner` | null or string | No | — |
| `ownership` | null or string | No | — |
| `variableFilter` | null or [JsonElement](#schema-jsonelement) | No | Optional typed latest-instance-value predicate; see Filtering and pagination. |
| `page` | null or integer (int32) | No | Default 1. |
| `pageSize` | null or integer (int32) | No | Default 50, maximum 200. |

</details>

<a id="schema-managedusertaskdto"></a>

<details>
<summary>ManagedUserTaskDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `userTaskId` | integer (int64) | Yes | Exact runtime child/normal work-item database ID. |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `workflowId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `workflowName` | string | Yes | — |
| `workflowVersion` | integer (int32) | Yes | — |
| `businessKey` | null or string | Yes | — |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeExternalId` | null or string | Yes | — |
| `nodeRoles` | array of string | Yes | — |
| `requiresClaim` | boolean | Yes | — |
| `requiresAssignment` | boolean | Yes | — |
| `ownership` | string | Yes | — |
| `owner` | null or string | Yes | — |
| `multiInstanceExecutionId` | null or integer (int64) | Yes | — |
| `itemIndex` | null or integer (int32) | Yes | — |
| `itemValue` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `multiInstance` | null or [MultiInstanceProgressDto](#schema-multiinstanceprogressdto) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `variables` | null or object | Yes | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `status` | string | No | Lifecycle value; see this resource family’s vocabulary. |
| `canManageAssignment` | boolean | No | — |
| `canManageRoles` | boolean | No | — |
| `dueAt` | null or string (date-time) | No | The due time saved when the work item was created, in UTC. Omitted when the task has none. |
| `priority` | null or integer (int32) | No | The priority saved when the work item was created; higher values are more urgent. Omitted when the task has none. |
| `dueStatus` | null or string | No | `overdue`, `dueSoon`, or `upcoming` for an active or pending work item with a due time, computed when the response is built. Omitted otherwise. |
| `attributes` | array of [WorkflowAttributeModel](#schema-workflowattributemodel) | No | Authored metadata key/value entries; no workflow authorization semantics are implied. |

</details>

<a id="schema-messagecatchmodel"></a>

<details>
<summary>MessageCatchModel</summary>

Delivery configuration for catching external messages or webhooks.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `clientId` | string | No | Expected node-specific client ID or supported trusted configuration reference; this endpoint does not implement OAuth token exchange. |
| `clientSecret` | string | No | Expected node-specific client secret or supported trusted configuration reference. |
| `headerName` | string | No | The required custom header name for correlation. |
| `headerValue` | string | No | The required header value for validation. |
| `headerValidation` | null or string | No | An optional NCalc validation rule for additional header value checks. |
| `outputMappings` | array of [MessageOutputMappingModel](#schema-messageoutputmappingmodel) | No | Dotted-path maps to extract fields from the incoming JSON message body. |
| `deliveryIdempotency` | boolean | No | Default false. Enable instance-scoped idempotency for intermediate message catches using deliveryIdempotencyHeaderName. Message starts use node-level idempotency instead. Default: `false`. |
| `deliveryIdempotencyHeaderName` | null or string | No | Default Idempotency-Key when delivery idempotency is enabled. This transport value is not an instance variable. |
| `idempotencyVariable` | null or string | No | Legacy message-start compatibility property; author new start idempotency through the node-level idempotency object. |

</details>

<a id="schema-messagedeliveryackdto"></a>

<details>
<summary>MessageDeliveryAckDto</summary>

Slim acknowledgment returned after successfully delivering a message to an intermediate message catch event.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | The database ID of the workflow instance. |
| `currentNodeId` | integer (int32) | Yes | The ID of the current resting flow node after the delivery. |
| `currentNodeName` | string | Yes | The name of the current resting flow node. |
| `currentNodeExternalId` | null or string | Yes | The user-defined external ID of the current resting flow node. |
| `status` | string | Yes | The execution status of the instance after the delivery. |
| `updatedAt` | string (date-time) | Yes | The timestamp when the instance was updated. |
| `fault` | null or [FaultInfoDto](#schema-faultinfodto) | No | — |
| `executionPositions` | array of [ExecutionPositionDto](#schema-executionpositiondto) | No | All exposed token positions; the representative currentNode fields do not imply a single active token. |
| `completion` | null or [CompletionInfoDto](#schema-completioninfodto) | No | — |

</details>

<a id="schema-messagedeliveryconflictdto"></a>

<details>
<summary>MessageDeliveryConflictDto</summary>

Conflict returned when a message delivery key has already been committed or another request consumed the catch activation while this request was waiting.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `code` | string | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `sourceNodeId` | integer (int32) | Yes | — |

</details>

<a id="schema-messageoutputmappingmodel"></a>

<details>
<summary>MessageOutputMappingModel</summary>

Maps a typed value from an inbound message. On a message start the mapping is also the complete declaration of the start variable. On an intermediate message catch it is a typed, operation-specific write contract.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `variable` | string | No | — |
| `path` | string | No | — |
| `required` | boolean | No | — |
| `dataType` | null or string | No | Expected scalar element type. Null identifies a legacy raw mapping until the definition migrator canonicalizes it. |
| `isArray` | null or boolean | No | Whether the mapped value must be an array of string? MessageOutputMappingModel.DataType. |
| `defaultValue` | null or [JsonElement](#schema-jsonelement) | No | — |
| `validation` | null or string | No | — |

</details>

<a id="schema-messagestartackdto"></a>

<details>
<summary>MessageStartAckDto</summary>

Slim acknowledgment returned when starting a workflow instance via a message start event.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | integer (int64) | Yes | The database ID of the created workflow instance. |
| `currentNodeId` | integer (int32) | Yes | The ID of the current resting flow node after starting. |
| `currentNodeName` | string | Yes | The name of the current resting flow node. |
| `currentNodeExternalId` | null or string | Yes | The user-defined external ID of the current resting flow node. |
| `status` | string | Yes | The execution status of the instance after starting. |
| `createdAt` | string (date-time) | Yes | The timestamp when the instance was started. |
| `fault` | null or [FaultInfoDto](#schema-faultinfodto) | No | — |
| `executionPositions` | array of [ExecutionPositionDto](#schema-executionpositiondto) | No | All exposed token positions; the representative currentNode fields do not imply a single active token. |
| `completion` | null or [CompletionInfoDto](#schema-completioninfodto) | No | — |

</details>

<a id="schema-multiinstanceflowcountdto"></a>

<details>
<summary>MultiInstanceFlowCountDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `flowId` | integer (int32) | Yes | — |
| `count` | integer (int32) | Yes | — |
| `percent` | number (double) | Yes | — |

</details>

<a id="schema-multiinstancemodel"></a>

<details>
<summary>MultiInstanceModel</summary>

Configures parallel or sequential repetitions of a user task, or of a service task, script task, or call activity (an automatic body; see [automatic multi-instance properties](node-reference.md#automatic-multi-instance-properties)).

mode: parallel or sequential; source: collection or cardinality; completionEvaluation: afterEach (missing default) or afterAll. Recognized casing canonicalizes; null/unknown enum values are invalid. onePerActor applies to cardinality only. An automatic body accepts only the collection source and requires an explicit afterAll.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `mode` | string | No | parallel (default) or sequential; null/unknown values rejected. Default: `"parallel"`. |
| `source` | string | No | collection (default) or cardinality; null/unknown values rejected. Automatic bodies accept only collection. Default: `"collection"`. |
| `collectionVariable` | null or string | No | Required for collection source. A user task needs a declared string-array variable and snapshots usernames on entry; an automatic body needs any declared typed-array instance variable or readable shared alias and copies it when the body initializes. |
| `cardinalityExpression` | null or string | No | Required bounded integer-count expression for cardinality source. |
| `onePerActor` | boolean | No | When true for a cardinality source, each authenticated actor may complete at most one item in this multi-instance execution. Default: `false`. |
| `completionEvaluation` | string | No | afterEach (default) or afterAll; null/unknown values rejected. Automatic bodies must write afterAll. Default: `"afterEach"`. |
| `maxConcurrency` | integer (int32) | No | Service, script, and call bodies only: 1–1,000; an omitted parallel value uses `Workflow.MultiInstance.DefaultConcurrency`, sequential permits only 1 or omission, and explicit null is rejected. Human MI rejects this field. |
| `outputVariables` | array of local output declarations | No | Service, script, and call bodies only: required array (possibly empty), at most 100 entries. Each has `name`, `dataType`, optional `isArray`/`nullable` (false), `defaultValue`, and `validation`; other fields are rejected. Human MI rejects this field. |
| `resultVariable` | string | No | Required destination for ordered child/parent-interrupt JSON results, or for an automatic body's ordered item rows. |

</details>

<a id="schema-multiinstanceprogressdto"></a>

<details>
<summary>MultiInstanceProgressDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `executionId` | integer (int64) | Yes | — |
| `mode` | string | Yes | parallel or sequential. |
| `status` | string | Yes | active, completed, interrupted, or cancelled. |
| `total` | integer (int32) | Yes | — |
| `completed` | integer (int32) | Yes | — |
| `active` | integer (int32) | Yes | — |
| `pending` | integer (int32) | Yes | — |
| `cancelled` | integer (int32) | Yes | — |
| `winningFlowId` | null or integer (int32) | Yes | — |
| `completionReason` | null or string | Yes | — |
| `flowCounts` | array of [MultiInstanceFlowCountDto](#schema-multiinstanceflowcountdto) | Yes | — |

</details>

<a id="schema-nodeexecutiondetaildto"></a>

<details>
<summary>NodeExecutionDetailDto</summary>

Authorized detail for one node execution. VariableChanges contains only writes explicitly attributed to this execution; it is not an instance snapshot and does not include unrelated historical or current values.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `nodeRoles` | array of string or null | No | Immutable node-role snapshot. Null means the snapshot was unavailable at migration cutover; an empty list means the node was known to have no roles. |
| `startedByRoles` | array of string or null | No | — |
| `completedByRoles` | array of string or null | No | — |
| `startedByClaims` | null or object of string arrays | No | Selected claims of the causal starting actor, captured independently of completion. Null/absent means not recorded; `{}` means no selected claims were present. |
| `completedByClaims` | null or object of string arrays | No | Selected claims of the completing actor. Null/absent means not recorded; `{}` means no selected claims were present. |
| `requiresClaim` | null or boolean | No | — |
| `requiresAssignment` | null or boolean | No | — |
| `assignedTo` | null or string | No | — |
| `claimedBy` | null or string | No | — |
| `itemValue` | null or [JsonElement](#schema-jsonelement) | No | — |
| `submittedResult` | null or object | No | — |
| `multiInstance` | null or [NodeExecutionMultiInstanceDto](#schema-nodeexecutionmultiinstancedto) | No | — |
| `error` | null or [NodeExecutionErrorDto](#schema-nodeexecutionerrordto) | No | — |
| `variableChanges` | array of [NodeExecutionVariableChangeDto](#schema-nodeexecutionvariablechangedto) | Yes | — |
| `sharedVariableChanges` | array of [NodeExecutionSharedVariableChangeDto](#schema-nodeexecutionsharedvariablechangedto) | No | — |
| `id` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `workflowName` | string | Yes | — |
| `workflowVersion` | integer (int32) | Yes | — |
| `businessKey` | null or string | No | — |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `userTaskId` | null or integer (int64) | No | Exact runtime child/normal work-item database ID. |
| `multiInstanceExecutionId` | null or integer (int64) | No | — |
| `automaticMultiInstanceItemId` | null or integer (int64) | No | Stable automatic-item identity. |
| `itemIndex` | null or integer (int32) | No | — |
| `entryGatewayBranchId` | null or integer (int64) | No | — |
| `exitGatewayBranchId` | null or integer (int64) | No | — |
| `executionKind` | string | Yes | — |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeExternalId` | null or string | No | — |
| `nodeType` | string | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `instanceStatus` | string | Yes | — |
| `completionReason` | null or string | No | — |
| `isMultiInstance` | boolean | Yes | — |
| `owner` | null or string | No | Effective user-task owner. An explicit assignment takes precedence over a claim; non-user-task executions have no owner. |
| `enteredViaFlowId` | null or integer (int32) | No | — |
| `selectedFlowId` | null or integer (int32) | No | — |
| `exitedViaFlowId` | null or integer (int32) | No | — |
| `aggregateFlowId` | null or integer (int32) | No | The winning aggregate flow of the owning multi-instance execution. This is distinct from a child item's selected flow. |
| `startedBy` | null or string | No | The causal actor that opened or activated this visit. |
| `completedBy` | null or string | No | — |
| `startedDelegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |
| `completedDelegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `startedAt` | null or string (date-time) | No | — |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | No | Nullable until completed; ISO 8601 timestamp. |
| `durationMilliseconds` | null or integer (int64) | No | Elapsed milliseconds from StartedAt to CompletedAt, or to the search query's captured time for a currently active execution. Pending rows have no duration. |
| `isCutoverSeeded` | boolean | Yes | — |

</details>

<a id="schema-nodeexecutionerrordto"></a>

<details>
<summary>NodeExecutionErrorDto</summary>

A committed failure associated with a node execution.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `code` | null or string | Yes | — |
| `description` | null or string | Yes | — |

</details>

<a id="schema-nodeexecutionmultiinstancedto"></a>

<details>
<summary>NodeExecutionMultiInstanceDto</summary>

Immutable and current multi-instance context associated with one child node execution. The child result remains on the detail DTO; AggregateFlowId is the execution-wide outcome, when one has been selected.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `mode` | string | Yes | parallel or sequential. |
| `source` | string | Yes | collection or cardinality. |
| `onePerActor` | boolean | Yes | — |
| `resultVariable` | string | Yes | — |
| `status` | string | Yes | active, completed, interrupted, or cancelled. |
| `totalCount` | integer (int32) | Yes | — |
| `completedCount` | integer (int32) | Yes | — |
| `cancelledCount` | integer (int32) | Yes | — |
| `aggregateFlowId` | null or integer (int32) | Yes | — |
| `completionReason` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |

</details>

<a id="schema-nodeexecutionsearchbodyrequest"></a>

<details>
<summary>NodeExecutionSearchBodyRequest</summary>

Advanced cross-workflow node-execution search request.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `executionId` | null or integer (int64) | No | — |
| `instanceId` | null or integer (int64) | No | Runtime workflow-instance database ID. |
| `workflowId` | null or integer (int64) | No | Exact immutable workflow-version database ID. |
| `workflowKey` | null or string | No | Stable authored workflow-family key. |
| `workflowVersion` | null or integer (int32) | No | — |
| `businessKey` | null or string | No | — |
| `tokenId` | null or integer (int64) | No | Runtime execution-token database ID. |
| `userTaskId` | null or integer (int64) | No | Exact runtime child/normal work-item database ID. |
| `multiInstanceExecutionId` | null or integer (int64) | No | — |
| `gatewayBranchId` | null or integer (int64) | No | — |
| `itemIndex` | null or integer (int32) | No | — |
| `executionKind` | null or string | No | — |
| `nodeId` | null or integer (int32) | No | — |
| `nodeName` | null or string | No | — |
| `nodeExternalId` | null or string | No | — |
| `nodeTypes` | array of string or null | No | — |
| `statuses` | array of string or null | No | — |
| `instanceStatuses` | array of string or null | No | — |
| `completionReasons` | array of string or null | No | — |
| `isMultiInstance` | null or boolean | No | — |
| `isCutoverSeeded` | null or boolean | No | — |
| `owner` | null or string | No | — |
| `startedBy` | null or string | No | — |
| `completedBy` | null or string | No | — |
| `enteredViaFlowId` | null or integer (int32) | No | — |
| `selectedFlowId` | null or integer (int32) | No | — |
| `exitedViaFlowId` | null or integer (int32) | No | — |
| `aggregateFlowId` | null or integer (int32) | No | — |
| `createdFrom` | null or string (date-time) | No | — |
| `createdTo` | null or string (date-time) | No | — |
| `startedFrom` | null or string (date-time) | No | — |
| `startedTo` | null or string (date-time) | No | — |
| `updatedFrom` | null or string (date-time) | No | — |
| `updatedTo` | null or string (date-time) | No | — |
| `completedFrom` | null or string (date-time) | No | — |
| `completedTo` | null or string (date-time) | No | — |
| `minDurationMilliseconds` | null or integer (int64) | No | — |
| `maxDurationMilliseconds` | null or integer (int64) | No | — |
| `variableFilter` | null or [JsonElement](#schema-jsonelement) | No | Optional typed latest-instance-value predicate; see Filtering and pagination. |
| `sort` | array of [SearchSortDto](#schema-searchsortdto) or null | No | Up to three field/direction clauses; allowed fields depend on endpoint. |
| `page` | null or integer (int32) | No | Default 1. |
| `pageSize` | null or integer (int32) | No | Default 50, maximum 200. |

</details>

<a id="schema-nodeexecutionsharedvariablechangedto"></a>

<details>
<summary>NodeExecutionSharedVariableChangeDto</summary>

One deployment-wide shared-variable revision attributed to this execution. The key/revision pair is the durable correlation; shared history is kept separately from instance variable history.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `revisionId` | integer (int64) | Yes | — |
| `key` | string | Yes | — |
| `revision` | integer (int64) | Yes | — |
| `operation` | string | Yes | — |
| `valueChanged` | boolean | Yes | — |
| `hasValue` | boolean | Yes | False means unset; true with null is an explicit null value. |
| `sourceActionId` | null or integer (int32) | Yes | — |
| `callerId` | string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |

</details>

<a id="schema-nodeexecutionsummarydto"></a>

<details>
<summary>NodeExecutionSummaryDto</summary>

One durable visit to a workflow node. Normal visits are correlated to an execution token; multi-instance user tasks instead expose one row per child work item and deliberately do not expose a duplicate parent visit.

completionReason vocabulary: normal, userAction, administrativeAction, messageDelivery, multiInstanceItem, multiInstanceCompleted, multiInstanceInterrupt, boundaryCaught, normalEnd, terminateEnd, errorEnd, instanceCancelled, gatewayScopeCancelled, gatewayJoinMerged, parallelFork, parallelJoin, inclusiveSplit, inclusiveMerge, complexActivation, complexReset, scopedInterrupt, scopedInterruptSkipped, timerFired, conditionalTriggered, callCompleted, callFailed, signalReceived.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `workflowName` | string | Yes | — |
| `workflowVersion` | integer (int32) | Yes | — |
| `businessKey` | null or string | No | — |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `userTaskId` | null or integer (int64) | No | Exact runtime child/normal work-item database ID. |
| `multiInstanceExecutionId` | null or integer (int64) | No | — |
| `automaticMultiInstanceItemId` | null or integer (int64) | No | Stable automatic-item identity. |
| `itemIndex` | null or integer (int32) | No | — |
| `entryGatewayBranchId` | null or integer (int64) | No | — |
| `exitGatewayBranchId` | null or integer (int64) | No | — |
| `executionKind` | string | Yes | — |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeExternalId` | null or string | No | — |
| `nodeType` | string | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `instanceStatus` | string | Yes | — |
| `completionReason` | null or string | No | — |
| `isMultiInstance` | boolean | Yes | — |
| `owner` | null or string | No | Effective user-task owner. An explicit assignment takes precedence over a claim; non-user-task executions have no owner. |
| `enteredViaFlowId` | null or integer (int32) | No | — |
| `selectedFlowId` | null or integer (int32) | No | — |
| `exitedViaFlowId` | null or integer (int32) | No | — |
| `aggregateFlowId` | null or integer (int32) | No | The winning aggregate flow of the owning multi-instance execution. This is distinct from a child item's selected flow. |
| `startedBy` | null or string | No | The causal actor that opened or activated this visit. |
| `completedBy` | null or string | No | — |
| `startedDelegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |
| `completedDelegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `startedAt` | null or string (date-time) | No | — |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | No | Nullable until completed; ISO 8601 timestamp. |
| `durationMilliseconds` | null or integer (int64) | No | Elapsed milliseconds from StartedAt to CompletedAt, or to the search query's captured time for a currently active execution. Pending rows have no duration. |
| `isCutoverSeeded` | boolean | Yes | — |

</details>

<a id="schema-nodeexecutionvariablechangedto"></a>

<details>
<summary>NodeExecutionVariableChangeDto</summary>

One variable write attributed to this execution. SourceActionId retains the runtime write source: it may identify a sequence flow for a user action or a node/boundary for automatic and message writes.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `variableName` | string | Yes | — |
| `sourceActionId` | null or integer (int32) | Yes | — |
| `setBy` | null or string | Yes | — |
| `value` | [JsonElement](#schema-jsonelement) | Yes | — |
| `setAt` | string (date-time) | Yes | — |
| `delegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |

</details>

<a id="schema-pagedresultofadministrativeactionbatchitemdto"></a>

<details>
<summary>PagedResultOfAdministrativeActionBatchItemDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [AdministrativeActionBatchItemDto](#schema-administrativeactionbatchitemdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofadministrativeactionbatchsummarydto"></a>

<details>
<summary>PagedResultOfAdministrativeActionBatchSummaryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [AdministrativeActionBatchSummaryDto](#schema-administrativeactionbatchsummarydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofadministrativeactioncandidatedto"></a>

<details>
<summary>PagedResultOfAdministrativeActionCandidateDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [AdministrativeActionCandidateDto](#schema-administrativeactioncandidatedto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofinboxitemdto"></a>

<details>
<summary>PagedResultOfInboxItemDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InboxItemDto](#schema-inboxitemdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofincidentsummarydto"></a>

<details>
<summary>PagedResultOfIncidentSummaryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [IncidentSummaryDto](#schema-incidentsummarydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofinstancesummarydto"></a>

<details>
<summary>PagedResultOfInstanceSummaryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InstanceSummaryDto](#schema-instancesummarydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofinstancevariableupdatebatchitemdto"></a>

<details>
<summary>PagedResultOfInstanceVariableUpdateBatchItemDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InstanceVariableUpdateBatchItemDto](#schema-instancevariableupdatebatchitemdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofinstancevariableupdatebatchsummarydto"></a>

<details>
<summary>PagedResultOfInstanceVariableUpdateBatchSummaryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InstanceVariableUpdateBatchSummaryDto](#schema-instancevariableupdatebatchsummarydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofinstancevariableupdatecandidatedto"></a>

<details>
<summary>PagedResultOfInstanceVariableUpdateCandidateDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InstanceVariableUpdateCandidateDto](#schema-instancevariableupdatecandidatedto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofinstanceversionchangebatchitemdto"></a>

<details>
<summary>PagedResultOfInstanceVersionChangeBatchItemDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InstanceVersionChangeBatchItemDto](#schema-instanceversionchangebatchitemdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofinstanceversionchangebatchsummarydto"></a>

<details>
<summary>PagedResultOfInstanceVersionChangeBatchSummaryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InstanceVersionChangeBatchSummaryDto](#schema-instanceversionchangebatchsummarydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofinstanceversionchangecandidatedto"></a>

<details>
<summary>PagedResultOfInstanceVersionChangeCandidateDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [InstanceVersionChangeCandidateDto](#schema-instanceversionchangecandidatedto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofjobattemptdto"></a>

<details>
<summary>PagedResultOfJobAttemptDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [JobAttemptDto](#schema-jobattemptdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofjobsummarydto"></a>

<details>
<summary>PagedResultOfJobSummaryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [JobSummaryDto](#schema-jobsummarydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofmanagedusertaskdto"></a>

<details>
<summary>PagedResultOfManagedUserTaskDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [ManagedUserTaskDto](#schema-managedusertaskdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofnodeexecutionsummarydto"></a>

<details>
<summary>PagedResultOfNodeExecutionSummaryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [NodeExecutionSummaryDto](#schema-nodeexecutionsummarydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofsharedvariableclientdto"></a>

<details>
<summary>PagedResultOfSharedVariableClientDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [SharedVariableClientDto](#schema-sharedvariableclientdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofsharedvariablemetadatadto"></a>

<details>
<summary>PagedResultOfSharedVariableMetadataDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [SharedVariableMetadataDto](#schema-sharedvariablemetadatadto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofsignalbroadcastsummarydto"></a>

<details>
<summary>PagedResultOfSignalBroadcastSummaryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [SignalBroadcastSummaryDto](#schema-signalbroadcastsummarydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Not used by this numbered-page endpoint; omitted. |

</details>

<a id="schema-pagedresultofsignalcatalogversionusedto"></a>

<details>
<summary>PagedResultOfSignalCatalogVersionUseDto</summary>

Generic wrapper representing a paged list of items.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [SignalCatalogVersionUseDto](#schema-signalcatalogversionusedto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Not used by this numbered-page endpoint; omitted. |

</details>

<a id="schema-pagedresultofsignaldeliverydto"></a>

<details>
<summary>PagedResultOfSignalDeliveryDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [SignalDeliveryDto](#schema-signaldeliverydto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Not used by this numbered-page endpoint; omitted. |

</details>

<a id="schema-pagedresultofuserdelegationdto"></a>

<details>
<summary>PagedResultOfUserDelegationDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [UserDelegationDto](#schema-userdelegationdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-pagedresultofusertaskdto"></a>

<details>
<summary>PagedResultOfUserTaskDto</summary>

Generic wrapper representing a paged list of items.

items/page/pageSize/totalCount are the core fields. nextCursor is omitted when null. There are no totalPages, hasNextPage or hasPreviousPage fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [UserTaskDto](#schema-usertaskdto) | Yes | The collection of items on the current page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | The maximum number of items in the page. |
| `totalCount` | integer (int64) | Yes | The total number of matching items across all pages. |
| `nextCursor` | null or string | No | Opaque keyset cursor for the next page when this endpoint supports cursor paging. Null means there is no later page. |

</details>

<a id="schema-parentcallsummarydto"></a>

<details>
<summary>ParentCallSummaryDto</summary>

The call that started a child instance. Relations grant no task, claim, cancellation, or administrative permission.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `invocationId` | integer (int64) | Yes | — |
| `state` | string | Yes | `queued`, `running`, `resultReady`, `completed`, `failed`, or `cancelled`. This describes the instance's own call only, so a deeper descendant's stays `running` until the cancellation reaches its parent. |
| `parentInstanceId` | integer (int64) | Yes | — |
| `parentNodeId` | integer (int32) | Yes | — |
| `parentNodeName` | null or string | Yes | — |
| `rootInstanceId` | integer (int64) | Yes | — |
| `depth` | integer (int32) | Yes | This child's depth; a direct child of a root is 1. |
| `cancellationInProgress` | boolean | Yes | True while this running instance is being stopped because its own call or a call above it was cancelled. Commands on it return `409`. |
| `automaticMultiInstanceItemId` | null or integer (int64) | No | Automatic-item correlation, omitted for ordinary work. |
| `multiInstanceExecutionId` | null or integer (int64) | No | Owning automatic body, omitted for an ordinary call. |
| `itemIndex` | null or integer (int32) | No | Zero-based automatic item index, omitted for an ordinary call. |

</details>

<a id="schema-previewinstanceversionchangerequest"></a>

<details>
<summary>PreviewInstanceVersionChangeRequest</summary>

Request payload for checking whether a running instance can move to another workflow version.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `targetWorkflowId` | integer (int64) | Yes | Exact target workflow-version database ID. |

</details>

<a id="schema-previewretentionrequest"></a>

<details>
<summary>PreviewRetentionRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `category` | string | Yes | — |
| `retentionDays` | null or integer (int32) | No | null means keep forever; otherwise integer from 1 through 36500. |

</details>

<a id="schema-reactivateinstancerequest"></a>

<details>
<summary>ReactivateInstanceRequest</summary>

Request payload for atomically reactivating a completed or cancelled workflow instance at a previously visited user task.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `targetNodeId` | integer (int32) | Yes | — |
| `expectedWorkflowId` | integer (int64) | Yes | — |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |
| `reason` | string | Yes | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-reactivatesharedvariablerequest"></a>

<details>
<summary>ReactivateSharedVariableRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedRevision` | integer (int64) | Yes | Exact current revision from a preceding read. |
| `requestId` | null or string | No | Optional mutation retry identifier; reuse only for the identical logical request. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-retentioncategoryprogressdto"></a>

<details>
<summary>RetentionCategoryProgressDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `category` | string | Yes | — |
| `cutoff` | null or string (date-time) | Yes | — |
| `policyRevision` | integer (int64) | Yes | — |
| `status` | string | Yes | pending, running, paused, succeeded, failed, keepForever, policyChanged, or budgetReached. |
| `deletedRows` | integer (int64) | Yes | — |
| `protectedRows` | integer (int64) | Yes | — |
| `message` | null or string | Yes | — |

</details>

<a id="schema-retentionpolicydto"></a>

<details>
<summary>RetentionPolicyDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `category` | string | Yes | — |
| `retentionDays` | null or integer (int32) | Yes | null means keep forever; otherwise integer from 1 through 36500. |
| `revision` | integer (int64) | Yes | — |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `updatedBy` | null or string | Yes | — |
| `isInitialized` | boolean | Yes | False means the operational retention default has not yet been initialized by the Worker. |
| `processedThrough` | null or string (date-time) | Yes | For the four instance history categories, the finish time up to which retention has dealt with finished instances: history of instances finished before it is removed, except what stays protected. Null before the category's first scan, and for the other categories. |

</details>

<a id="schema-retentionpreviewdto"></a>

<details>
<summary>RetentionPreviewDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `category` | string | Yes | — |
| `cutoff` | null or string (date-time) | Yes | — |
| `tables` | array of [RetentionTablePreviewDto](#schema-retentiontablepreviewdto) | Yes | — |
| `isLowerBound` | boolean | Yes | True when a table's sample reached 10,000 rows or the preview reached its 3-second limit; the counts are then at least those shown. A table the preview stopped in keeps the rows it had counted, and a table it did not reach shows 0. |
| `observedAt` | string (date-time) | Yes | — |

</details>

<a id="schema-retentionrundto"></a>

<details>
<summary>RetentionRunDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | string (uuid) | Yes | — |
| `status` | string | Yes | queued, running, paused, succeeded, budgetReached, or failed. |
| `requestedAt` | string (date-time) | Yes | — |
| `requestedBy` | null or string | Yes | — |
| `startedAt` | null or string (date-time) | Yes | — |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |
| `message` | null or string | Yes | — |
| `categories` | array of [RetentionCategoryProgressDto](#schema-retentioncategoryprogressdto) | Yes | — |

</details>

<a id="schema-retentionstatusdto"></a>

<details>
<summary>RetentionStatusDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `policies` | array of [RetentionPolicyDto](#schema-retentionpolicydto) | Yes | — |
| `currentRun` | null or [RetentionRunDto](#schema-retentionrundto) | Yes | — |
| `lastRun` | null or [RetentionRunDto](#schema-retentionrundto) | Yes | — |
| `nextScheduledAt` | null or string (date-time) | Yes | — |
| `workerLastSeenAt` | null or string (date-time) | Yes | — |

</details>

<a id="schema-retentiontablepreviewdto"></a>

<details>
<summary>RetentionTablePreviewDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `table` | string | Yes | — |
| `eligibleCount` | integer (int64) | Yes | — |
| `protectedCount` | integer (int64) | Yes | — |

</details>

<a id="schema-retryincidentresultdto"></a>

<details>
<summary>RetryIncidentResultDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `incidentId` | integer (int64) | Yes | — |
| `jobId` | integer (int64) | Yes | — |
| `incidentStatus` | string | Yes | — |
| `jobStatus` | string | Yes | — |
| `dueAt` | string (date-time) | Yes | — |

</details>

<a id="schema-retrysignaldeliveriesrequest"></a>

<details>
<summary>RetrySignalDeliveriesRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedUpdatedAt` | null or string (date-time) | Yes | The broadcast's exact `updatedAt` from the latest response. Null or missing returns `400`; a different value returns `409`. |

</details>

<a id="schema-revokesharedvariableclientrequest"></a>

<details>
<summary>RevokeSharedVariableClientRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedRevision` | integer (int64) | Yes | Exact current revision from a preceding read. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-rotatesharedvariableclientsecretrequest"></a>

<details>
<summary>RotateSharedVariableClientSecretRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedRevision` | integer (int64) | Yes | Exact current revision from a preceding read. |
| `gracePeriodHours` | integer (int32) | No | Default 24; integer from 0 through 168. Default: `24`. |

</details>

<a id="schema-rotatesharedvariableclientsecretresult"></a>

<details>
<summary>RotateSharedVariableClientSecretResult</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `client` | [SharedVariableClientDto](#schema-sharedvariableclientdto) | Yes | — |
| `clientSecret` | string | Yes | Returned only by creation/rotation; never recoverable from metadata. |

</details>

<a id="schema-searchsortdto"></a>

<details>
<summary>SearchSortDto</summary>

One structured search sort clause. Each endpoint validates its own supported field names and applies its existing default order when no clauses are supplied.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `field` | string | Yes | — |
| `direction` | string | Yes | asc or desc. |

</details>

<a id="schema-sequenceflowmodel"></a>

<details>
<summary>SequenceFlowModel</summary>

Represents a directed sequence flow (transition connection) in a workflow.

Flow IDs are authored integer IDs. Normal user tasks cannot have default flows; multi-instance tasks require one pure engine-only default fallback. isSelectable false is engine-only on MI outcomes. condition and input validation are checked again at execution.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int32) | No | The unique integer ID of the sequence flow. |
| `name` | string | No | The name of the sequence flow. |
| `externalId` | null or string | No | The user-defined external ID of the sequence flow. |
| `attributes` | array of [WorkflowAttributeModel](#schema-workflowattributemodel) | No | Ordered string metadata attached to this sequence flow. |
| `sourceRef` | integer (int32) | No | The ID of the source flow node. |
| `targetRef` | integer (int32) | No | The ID of the target flow node. |
| `roles` | array of string | No | Roles authorized to transition along this flow (userTask flows only). |
| `rolesVariable` | null or string | No | Declared string-array variable resolved with the source user task's role policy. |
| `variables` | array of [VariableModel](#schema-variablemodel) | No | Required input variable declarations for this transition flow. |
| `condition` | null or string | No | The NCalc condition expression evaluated to determine if this flow is taken. |
| `conditionPriority` | null or integer (int32) | No | Evaluation order for a non-default exclusive-gateway flow. Lower values are evaluated first. This field is not used by user-task flows. |
| `isDefault` | boolean | No | If true, this flow acts as the default fallback when other conditions fail. Default: `false`. |
| `isSelectable` | boolean | No | Default true. Set false for an engine-only multi-instance outcome/fallback. Default: `true`. |
| `canActWithoutClaim` | boolean | No | If true, an actor can trigger this flow without claiming the userTask first. Default: `false`. |
| `canActWithoutClaimRoles` | array of string | No | Roles allowed to bypass this flow's claim requirement. These roles are evaluated in addition to the task and flow roles. An empty list permits every otherwise-authorized actor, preserving older definitions. |
| `completionCondition` | null or string | No | Multi-instance aggregate condition; evaluation timing is afterEach or afterAll according to the task configuration. |
| `completionPriority` | null or integer (int32) | No | Lower values win when several multi-instance completion conditions match. |
| `cancelRemainingInstances` | boolean | No | Whether selecting this flow immediately cancels the other multi-instance items. Default: `false`. |

</details>

<a id="schema-serviceheadermodel"></a>

<details>
<summary>ServiceHeaderModel</summary>

Represents a key-value HTTP header entry.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | No | The HTTP header name (e.g., Authorization). |
| `value` | string | No | The HTTP header value (supports variable interpolation). |

</details>

<a id="schema-serviceoutputmappingmodel"></a>

<details>
<summary>ServiceOutputMappingModel</summary>

Maps a typed value from an HTTP service response into an instance variable.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `variable` | string | No | The name of the process variable to write the extracted value to. |
| `path` | string | No | The dotted path within the JSON response body to extract the value from. |
| `required` | boolean | No | If true, a missing or unresolvable path will fail the step. |
| `dataType` | null or string | No | The scalar element type expected from the response. Null identifies a legacy raw mapping until normalization. |
| `isArray` | null or boolean | No | Whether the response value must be an array of string? ServiceOutputMappingModel.DataType. |
| `defaultValue` | null or [JsonElement](#schema-jsonelement) | No | — |
| `validation` | null or string | No | Optional NCalc rule evaluated against the final output overlay. |

</details>

<a id="schema-servicetaskmodel"></a>

<details>
<summary>ServiceTaskModel</summary>

Configures the HTTP REST call made by a service task.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `type` | null or string | No | The connector implementation used by this service task. Existing definitions that omit the discriminator are normalized to `rest`. Default: `"rest"`. |
| `method` | string | No | The HTTP method to use (e.g. GET, POST, PUT). Default: `"GET"`. |
| `url` | string | No | The target REST API URL (supports variable interpolation). |
| `headers` | array of [ServiceHeaderModel](#schema-serviceheadermodel) | No | Optional HTTP header values to send with the request. |
| `body` | null or string | No | Optional body payload to send (for POST/PUT). |
| `timeoutSeconds` | integer (int32) | No | Timeout limit in seconds before the HTTP request is considered failed. Default: `30`. |
| `statusVariable` | null or string | No | Optional variable name to store the returned HTTP status code. |
| `outputMappings` | array of [ServiceOutputMappingModel](#schema-serviceoutputmappingmodel) | No | Dotted-path maps to extract fields from the JSON response and write to variables. |

</details>

<a id="schema-sharedvariablebindingmetadatadto"></a>

<details>
<summary>SharedVariableBindingMetadataDto</summary>

Value-free catalog metadata for one workflow-local shared alias. Instance APIs expose this contract without copying deployment-wide values into an instance response or history.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `alias` | string | Yes | — |
| `key` | string | Yes | — |
| `access` | string | Yes | — |
| `dataType` | string | Yes | string, number, boolean, date, datetime, or json; arrays use isArray. |
| `isArray` | boolean | Yes | — |
| `nullable` | boolean | Yes | — |
| `validation` | null or string | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `revision` | integer (int64) | Yes | — |
| `hasValue` | boolean | Yes | False means unset; true with null is an explicit null value. |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `archivedAt` | null or string (date-time) | Yes | — |
| `valueRevision` | integer (int64) | No | Value-change revision, separate from the metadata-inclusive revision. Default: `0`. |

</details>

<a id="schema-sharedvariableclientdto"></a>

<details>
<summary>SharedVariableClientDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `clientId` | string | Yes | — |
| `displayName` | string | Yes | — |
| `scopes` | array of string | Yes | shared-variables.read, shared-variables.write, signals.throw, and/or signals.read. |
| `status` | string | Yes | active or revoked. |
| `revision` | integer (int64) | Yes | — |
| `expiresAt` | null or string (date-time) | Yes | Nullable expiry; null means no configured expiry. |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `revokedAt` | null or string (date-time) | Yes | — |

</details>

<a id="schema-sharedvariablelifecycleblockersdto"></a>

<details>
<summary>SharedVariableLifecycleBlockersDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `publishedDefinitionCount` | integer (int64) | Yes | — |
| `runningInstanceCount` | integer (int64) | Yes | — |
| `openJobCount` | integer (int64) | Yes | — |
| `reasons` | array of string | Yes | — |
| `canArchive` | boolean | No | — |

</details>

<a id="schema-sharedvariablemetadatadto"></a>

<details>
<summary>SharedVariableMetadataDto</summary>

Catalog and lifecycle metadata for a deployment-wide shared variable. The current value is intentionally available only from the explicit value route.

Does not contain the value. Fetch SharedVariableValueDto explicitly. dataType is immutable after creation; status is active or archived.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `key` | string | Yes | — |
| `dataType` | string | Yes | string, number, boolean, date, datetime, or json; arrays use isArray. |
| `isArray` | boolean | Yes | — |
| `nullable` | boolean | Yes | — |
| `validation` | null or string | Yes | — |
| `description` | null or string | Yes | — |
| `hasValue` | boolean | Yes | False means unset; true with null is an explicit null value. |
| `status` | string | Yes | active or archived. |
| `revision` | integer (int64) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `archivedAt` | null or string (date-time) | Yes | — |
| `valueRevision` | integer (int64) | No | Value-change revision, separate from the metadata-inclusive revision. Default: `0`. |
| `historyPrunedAt` | null or string (date-time) | No | — |

</details>

<a id="schema-sharedvariablerevisiondto"></a>

<details>
<summary>SharedVariableRevisionDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `revision` | integer (int64) | Yes | — |
| `operation` | string | Yes | — |
| `valueChanged` | boolean | Yes | — |
| `hasValue` | boolean | Yes | False means unset; true with null is an explicit null value. |
| `value` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `callerKind` | string | Yes | user, client, workflow, or system. |
| `callerId` | string | Yes | — |
| `source` | string | Yes | — |
| `reason` | null or string | Yes | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `workflowDefinitionId` | null or integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `instanceId` | null or integer (int64) | Yes | Runtime workflow-instance database ID. |
| `nodeExecutionId` | null or integer (int64) | Yes | — |
| `sourceActionId` | null or integer (int32) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |

</details>

<a id="schema-sharedvariablevaluedto"></a>

<details>
<summary>SharedVariableValueDto</summary>

Current-value projection. HasValue distinguishes an explicitly stored JSON null from a variable for which no value has been set.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `key` | string | Yes | — |
| `hasValue` | boolean | Yes | False means unset; true with null is an explicit null value. |
| `value` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `revision` | integer (int64) | Yes | — |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `valueRevision` | integer (int64) | No | Value-change revision, separate from the metadata-inclusive revision. Default: `0`. |

</details>

<a id="schema-sharedvariablewritecorrelationdto"></a>

<details>
<summary>SharedVariableWriteCorrelationDto</summary>

Value-free correlation between a workflow-local alias and the durable shared-variable revision produced by one workflow action.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `alias` | string | Yes | — |
| `key` | string | Yes | — |
| `revision` | integer (int64) | Yes | — |
| `valueChanged` | boolean | Yes | — |

</details>

<a id="schema-signalbroadcastdetaildto"></a>

<details>
<summary>SignalBroadcastDetailDto</summary>

One thrown signal with its counters, payload, and recipients per workflow family. Returned by throw, read, cancel, and retry. The counters change as the Worker delivers; `pendingCount` is the total minus the four outcome counts.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | Broadcast ID. |
| `name` | string | Yes | The signal name. |
| `workflowKey` | null or string | Yes | The workflow family the throw named, or the family of the instance it named; null when it addressed all workflows. |
| `allWorkflows` | boolean | Yes | True when `workflowKey` is null. |
| `businessKey` | null or string | Yes | The trimmed business key of a business-key scope; otherwise null. |
| `instanceId` | null or integer (int64) | Yes | The instance of an instance scope; otherwise null. |
| `status` | string | Yes | `delivering`, `completed`, `completedWithIssues` (finished with at least one failed delivery), `expired` (the expiry ended at least one delivery; wins over failed deliveries), or `cancelled`. A broadcast with no recipients is `completed` at once. |
| `totalDeliveryCount` | integer (int32) | Yes | Recipients frozen by the throw. |
| `pendingCount` | integer (int32) | Yes | Deliveries not yet finished. |
| `deliveredCount` | integer (int32) | Yes | Deliveries that reached their wait. |
| `skippedCount` | integer (int32) | Yes | Deliveries whose wait had ended or whose instance had changed, including those the expiry ended. |
| `failedCount` | integer (int32) | Yes | Deliveries that failed; these can be retried until `expiresAt` passes. |
| `cancelledCount` | integer (int32) | Yes | Deliveries cancelled with the broadcast. |
| `thrownBy` | string | Yes | The user's actor identity, the managed client's ID, or the throwing instance's ID as text. |
| `thrownByKind` | string | Yes | `user`, `client`, or `instance` (a workflow's signal throw or end event). |
| `thrownByRoles` | array of string | Yes | The user's roles when it threw; empty for a client and an instance. |
| `payload` | null or [JsonElement](#schema-jsonelement) | Yes | The JSON object the throw sent, or null. |
| `recipientsByWorkflowKey` | array of [SignalRecipientCountDto](#schema-signalrecipientcountdto) | Yes | Recipients per workflow family, most first, at most 50. |
| `recipientsTruncated` | boolean | Yes | True when more than 50 families received the signal. |
| `cancelledBy` | null or string | Yes | Who cancelled the broadcast. Null for a managed client when someone else cancelled its broadcast. |
| `cancellationReason` | null or string | Yes | The cancellation reason, if one was given. Null for a managed client when someone else cancelled its broadcast. |
| `createdAt` | string (date-time) | Yes | When the signal was thrown. |
| `updatedAt` | string (date-time) | Yes | Last change to the counters or status; send it as `expectedUpdatedAt` to retry failed deliveries. |
| `completedAt` | null or string (date-time) | Yes | When the broadcast finished or was cancelled; null while delivering. |
| `cancelledAt` | null or string (date-time) | Yes | When it was cancelled. |
| `thrownByInstanceId` | null or integer (int64) | No | The throwing instance when `thrownByKind` is `instance`; otherwise null. |
| `thrownByNodeId` | null or integer (int32) | No | The signal throw or end event that threw the signal when `thrownByKind` is `instance`; otherwise null. |
| `thrownByNodeName` | null or string | No | That event's name when it threw; otherwise null. |
| `startCount` | integer (int32) | No | How many of `totalDeliveryCount` are starts of a workflow family, each of which creates an instance when it is delivered. Default: `0`. |
| `expiresAt` | null or string (date-time) | No | When the broadcast expires, computed by the database's clock at the throw from `expiresAfter`; null when it never expires. It never changes, also on a retry or a replay. |
| `expiredCount` | integer (int32) | No | How many of `skippedCount` the expiry ended (`broadcast_expired`). Default: `0`. |

</details>

<a id="schema-signalbroadcastsummarydto"></a>

<details>
<summary>SignalBroadcastSummaryDto</summary>

A list row of a broadcast, without its payload, roles, recipients, or cancellation details. The fields have the meanings given in [SignalBroadcastDetailDto](#schema-signalbroadcastdetaildto).

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `name` | string | Yes | — |
| `workflowKey` | null or string | Yes | — |
| `allWorkflows` | boolean | Yes | — |
| `businessKey` | null or string | Yes | — |
| `instanceId` | null or integer (int64) | Yes | — |
| `status` | string | Yes | — |
| `totalDeliveryCount` | integer (int32) | Yes | — |
| `pendingCount` | integer (int32) | Yes | — |
| `deliveredCount` | integer (int32) | Yes | — |
| `skippedCount` | integer (int32) | Yes | — |
| `failedCount` | integer (int32) | Yes | — |
| `cancelledCount` | integer (int32) | Yes | — |
| `thrownBy` | string | Yes | — |
| `thrownByKind` | string | Yes | — |
| `createdAt` | string (date-time) | Yes | — |
| `updatedAt` | string (date-time) | Yes | — |
| `completedAt` | null or string (date-time) | Yes | — |
| `thrownByInstanceId` | null or integer (int64) | No | — |
| `thrownByNodeId` | null or integer (int32) | No | — |
| `thrownByNodeName` | null or string | No | — |
| `startCount` | integer (int32) | No | — |
| `expiresAt` | null or string (date-time) | No | — |
| `expiredCount` | integer (int32) | No | — |

</details>

<a id="schema-signalcatalogentrydto"></a>

<details>
<summary>SignalCatalogEntryDto</summary>

A [signal catalog](#signal-catalog) entry: a signal name with its description, payload contract, and who may throw it.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | The signal name. Fixed at creation. |
| `description` | null or string | Yes | What the signal means. |
| `status` | string | Yes | `active` or `archived`. An archived name cannot be thrown through the API or used by a saved definition. |
| `fields` | array of [SignalCatalogFieldDto](#schema-signalcatalogfielddto) | Yes | The payload contract, in order. A throw may send only these members. |
| `throwRoles` | array of string | Yes | Roles that narrow who may throw, cancel, or retry a broadcast of the name, on top of `Signals.RequiredRole`. Empty narrows nothing. |
| `allowClients` | boolean | Yes | Whether managed API clients with `signals.throw` may throw the name. |
| `allowWorkflows` | boolean | Yes | Whether published workflows may throw the name. |
| `canThrow` | boolean | Yes | Whether the caller could throw the name now. |
| `createdAt` | string (date-time) | Yes | — |
| `createdBy` | null or string | Yes | Who created the entry; null for a managed API client. |
| `updatedAt` | string (date-time) | Yes | Send it back as `expectedUpdatedAt`; preserve its exact precision. |
| `updatedBy` | null or string | Yes | Who last changed the entry; null for a managed API client. |
| `archivedAt` | null or string (date-time) | Yes | When the entry was archived; null while it is active. |

</details>

<a id="schema-signalcatalogfielddto"></a>

<details>
<summary>SignalCatalogFieldDto</summary>

One payload field of a catalog entry. Unknown members and wrong JSON types fail binding.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | 1 to 100 letters, digits, `_`, or `-`, starting with a letter or `_`; unique in the entry ignoring letter case, matched exactly by throws and mapping paths. |
| `dataType` | string | Yes | `string`, `number`, `boolean`, `date`, `datetime`, or `json`. |
| `isArray` | boolean | No | Whether the value is an array of `dataType`. Default: `false`. |
| `required` | boolean | No | Whether every throw must send the field. No field may be JSON null; a throw leaves out an optional field it has no value for. Default: `false`. |
| `description` | null or string | No | At most 300 characters. |

</details>

<a id="schema-signalcatalogimpactdto"></a>

<details>
<summary>SignalCatalogImpactDto</summary>

What a candidate entry would mean for the live workflow versions that use its name. Returned by the preview.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | The signal name. |
| `liveVersionCount` | integer (int32) | Yes | Published versions, and versions with a running instance, that use the name. |
| `problems` | array of [SignalCatalogProblemDto](#schema-signalcatalogproblemdto) | Yes | Their problems against the candidate, in version and node order; at most 200. Empty when the candidate fits. |
| `truncated` | boolean | Yes | True when more problems exist than are listed. |

</details>

<a id="schema-signalcataloglifecyclerequest"></a>

<details>
<summary>SignalCatalogLifecycleRequest</summary>

Archives or reactivates an entry.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedUpdatedAt` | string (date-time) | Yes | The entry's exact `updatedAt` as last read; a stale value returns `409`, unless the entry already has the requested status. Leaving it out returns `400` even then. |

</details>

<a id="schema-signalcataloglistdto"></a>

<details>
<summary>SignalCatalogListDto</summary>

A page of catalog entries, ordered by name, with the catalog mode in effect.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [SignalCatalogEntryDto](#schema-signalcatalogentrydto) | Yes | The entries of the page. |
| `page` | integer (int32) | Yes | The 1-based page index. |
| `pageSize` | integer (int32) | Yes | From 1 to 200. |
| `totalCount` | integer (int64) | Yes | The number of entries that match. |
| `mode` | string | Yes | `Signals.CatalogMode` in effect: `optional` or `required`. |
| `signalRoles` | array of string | Yes | The roles of `Signals.RequiredRole`, which a user needs as well as one of an entry's `throwRoles`; empty for a managed API client. |

</details>

<a id="schema-signalcatalogproblemdto"></a>

<details>
<summary>SignalCatalogProblemDto</summary>

One problem of a workflow version against a catalog entry.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowDefinitionId` | integer (int64) | Yes | The version's ID. |
| `workflowKey` | string | Yes | — |
| `workflowName` | string | Yes | — |
| `version` | integer (int32) | Yes | The version number. |
| `nodeId` | integer (int32) | Yes | The signal event the problem is about. |
| `message` | string | Yes | The problem, as saving or publishing the version would report it; it names the node, the field, and the types, never a value. See [signal catalog checks](node-reference.md#signal-catalog-checks). |

</details>

<a id="schema-signalcatalogusagedto"></a>

<details>
<summary>SignalCatalogUsageDto</summary>

What uses a signal name: the five things that block archiving its entry, and the versions that use it.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | The signal name. |
| `publishedVersionCount` | integer (int64) | Yes | Published workflow versions that use the name. |
| `runningVersionCount` | integer (int64) | Yes | Workflow versions with a running instance that use the name. |
| `activeWaitCount` | integer (int64) | Yes | Active signal waits for the name, boundaries included. |
| `startingFamilyCount` | integer (int64) | Yes | Workflow families whose published default starts on the name. |
| `deliveringBroadcastCount` | integer (int64) | Yes | Broadcasts of the name still delivering. |
| `versions` | [PagedResultOfSignalCatalogVersionUseDto](#schema-pagedresultofsignalcatalogversionusedto) | Yes | A page of every version that uses the name, drafts included, newest first. |

</details>

<a id="schema-signalcatalogversionusedto"></a>

<details>
<summary>SignalCatalogVersionUseDto</summary>

A workflow version that uses a signal name.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowDefinitionId` | integer (int64) | Yes | The version's ID. |
| `workflowKey` | string | Yes | — |
| `workflowName` | string | Yes | — |
| `version` | integer (int32) | Yes | The version number. |
| `isPublished` | boolean | Yes | Whether the version is published. |
| `nodeIds` | array of integer (int32) | Yes | The version's signal events that use the name, in ID order. |

</details>

<a id="schema-signaldeliverydto"></a>

<details>
<summary>SignalDeliveryDto</summary>

One frozen recipient of a broadcast and its outcome: a wait of an instance, or the start of a workflow family. A managed API client receives `resultDescription` as null, because the engine's message can quote a validation expression of the receiving workflow.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | Delivery ID. |
| `broadcastId` | integer (int64) | Yes | — |
| `instanceId` | null or integer (int64) | Yes | The waiting instance of a wait. For a start, the instance it created once it is `delivered`, and null before that or when it created none. |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `workflowDefinitionId` | integer (int64) | Yes | The version the instance ran when the signal was thrown, or for a start the version that listened then. A start that ran names the version it started or tried to start, the family's published default at that moment; one skipped because the family no longer starts on the name keeps the version the throw saw. |
| `signalNodeId` | integer (int32) | Yes | Authored ID of the signal catch, boundary, or start event; for a start, of the version above. |
| `attachedToNodeId` | null or integer (int32) | Yes | The host node of a signal boundary; null for a catch and a start. |
| `cancelActivity` | boolean | Yes | Whether the delivery interrupts a boundary's host; always true for a catch and false for a start. |
| `status` | string | Yes | `pending`, `delivered`, `skipped`, `failed`, or `cancelled`. |
| `resultCode` | null or string | Yes | Null while pending. `caught`, `interrupted`, `branched`, `superseded`, or `started` (a start) when delivered; `subscription_ended`, `stale`, or `business_key_conflict` (a start) when skipped; `signal_payload_invalid`, `signal_delivery_rejected`, `signal_token_limit`, `delivery_error`, or `lease_exhausted` when failed; `broadcast_cancelled` when cancelled. See [Signals](#signals). |
| `resultDescription` | null or string | Yes | The engine's explanation, at most 1,000 characters; null for a managed client. |
| `attemptCount` | integer (int32) | Yes | How many times the delivery finished, including failed attempts that were later retried. |
| `createdAt` | string (date-time) | Yes | When the throw froze it. |
| `updatedAt` | string (date-time) | Yes | — |
| `completedAt` | null or string (date-time) | Yes | When it finished; null while pending. |
| `kind` | string | No | `wait` or `start`. Default: `wait`. |

</details>

<a id="schema-signaleventmodel"></a>

<details>
<summary>SignalEventModel</summary>

The `signal` object of the five signal events. A catch or boundary names the signal it waits for and maps its payload; a start names the signal that starts its workflow, and its mappings declare the start variables; a throw or end event names the signal it throws, its scope, and its payload. See [signal configuration](node-reference.md#signal-configuration).

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | Literal signal name: 1 to 100 lowercase letters, digits, `.`, `_`, or `-`, starting with a letter or digit. |
| `outputMappings` | array of [MessageOutputMappingModel](#schema-messageoutputmappingmodel) | No | Catch and boundary: at most 100 typed mappings whose `path` reads the broadcast's payload; `dataType` and `isArray` are required. Must be empty on a throw or end event. Default: `[]`. |
| `scope` | null or [SignalThrowScopeModel](#schema-signalthrowscopemodel) | No | Required on a throw or end event; rejected on a catch or boundary. Omitted when null. |
| `payload` | null or array of [SignalPayloadEntryModel](#schema-signalpayloadentrymodel) | No | Throw or end event only: at most 100 entries; missing, null, or empty sends no payload. Rejected on a catch or boundary. Omitted when null. |

</details>

<a id="schema-signalpayloadentrymodel"></a>

<details>
<summary>SignalPayloadEntryModel</summary>

One member of the payload a signal throw or end event sends. Exactly one of `variable` and `source` is set. An unknown member fails binding with its path. See [signal payload](node-reference.md#signal-payload).

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | null or string | No | The member name: 1 to 100 letters, digits, `_`, or `-`, starting with a letter or `_`; unique ignoring letter case. Required by validation. |
| `variable` | null or string | No | A declared or produced instance variable, copied whole. Omitted when null. |
| `source` | null or string | No | `instanceId` (a JSON number) or `businessKey` (text) of the throwing instance. Omitted when null. |
| `required` | boolean | No | When true, a missing or null value refuses the throw. Default: `false`; omitted when false. |

</details>

<a id="schema-signalrecipientcountdto"></a>

<details>
<summary>SignalRecipientCountDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowKey` | string | Yes | A workflow family the broadcast reached. |
| `count` | integer (int32) | Yes | Recipients the throw froze in that family, its start included. |
| `startCount` | integer (int32) | No | 1 when the broadcast starts the family, otherwise 0. Entries stored before signal starts existed read as 0. Default: `0`. |

</details>

<a id="schema-signalsubscriptioncountdto"></a>

<details>
<summary>SignalSubscriptionCountDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | Signal name. |
| `workflowKey` | string | Yes | Workflow family. |
| `count` | integer (int32) | Yes | Active signal waits for that name in that family now. |
| `startCount` | integer (int32) | No | 1 when the family's published default starts on the name, otherwise 0; always 0 with a `businessKey` or `instanceId` filter. Default: `0`. |

</details>

<a id="schema-signalsubscriptiondto"></a>

<details>
<summary>SignalSubscriptionDto</summary>

An active wait for a signal, listed on instance detail.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | Subscription ID. |
| `name` | string | Yes | The signal name it waits for. |
| `signalNodeId` | integer (int32) | Yes | Authored ID of the signal event. |
| `signalNodeName` | string | Yes | The event's name in the instance's current version. |
| `attachedToNodeId` | null or integer (int32) | Yes | The host node of a signal boundary; null for a catch. |
| `cancelActivity` | boolean | Yes | Whether a delivered signal interrupts a boundary's host; always true for a catch. |
| `tokenId` | integer (int64) | Yes | The waiting execution token of a catch, or the host's token for a boundary. |
| `createdAt` | string (date-time) | Yes | When the wait started. |

</details>

<a id="schema-signalsubscriptionsummarydto"></a>

<details>
<summary>SignalSubscriptionSummaryDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [SignalSubscriptionCountDto](#schema-signalsubscriptioncountdto) | Yes | Counts by signal name and workflow family, ordered by name and then workflow key, at most 200 rows. |
| `truncated` | boolean | Yes | True when more rows match than were returned. |

</details>

<a id="schema-signalthrowscopemodel"></a>

<details>
<summary>SignalThrowScopeModel</summary>

Which waits a signal throw or end event reaches. Every kind requires the members it lists and allows no other; an unknown member fails binding with its path. See [signal scope](node-reference.md#signal-scope).

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `kind` | null or string | No | `thisInstance`, `thisWorkflow`, `workflow`, `businessKey`, `ownBusinessKey`, or `allWorkflows`, compared exactly. Required by validation. |
| `workflowKey` | null or string | No | The literal target family, for `workflow`, `businessKey`, and `ownBusinessKey` only. Omitted when null. |
| `businessKeyVariable` | null or string | No | The declared single `string` variable holding the target business key, for `businessKey` only. Omitted when null. |

</details>

<a id="schema-startconflictdto"></a>

<details>
<summary>StartConflictDto</summary>

Conflict returned when a start idempotency key or message-start business key is already owned.

Used for start idempotency and message-start business-key conflicts. User-start business-key conflicts use a separate middleware object with existingInstanceId and error.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `code` | string | Yes | Machine-readable conflict code. |
| `instanceId` | integer (int64) | Yes | The existing workflow instance that owns the key. |

</details>

<a id="schema-startinstancerequest"></a>

<details>
<summary>StartInstanceRequest</summary>

Request payload for starting a new workflow instance.

Exactly one of workflowId and workflowKey must be non-null. startEventId is optional; variables must satisfy the selected start event. Idempotency comes from a configured HTTP header, never a request-body field.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowId` | null or integer (int64) | No | Optional exact immutable definition ID; exactly one of workflowId/workflowKey is required. |
| `workflowKey` | null or string | No | Optional stable family key; exactly one of workflowId/workflowKey is required. |
| `startEventId` | null or integer (int32) | No | Optional authored user start-event ID; omission uses the default user start. |
| `variables` | null or object | No | Optional name/value input object; required entries depend on the selected start event. |

</details>

<a id="schema-startinstanceresultdto"></a>

<details>
<summary>StartInstanceResultDto</summary>

Default slim start response. Automatic routing has already run; inspect executionPositions for parallel execution. fault and completion are omitted when null.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `currentNodeId` | integer (int32) | Yes | — |
| `currentNodeName` | string | Yes | — |
| `currentNodeExternalId` | null or string | Yes | — |
| `status` | string | Yes | Lifecycle value; see this resource family’s vocabulary. |
| `businessKey` | null or string | Yes | — |
| `businessKeyUniqueness` | null or string | Yes | — |
| `startedBy` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `fault` | null or [FaultInfoDto](#schema-faultinfodto) | No | — |
| `executionPositions` | array of [ExecutionPositionDto](#schema-executionpositiondto) | No | All exposed token positions; the representative currentNode fields do not imply a single active token. |
| `completion` | null or [CompletionInfoDto](#schema-completioninfodto) | No | — |

</details>

<a id="schema-takeflowrequest"></a>

<details>
<summary>TakeFlowRequest</summary>

Request payload for advancing a workflow instance down a sequence flow.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `variables` | null or object | No | Optional name/value input object; required entries depend on the selected flow. |

</details>

<a id="schema-taskdistributionmodel"></a>

<details>
<summary>TaskDistributionModel</summary>

Machine credentials for the workflow-family task-distribution API.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `clientId` | string | No | — |
| `clientSecret` | string | No | Returned only by creation/rotation; never recoverable from metadata. |

</details>

<a id="schema-throwsignalrequest"></a>

<details>
<summary>ThrowSignalRequest</summary>

Throws a signal. It states exactly one scope: `workflowKey`, `workflowKey` with `businessKey`, `instanceId` alone, or `allWorkflows: true`. See [Signals](#signals).

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | 1 to 100 lowercase letters, digits, `.`, `_`, or `-`, starting with a letter or digit; compared exactly with the waiting events' names. |
| `workflowKey` | null or string | No | One workflow family. At least one version with this key must exist; a family without waits is accepted. |
| `allWorkflows` | boolean | No | True addresses every workflow family. Default: `false`. |
| `businessKey` | null or string | No | With `workflowKey`: only the family's instance with this business key. Trimmed, then 1 to 300 characters, compared exactly and case-sensitively. The family must have enabled business keys. |
| `instanceId` | null or integer (int64) | No | Only this instance; not combined with any other scope field. The instance must exist; it need not be waiting or running. |
| `payload` | null or object | No | A JSON object of at most 262,144 bytes as PostgreSQL prints it. Missing and null both mean no payload. |
| `idempotencyKey` | null or string | No | Trimmed, at most 300 characters, unique per thrower. Repeating the same request with it returns the first broadcast with `200`; a different request with it returns `409`. |
| `expiresAfter` | null or string | No | A fixed ISO-8601 duration from `PT1S` to `P365D`, such as `PT10M`; trimmed. The broadcast expires that long after the database's time at the throw, and deliveries that have not run by then are skipped with `broadcast_expired`. Missing and null both mean it never expires. A number fails binding. See [Signals](#signals). |

</details>

<a id="schema-timerdefinitionmodel"></a>

<details>
<summary>TimerDefinitionModel</summary>

BPMN-aligned timer schedule. Exactly one of timeDate, timeDuration, timeCycle, or, on a timer start event only, cron must be nonblank. On a timer catch or boundary event, timeDate and timeDuration may also be NCalc expressions over stored instance variables, evaluated when the timer activates.

Timer kinds: timeDate, timeDuration, timeCycle, and cron on timer starts. Worker execution is required; see BPMN support for node-specific allowed forms.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `timeDate` | null or string | No | Absolute timer instant, or on a catch or boundary an [expression](node-reference.md#expression-schedules) that gives one, such as `${contractEnd}`; exactly one schedule value must be nonblank. |
| `timeDuration` | null or string | No | ISO 8601 duration (for example PT30S), or on a catch or boundary an [expression](node-reference.md#expression-schedules) that gives one, such as `if(urgent, 'PT4H', 'P2D')`. An activation whose expression cannot be scheduled fails with `400` and a message that names the node and property but no value. |
| `timeCycle` | null or string | No | Supported repeating ISO 8601 schedule; see BPMN support for node-specific restrictions. |
| `cron` | null or string | No | Timer starts only: a five-field [cron schedule](node-reference.md#cron-schedules) such as `0 8 * * 1-5`, at most 128 characters. Omitted when null. |
| `timeZone` | null or string | No | Required with `cron` and allowed only with it: the exact IANA zone the schedule runs in, such as `Europe/London`, at most 100 characters. Omitted when null. |
| `calendar` | null or string | No | Optional name of the [business calendar](#business-calendars) whose working time a `timeDuration` counts. Only with `timeDuration`. See [working-time durations](node-reference.md#working-time-durations). |

</details>

<a id="schema-timerscheduleoccurrencedto"></a>

<details>
<summary>TimerScheduleOccurrenceDto</summary>

One upcoming occurrence of a previewed cron schedule.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `dueAt` | string (date-time) | Yes | The occurrence as a UTC instant, with offset `+00:00`. |
| `localTime` | string (date-time) | Yes | The same instant as the local date and time with the offset the schedule's zone shows then, such as `2026-10-25T01:30:00+01:00`. |

</details>

<a id="schema-timerschedulepreviewdto"></a>

<details>
<summary>TimerSchedulePreviewDto</summary>

The next occurrences of a cron schedule, calculated as the Worker calculates them with this server's time-zone data. A preview reserves nothing.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `cron` | string | Yes | The expression, trimmed. |
| `timeZone` | string | Yes | The IANA zone. |
| `fromUtc` | string (date-time) | Yes | The exclusive UTC reference: the submitted one, or the server's time when it was omitted. |
| `occurrences` | array of [TimerScheduleOccurrenceDto](#schema-timerscheduleoccurrencedto) | Yes | Exactly the requested number, in increasing order of `dueAt`. |

</details>

<a id="schema-timerschedulepreviewrequest"></a>

<details>
<summary>TimerSchedulePreviewRequest</summary>

A cron schedule to preview, which need not be saved.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `cron` | string | Yes | A five-field expression in the [cron dialect](node-reference.md#cron-schedules), at most 128 characters after trimming. |
| `timeZone` | string | Yes | An IANA zone this server knows, with its exact casing, at most 100 characters. |
| `fromUtc` | null or string | No | Exclusive UTC reference ending in `Z` or `+00:00`, such as `2026-11-08T12:00:00Z`. Omitted or null means the server's current time. A value without an offset, or with another offset, is rejected. |
| `count` | null or integer (int32) | No | Occurrences to return, 1 to 10; default 5. A larger value is rejected, not clamped. |

</details>

<a id="schema-unassignusertaskrequest"></a>

<details>
<summary>UnassignUserTaskRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-uncatalogedsignalnamedto"></a>

<details>
<summary>UncatalogedSignalNameDto</summary>

A name that live workflow versions use without a catalog entry.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | The signal name. |
| `versionCount` | integer (int32) | Yes | Published versions, and versions with a running instance, that use it. |

</details>

<a id="schema-uncatalogedsignalnamelistdto"></a>

<details>
<summary>UncatalogedSignalNameListDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `items` | array of [UncatalogedSignalNameDto](#schema-uncatalogedsignalnamedto) | Yes | The names, ordered by name, at most 200. |
| `truncated` | boolean | Yes | True when more names exist than are listed. |
| `mode` | string | Yes | `Signals.CatalogMode` in effect: `optional` or `required`. |

</details>

<a id="schema-updateaimodelrequest"></a>

<details>
<summary>UpdateAiModelRequest</summary>

Replaces one configured AI model's settings. The same field rules as [CreateAiModelRequest](#schema-createaimodelrequest) apply.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | Display name, unique ignoring case. |
| `endpoint` | string | Yes | Base URL of an OpenAI-compatible chat-completions API. |
| `model` | string | Yes | The provider's model name. |
| `reasoningEffort` | null or string | No | `low`, `medium`, `high`; null, blank or `none` sends no reasoning effort. |
| `apiKey` | null or string | No | Write-only. Null or blank keeps the stored key; a value replaces it. |
| `expectedRevision` | integer (int64) | Yes | The model's exact `revision` from the last list. |

</details>

<a id="schema-updatebusinesscalendarrequest"></a>

<details>
<summary>UpdateBusinessCalendarRequest</summary>

Replaces a business calendar's content. The name cannot change.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `timeZone` | string | Yes | As in [CreateBusinessCalendarRequest](#schema-createbusinesscalendarrequest). |
| `weeklyHours` | [BusinessCalendarWeekDto](#schema-businesscalendarweekdto) | Yes | Working periods of each weekday. |
| `holidays` | null or array of [BusinessCalendarHolidayDto](#schema-businesscalendarholidaydto) | No | The complete holiday list; null or empty removes every holiday. |
| `description` | null or string | No | At most 1,000 characters; blank removes the description. |
| `expectedUpdatedAt` | string (date-time) | Yes | The calendar's exact `updatedAt` from the last list; a stale value returns `409`. |

</details>

<a id="schema-updateenginesettingrequest"></a>

<details>
<summary>UpdateEngineSettingRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `value` | string | Yes | — |
| `description` | null or string | No | — |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |

</details>

<a id="schema-updateinstancevariablesrequest"></a>

<details>
<summary>UpdateInstanceVariablesRequest</summary>

Atomically updates one or more variables on one running instance.

1 MiB request limit. Variables are raw administrative writes, not authored input validation. Read the resulting warnings; writes can trigger conditional events.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `variables` | array of [InstanceVariableWriteDto](#schema-instancevariablewritedto) | Yes | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |
| `idempotencyKey` | null or string | No | Optional logical-operation retry key. Not the start-node HTTP idempotency header. |

</details>

<a id="schema-updateinstancevariablesresultdto"></a>

<details>
<summary>UpdateInstanceVariablesResultDto</summary>

Result of one atomic administrative instance-variable operation.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `operationId` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `workflowDefinitionId` | integer (int64) | Yes | Exact immutable workflow-version database ID. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `variables` | array of [InstanceVariableUpdateOutcomeDto](#schema-instancevariableupdateoutcomedto) | Yes | Runtime name/value map or write array as typed here; input contracts and raw administrative writes have different rules. |
| `warnings` | array of [InstanceVariableUpdateIssueDto](#schema-instancevariableupdateissuedto) | Yes | — |
| `batchId` | null or integer (int64) | No | — |
| `batchItemId` | null or integer (int64) | No | — |

</details>

<a id="schema-updateretentionpolicyrequest"></a>

<details>
<summary>UpdateRetentionPolicyRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `retentionDays` | null or integer (int32) | No | null means keep forever; otherwise integer from 1 through 36500. |
| `expectedRevision` | integer (int64) | Yes | Exact current revision from a preceding read. |

</details>

<a id="schema-updatesharedvariableclientrequest"></a>

<details>
<summary>UpdateSharedVariableClientRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `displayName` | string | Yes | — |
| `scopes` | array of string | Yes | Replacement nonempty list of exact-case shared-variables.read, shared-variables.write, signals.throw, and/or signals.read. |
| `expiresAt` | null or string (date-time) | No | Null or a future ISO 8601 instant. |
| `expectedRevision` | integer (int64) | Yes | Exact current revision from a preceding read. |

</details>

<a id="schema-updatesharedvariabledescriptionrequest"></a>

<details>
<summary>UpdateSharedVariableDescriptionRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `description` | null or string | No | — |
| `expectedRevision` | integer (int64) | Yes | Exact current revision from a preceding read. |
| `requestId` | null or string | No | Optional mutation retry identifier; reuse only for the identical logical request. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-updatesharedvariablevaluerequest"></a>

<details>
<summary>UpdateSharedVariableValueRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `value` | [JsonElement](#schema-jsonelement) | Yes | — |
| `expectedRevision` | integer (int64) | Yes | Exact current revision from a preceding read. |
| `requestId` | null or string | No | Optional mutation retry identifier; reuse only for the identical logical request. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-updatesignalcatalogentryrequest"></a>

<details>
<summary>UpdateSignalCatalogEntryRequest</summary>

Replaces everything about an active [signal catalog](#signal-catalog) entry but its name. The field list, the role list, and both switches must be sent, so a body that leaves one out cannot widen who may throw the name or empty its contract by accident; it fails binding with `Missing required properties: ...`. Unknown members and wrong JSON types fail binding too.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedUpdatedAt` | string (date-time) | Yes | The entry's exact `updatedAt` as last read; a stale value returns `409`. |
| `description` | null or string | No | At most 1,000 characters; left out, null, or blank removes the description. |
| `fields` | null or array of [SignalCatalogFieldDto](#schema-signalcatalogfielddto) | Yes | The complete field list, at most 100; `[]` or null removes every field. |
| `throwRoles` | null or array of string | Yes | The complete role list, at most 100; `[]` or null narrows nothing. |
| `allowClients` | boolean | Yes | Whether managed API clients may throw the name. |
| `allowWorkflows` | boolean | Yes | Whether workflows may throw the name. |

</details>

<a id="schema-updateworkflowdelegationpolicyrequest"></a>

<details>
<summary>UpdateWorkflowDelegationPolicyRequest</summary>

Creates or updates a workflow-family delegation policy.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `requiresAcceptance` | boolean | Yes | — |
| `expectedUpdatedAt` | null or string (date-time) | No | Null/omitted for a missing policy; otherwise the exact current policy timestamp is required. |

</details>

<a id="schema-updateworkflowrequest"></a>

<details>
<summary>UpdateWorkflowRequest</summary>

Request payload for updating an existing workflow definition to a new version.

Creates a new immutable version in the source family; publish defaults false.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `definition` | [WorkflowModel](#schema-workflowmodel) | Yes | The structural JSON model of the workflow to update. |
| `publish` | boolean | No | Whether to publish this new version immediately. Default: `false`. |

</details>

<a id="schema-updateworkflowsettingrequest"></a>

<details>
<summary>UpdateWorkflowSettingRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `value` | [JsonElement](#schema-jsonelement) | Yes | — |
| `description` | null or string | No | — |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |

</details>

<a id="schema-userdelegationdto"></a>

<details>
<summary>UserDelegationDto</summary>

A retained standing delegation grant for one stable workflow family.

isActive additionally considers revocation, validity time and acceptance; state filters select acceptanceState rather than isActive.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `delegator` | string | Yes | — |
| `delegate` | string | Yes | — |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `validFrom` | string (date-time) | Yes | — |
| `validUntil` | string (date-time) | Yes | — |
| `requiresAcceptance` | boolean | Yes | — |
| `acceptanceState` | string | Yes | notRequired, pending, accepted, or rejected. |
| `createdBy` | string | Yes | — |
| `creationReason` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `decisionBy` | null or string | Yes | — |
| `decisionAt` | null or string (date-time) | Yes | — |
| `decisionReason` | null or string | Yes | — |
| `revokedBy` | null or string | Yes | — |
| `revokedAt` | null or string (date-time) | Yes | — |
| `revocationReason` | null or string | Yes | — |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `isActive` | boolean | Yes | — |

</details>

<a id="schema-userdelegationlifecyclerequest"></a>

<details>
<summary>UserDelegationLifecycleRequest</summary>

Optimistic lifecycle command used to accept, reject, withdraw, or revoke a grant.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedUpdatedAt` | string (date-time) | Yes | Exact server-returned timestamp for optimistic concurrency. |
| `reason` | null or string | No | Human-readable audit reason; required where non-null in version-change/reactivation requests. |

</details>

<a id="schema-usertaskactionackdto"></a>

<details>
<summary>UserTaskActionAckDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `userTaskId` | integer (int64) | Yes | Exact runtime child/normal work-item database ID. |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `taskStatus` | string | Yes | — |
| `instanceStatus` | string | Yes | — |
| `selectedFlowId` | integer (int32) | Yes | — |
| `currentNodeId` | integer (int32) | Yes | — |
| `currentNodeName` | string | Yes | — |
| `currentNodeExternalId` | null or string | Yes | — |
| `multiInstance` | null or [MultiInstanceProgressDto](#schema-multiinstanceprogressdto) | Yes | — |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `fault` | null or [FaultInfoDto](#schema-faultinfodto) | No | — |
| `executionPositions` | array of [ExecutionPositionDto](#schema-executionpositiondto) | No | All exposed token positions; the representative currentNode fields do not imply a single active token. |
| `completion` | null or [CompletionInfoDto](#schema-completioninfodto) | No | — |
| `delegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |

</details>

<a id="schema-usertaskassignmentackdto"></a>

<details>
<summary>UserTaskAssignmentAckDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `userTaskId` | integer (int64) | Yes | Exact runtime child/normal work-item database ID. |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `operation` | string | Yes | assigned, reassigned, unassigned, or unchanged. |
| `previousOwnership` | string | Yes | — |
| `previousOwner` | null or string | Yes | — |
| `currentOwnership` | string | Yes | — |
| `currentOwner` | null or string | Yes | — |
| `requiresClaim` | boolean | Yes | — |
| `requiresAssignment` | boolean | Yes | — |
| `changed` | boolean | Yes | — |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |

</details>

<a id="schema-usertaskcapabilitiesdto"></a>

<details>
<summary>UserTaskCapabilitiesDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `claimedByMe` | boolean | Yes | — |
| `canClaim` | boolean | Yes | — |
| `canUnclaim` | boolean | Yes | — |
| `canAct` | boolean | Yes | — |

</details>

<a id="schema-usertaskdto"></a>

<details>
<summary>UserTaskDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `nodeExternalId` | null or string | Yes | — |
| `roles` | array of string | Yes | Role strings; this schema determines whether these represent actor claims or a configured permission list. |
| `requiresClaim` | boolean | Yes | — |
| `requiresAssignment` | boolean | Yes | — |
| `status` | string | Yes | pending, active, completed, or cancelled. |
| `claimedBy` | null or string | Yes | — |
| `assignee` | null or string | Yes | — |
| `itemIndex` | null or integer (int32) | Yes | — |
| `itemValue` | null or [JsonElement](#schema-jsonelement) | Yes | — |
| `selectedFlowId` | null or integer (int32) | Yes | — |
| `completedBy` | null or string | Yes | — |
| `result` | null or object | Yes | — |
| `capabilities` | [UserTaskCapabilitiesDto](#schema-usertaskcapabilitiesdto) | Yes | — |
| `multiInstance` | null or [MultiInstanceProgressDto](#schema-multiinstanceprogressdto) | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |
| `completedAt` | null or string (date-time) | Yes | Nullable until completed; ISO 8601 timestamp. |
| `delegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |
| `completedDelegatedAccess` | null or [DelegatedTaskAccessDto](#schema-delegatedtaskaccessdto) | No | — |
| `completionKind` | null or string | No | — |
| `completionReason` | null or string | No | — |
| `administrativeActionBatchId` | null or integer (int64) | No | — |
| `dueAt` | null or string (date-time) | No | The due time saved when the work item was created, in UTC. Omitted when the task has none. |
| `priority` | null or integer (int32) | No | The priority saved when the work item was created; higher values are more urgent. Omitted when the task has none. |
| `dueStatus` | null or string | No | `overdue`, `dueSoon`, or `upcoming` for an active or pending work item with a due time, computed when the response is built. Omitted for completed and cancelled work items. |
| `attributes` | array of [WorkflowAttributeModel](#schema-workflowattributemodel) | No | Authored metadata key/value entries; no workflow authorization semantics are implied. |

</details>

<a id="schema-usertaskflowrolesdto"></a>

<details>
<summary>UserTaskFlowRolesDto</summary>

A selectable action's effective roles for one waiting activation.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `flowId` | integer (int32) | Yes | — |
| `name` | string | Yes | — |
| `roles` | array of string | Yes | Captured action allowlist; an explicitly empty list is unrestricted for this role check. |

</details>

<a id="schema-usertaskrolepolicydto"></a>

<details>
<summary>UserTaskRolePolicyDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `instanceId` | integer (int64) | Yes | Runtime workflow-instance database ID. |
| `tokenId` | integer (int64) | Yes | Runtime execution-token database ID. |
| `nodeId` | integer (int32) | Yes | — |
| `nodeName` | string | Yes | — |
| `userTaskId` | null or integer (int64) | Yes | Exact runtime child/normal work-item database ID. |
| `multiInstanceExecutionId` | null or integer (int64) | Yes | — |
| `rolePolicyId` | integer (int64) | Yes | Immutable captured policy ID, used as expectedRolePolicyId when editing. |
| `roles` | array of string | Yes | Captured task allowlist; an explicitly empty list is unrestricted for this role check. |
| `flows` | array of [UserTaskFlowRolesDto](#schema-usertaskflowrolesdto) | Yes | Every editable selectable non-default action for role replacement. |
| `activeTaskCount` | integer (int32) | Yes | — |
| `pendingTaskCount` | integer (int32) | Yes | — |

</details>

<a id="schema-usertaskroleschangeackdto"></a>

<details>
<summary>UserTaskRolesChangeAckDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `changed` | boolean | Yes | — |
| `policy` | [UserTaskRolePolicyDto](#schema-usertaskrolepolicydto) | Yes | — |

</details>

<a id="schema-usertaskworksummarydto"></a>

<details>
<summary>UserTaskWorkSummaryDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `isMultiInstance` | boolean | Yes | — |
| `activeCount` | integer (int32) | Yes | — |
| `pendingCount` | integer (int32) | Yes | — |
| `claimedCount` | integer (int32) | Yes | — |
| `assignedCount` | integer (int32) | Yes | — |
| `soleClaimedBy` | null or string | Yes | — |
| `soleAssignee` | null or string | Yes | — |
| `normalTaskCount` | integer (int32) | No | — |
| `multiInstanceTaskCount` | integer (int32) | No | — |
| `soleUserTaskId` | null or integer (int64) | No | — |

</details>

<a id="schema-variablemodel"></a>

<details>
<summary>VariableModel</summary>

Represents a variable declaration model within a scope.

Input declarations use required; process declarations use nullable. dataType json is supported in addition to scalar types. Top-level shared aliases use scope shared, sharedKey and access read/readWrite. Node/flow input declarations cannot opt into shared scope/nullability.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int32) | No | The unique integer ID of the variable declaration. |
| `name` | string | No | The declared variable name. |
| `scope` | null or string | No | Optional storage scope for a top-level process variable. A missing value retains the historical instance-scoped behavior; `shared` binds the local variable name to a deployment-wide shared-variable catalog entry. Node and sequence-flow input declarations cannot set this property. |
| `sharedKey` | null or string | No | Deployment-wide shared-variable key for scope shared; name remains the local workflow alias. |
| `access` | null or string | No | Requested shared-variable access (`read` or `readWrite`). Present only for shared top-level declarations. |
| `dataType` | string | No | string, number, boolean, date, datetime, or json. Use isArray for arrays. |
| `isArray` | boolean | No | If true, the variable holds an array of values instead of a single scalar. Default: `false`. |
| `nullable` | boolean | No | If true, a process-level variable may hold JSON null. This contract is supported only for top-level workflow variables; start/flow variables remain input contracts and cannot opt into nullability. Default: `false`. |
| `required` | boolean | No | If true, the variable must be supplied before advancing the transition. Default: `false`. |
| `defaultValue` | null or [JsonElement](#schema-jsonelement) | No | — |
| `validation` | null or string | No | An optional NCalc validation expression. |
| `label` | null or string | No | Optional form label shown instead of the variable name. Start/action inputs only; at most 300 Unicode scalar values. |
| `helpText` | null or string | No | Optional plain-text help shown with the form field. Start/action inputs only; at most 1,000 Unicode scalar values. |
| `options` | null or array of [VariableOptionModel](#schema-variableoptionmodel) | No | Optional fixed choices a form offers for a single string or number value, at most 100. Flowbit.Ui forms offer only these values; the engine still accepts any value of the declared type. Start/action inputs only. |

Responses omit `label`, `helpText`, and `options` when they are not set. Every response that returns declarations, including available flows and administrative-action discovery, carries them. See [form presentation](node-reference.md#form-presentation).

</details>

<a id="schema-variableoptionmodel"></a>

<details>
<summary>VariableOptionModel</summary>

One fixed choice a form offers for a variable.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `value` | [JsonElement](#schema-jsonelement) | Yes | The value submitted when the option is chosen: a nonblank string without surrounding whitespace for a string variable, or a number within the .NET decimal range with at most 15 significant digits and 28 decimal places for a number variable. Unique within the declaration (strings ignore case). |
| `label` | null or string | No | Optional text shown for the option instead of its value; at most 300 Unicode scalar values. |

</details>

<a id="schema-workflowattributemodel"></a>

<details>
<summary>WorkflowAttributeModel</summary>

Represents one ordered, user-authored metadata entry attached to a workflow node or sequence flow.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `key` | string | No | The case-insensitively unique attribute key within its owning element. |
| `value` | string | No | The opaque string value associated with the key. |

</details>

<a id="schema-workflowcallerdto"></a>

<details>
<summary>WorkflowCallerDto</summary>

A published version that calls a family, and whether it passes the contract check.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowId` | integer (int64) | Yes | — |
| `workflowKey` | string | Yes | — |
| `name` | string | Yes | — |
| `version` | integer (int32) | Yes | — |
| `isDefault` | boolean | Yes | — |
| `nodeId` | integer (int32) | Yes | The call node. |
| `nodeName` | null or string | Yes | — |
| `compatible` | boolean | Yes | — |
| `reasonCodes` | array of string | Yes | `call_target_unavailable` or `call_target_incompatible`. |
| `reasons` | array of string | Yes | Safe descriptions of each problem. |

</details>

<a id="schema-workflowdelegationpolicydto"></a>

<details>
<summary>WorkflowDelegationPolicyDto</summary>

Workflow-family policy controlling whether new grants require delegate acceptance. A missing persisted policy is represented by the default values and null audit fields.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `workflowKey` | string | Yes | Stable authored workflow-family key. |
| `requiresAcceptance` | boolean | Yes | Default false when no persisted family policy exists; new grants snapshot the current policy. |
| `createdBy` | null or string | Yes | — |
| `createdAt` | null or string (date-time) | Yes | Server creation timestamp. |
| `updatedBy` | null or string | Yes | — |
| `updatedAt` | null or string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |

</details>

<a id="schema-workflowdetaildto"></a>

<details>
<summary>WorkflowDetailDto</summary>

Represents detailed metadata and structural definition of a workflow version.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | The unique database ID of this workflow version. |
| `name` | string | Yes | The human-readable name of the workflow. |
| `workflowKey` | string | Yes | The stable cross-version identifier of the workflow. |
| `version` | integer (int32) | Yes | The version number (starts at 1). |
| `isPublished` | boolean | Yes | Indicates if this version is published and can start new instances. |
| `isDefault` | boolean | Yes | Indicates if this is the default version for its workflow key (used when starting instances by key). |
| `createdAt` | string (date-time) | Yes | The timestamp when this version was created. |
| `definition` | [WorkflowModel](#schema-workflowmodel) | Yes | The full structural workflow JSON model representation. |

</details>

<a id="schema-workflowmodel"></a>

<details>
<summary>WorkflowModel</summary>

Represents the complete structure and schema of a workflow definition.

The authored definition format includes editor layout as well as execution contracts. Graph/conditional field requirements are semantic and go beyond optional JSON properties; use BPMN support and the example catalog. Legacy steps/actions exist for migration compatibility, not new integration authoring.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | JSON | Yes | Stable workflow-family key. Author a nonblank string of at most 300 Unicode scalars; legacy numeric IDs are normalized on loading. |
| `name` | string | Yes | The human-readable name of the workflow. |
| `initialEventId` | null or integer (int32) | No | The ID of the initial start event node. |
| `variables` | array of [VariableModel](#schema-variablemodel) | No | The list of process-level variables declared in the workflow. |
| `lanes` | array of [LaneModel](#schema-lanemodel) | No | Designer swimlanes for visual grouping. Lane names do not grant runtime authorization. |
| `flowNodes` | array of [FlowNodeModel](#schema-flownodemodel) | Yes | The list of flow nodes (steps, tasks, gateways, events) in the workflow. |
| `sequenceFlows` | array of [SequenceFlowModel](#schema-sequenceflowmodel) | Yes | The list of sequence flows (directed edges) connecting the flow nodes. |
| `cancelRoles` | array of string | No | The list of roles allowed to cancel instances of this workflow. |
| `unclaimRoles` | array of string | No | The list of roles allowed to unclaim tasks in this workflow. |
| `taskAssignmentRoles` | array of string | No | The roles allowed to assign, reassign, or release active user-task work items. An empty list disables task-assignment management for this workflow version. |
| `taskRoleManagementRoles` | array of string | No | Roles allowed to inspect and replace waiting-task role policies. Empty disables this authority. |
| `taskDistribution` | null or [TaskDistributionModel](#schema-taskdistributionmodel) | No | — |
| `initialStepId` | null or integer (int32) | No | — |
| `phases` | array of [LaneModel](#schema-lanemodel) or null | No | — |
| `steps` | array of [LegacyStepModel](#schema-legacystepmodel) or null | No | — |

</details>

<a id="schema-workflowsettingdto"></a>

<details>
<summary>WorkflowSettingDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | — |
| `namespace` | null or string | Yes | — |
| `name` | string | Yes | — |
| `value` | [JsonElement](#schema-jsonelement) | Yes | — |
| `description` | null or string | Yes | — |
| `createdAt` | string (date-time) | Yes | Server creation timestamp. |
| `updatedAt` | string (date-time) | Yes | Server last-change timestamp; preserve exact precision for optimistic commands. |

</details>

<a id="schema-workflowsummarydto"></a>

<details>
<summary>WorkflowSummaryDto</summary>

Represents a summary of a workflow definition version.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | integer (int64) | Yes | The unique database ID of this workflow version. |
| `name` | string | Yes | The human-readable name of the workflow. |
| `workflowKey` | string | Yes | The stable cross-version identifier of the workflow. |
| `version` | integer (int32) | Yes | The version number (starts at 1). |
| `isPublished` | boolean | Yes | Indicates if this version is published and can start new instances. |
| `isDefault` | boolean | Yes | Indicates if this is the default version for its workflow key (used when starting instances by key). |
| `createdAt` | string (date-time) | Yes | The timestamp when this version was created. |

</details>

<a id="schema-workingperioddto"></a>

<details>
<summary>WorkingPeriodDto</summary>

A working period in the calendar's local wall-clock time, from `start` up to `end`.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `start` | string | Yes | `HH:mm`, from `00:00` to `23:59`. |
| `end` | string | Yes | `HH:mm` after `start`, or `24:00` for midnight at the end of the day. |

</details>

<a id="schema-webhookeventcatalogdto"></a>

<details>
<summary>WebhookEventCatalogDto</summary>

The lifecycle event catalog and the database capture switch.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `schemaVersion` | integer (int32) | Yes | Event body schema version; `1`. |
| `envelopeFields` | array of LifecycleEventFieldDto | Yes | Envelope fields in body order: `name`, `type`, `nullable`, `description`. |
| `eventTypes` | array of LifecycleEventTypeDto | Yes | Each `type`, `description`, `subscribable` flag, and `dataFields` in body order. `webhook.test` is listed but not subscribable. |
| `capture` | LifecycleEventCaptureDto | Yes | `enabled` from `Webhooks.CaptureEnabled`; `changedAt`/`changedBy` are its latest setting-edit timestamp/actor, including metadata-only edits. Read-only here; edit through [settings](#settings). See [deployment](deployment.md#lifecycle-webhooks). |

</details>

<a id="schema-createwebhooksubscriptionrequest"></a>

<details>
<summary>CreateWebhookSubscriptionRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `name` | string | Yes | 1–200 characters after trimming. |
| `description` | null or string | No | At most 1,000 characters. |
| `endpointUrl` | string | Yes | Absolute HTTPS URL; see the [validation rules](#lifecycle-webhooks). |
| `eventTypes` | array of string | Yes | Nonempty subscribable event types; stored deduplicated in catalog order. |
| `workflowKey` | null or string | No | Exact existing workflow family; null matches every family. |
| `maxConcurrency` | null or integer (int32) | No | Concurrent requests to this receiver, 1–16; default 4. |

</details>

<a id="schema-updatewebhooksubscriptionrequest"></a>

<details>
<summary>UpdateWebhookSubscriptionRequest</summary>

The fields of [CreateWebhookSubscriptionRequest](#schema-createwebhooksubscriptionrequest) plus `expectedRevision` (integer, required): the subscription's current `revision`.

</details>

<a id="schema-webhookrevisionrequest"></a>

<details>
<summary>WebhookRevisionRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedRevision` | integer (int64) | Yes | The current `revision` of the subscription or delivery; positive. |

</details>

<a id="schema-rotatewebhooksecretrequest"></a>

<details>
<summary>RotateWebhookSecretRequest</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `expectedRevision` | integer (int64) | Yes | The subscription's current `revision`. |
| `overlapSeconds` | null or integer (int32) | No | 0–86,400; default 3,600. During the overlap requests carry a second signature made with the previous key. |

</details>

<a id="schema-webhooksecretresultdto"></a>

<details>
<summary>WebhookSecretResultDto</summary>

Returned once by create and rotate, with `Cache-Control: no-store`.

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `subscription` | [WebhookSubscriptionDto](#schema-webhooksubscriptiondto) | Yes | The subscription after the change. |
| `keyId` | string (uuid) | Yes | The new signing key. Attempts record which keys signed; key ids are not sent to receivers. |
| `secret` | string | Yes | `whsec_` followed by the Base64 256-bit key. Never returned again. |

</details>

<a id="schema-webhooksubscriptiondto"></a>

<details>
<summary>WebhookSubscriptionDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | string (uuid) | Yes | Subscription id. |
| `name`, `description` | string, null or string | Yes | Display metadata. |
| `state` | string | Yes | `active`, `paused`, or `archived`. |
| `pauseReason` | null or string | Yes | `administrator`, `receiverGone`, or `receiverUnavailable` while paused; otherwise null. |
| `maxConcurrency` | integer (int32) | Yes | Concurrent requests allowed to this receiver. |
| `revision` | integer (int64) | Yes | Optimistic revision for management routes. |
| `destination` | WebhookDestinationDto | Yes | Current revision: `revisionId`, `configurationRevision`, confidential `endpointUrl`, safe `origin`, `eventTypes`, `workflowKey`, `createdAt`, `createdBy`. |
| `signingKeys` | array of WebhookSigningKeyDto | Yes | `id`, `status` (`current`, `previous`, `revoked`, `expired`, `retired`), `createdAt`, `createdBy`, `overlapExpiresAt`, `revokedAt`, `revokedBy`, `retiredAt`. Lists show current and previous keys; detail shows every key. Never secret material. |
| `health` | WebhookReceiverHealthDto | Yes | `consecutiveFailures`, `backoffStartedAt`, `backoffUntil`, `lastSuccessAt`, `lastFailureAt`, `lastOutcome`, `lastHttpStatus`, `lastOutcomeAt`. |
| `queue` | WebhookQueueCountsDto | Yes | Outstanding `pending`, `retryScheduled`, `delivering`, and `failed` counts. |
| `createdAt`, `createdBy`, `updatedAt`, `updatedBy` | string | Yes | Audit metadata; `system` marks automatic pauses. |
| `archivedAt`, `archivedBy`, `archiveSettledAt` | null or string | Yes | Archive time and actor, and when outstanding work finished settling. |

</details>

<a id="schema-webhooksubscriptiondetaildto"></a>

<details>
<summary>WebhookSubscriptionDetailDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `subscription` | [WebhookSubscriptionDto](#schema-webhooksubscriptiondto) | Yes | The subscription with every signing key. |
| `revisions` | array of WebhookDestinationRevisionDto | Yes | Newest first: `destination`, `isCurrent`, and `outstandingDeliveries` still targeting it. |

</details>

<a id="schema-webhooktestresultdto"></a>

<details>
<summary>WebhookTestResultDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `deliveryId` | string (uuid) | Yes | The queued test delivery. |
| `eventId` | string (uuid) | Yes | The test event, sent as `webhook-id`. |
| `state` | string | Yes | `pending`. |

</details>

<a id="schema-webhookbulkdeliveryrequest"></a>

<details>
<summary>WebhookBulkDeliveryRequest</summary>

Every field is optional and uses the [delivery-list](#get-apiwebhook-deliveries) meaning and validation: `eventType`, `workflowKey`, `instanceId`, `revisionId`, `failureCode` (one of the listed failure codes), `from` (inclusive), and `to` (exclusive). `from` and `to` accept any UTC offset. An invalid filter or an unknown member returns `400`, so a misspelled filter never widens the action. The route's subscription is always applied.

</details>

<a id="schema-webhookbulkdeliveryresultdto"></a>

<details>
<summary>WebhookBulkDeliveryResultDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `matched` | integer (int32) | Yes | Matching deliveries considered by this request, at most 1,000 plus skipped leases. |
| `changed` | integer (int32) | Yes | Deliveries retried or discarded. |
| `skipped` | integer (int32) | Yes | Matching deliveries left unchanged, such as ones being sent. |
| `hasMore` | boolean | Yes | More eligible deliveries still match; repeat the request to continue. |

</details>

<a id="schema-webhookdeliverydto"></a>

<details>
<summary>WebhookDeliveryDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | string (uuid) | Yes | Delivery id. |
| `eventId` | string (uuid) | Yes | Event id, sent as `webhook-id` on every attempt. |
| `subscriptionId`, `subscriptionName` | string | Yes | Owning subscription. |
| `revisionId`, `configurationRevision`, `destinationOrigin` | integer, integer, string | Yes | The destination captured with the event; the origin omits path and query. |
| `eventType`, `isTest` | string, boolean | Yes | Lifecycle type; test deliveries come from the test route. |
| `workflowKey`, `instanceId` | null or string, null or integer | Yes | Copied from the event. |
| `occurredAt` | string (date-time) | Yes | Event time. |
| `state` | string | Yes | `pending`, `retryScheduled`, `delivering`, `succeeded`, `failed`, or `discarded`. |
| `dueAt` | null or string (date-time) | Yes | Next attempt time while pending or scheduled; otherwise null. |
| `retryGeneration`, `generationAttempts`, `lifetimeAttempts` | integer | Yes | Generation number, send intents in this generation (at most 12), and in total. |
| `lastOutcome`, `lastHttpStatus`, `failureCode` | null or string, null or integer, null or string | Yes | Safe outcome and failure codes; never remote text. |
| `lastAttemptAt`, `settledAt` | null or string (date-time) | Yes | Last send intent; settlement for succeeded or discarded deliveries. |
| `revision` | integer (int64) | Yes | Send as `expectedRevision` to retry or discard. |
| `createdAt`, `updatedAt` | string (date-time) | Yes | Row timestamps. |
| `canRetry`, `canDiscard` | boolean | Yes | Whether the single retry or discard route would currently accept it, from the owning subscription's current state. Retry needs a failed delivery, a current signing key, and an active subscription, or a paused one for a test delivery. Discard needs a pending, scheduled, or failed delivery of a subscription that is not archived. A stale `expectedRevision` can still be refused. |

</details>

<a id="schema-webhookdeliverydetaildto"></a>

<details>
<summary>WebhookDeliveryDetailDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `delivery` | [WebhookDeliveryDto](#schema-webhookdeliverydto) | Yes | The delivery. |
| `endpointUrl` | string | Yes | Full captured destination URL; confidential. |
| `body` | string | Yes | The exact external event body sent on every attempt. |
| `subscriptionState` | string | Yes | The owning subscription's state. |
| `generationStartedAt`, `deadlineAt` | null or string (date-time) | Yes | When this generation's first send intent happened and its 72-hour deadline. |
| `maxAttemptsPerGeneration` | integer (int32) | Yes | `12`. |
| `canRetry`, `canDiscard` | boolean | Yes | The same values as the delivery's own `canRetry` and `canDiscard`; both are `false` for a delivery of an archived subscription. |

</details>

<a id="schema-webhookdeliveryattemptdto"></a>

<details>
<summary>WebhookDeliveryAttemptDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id`, `attemptNumber` | integer | Yes | Attempt id and its unique number within the delivery. |
| `retryGeneration`, `leaseGeneration` | integer | Yes | Generation and lease fence of the attempt. |
| `signingKeyIds` | array of string (uuid) | Yes | Keys that signed the request; empty when nothing was sent. |
| `acquiredAt`, `sendIntentAt`, `completedAt` | string or null (date-time) | Yes | Lease acquisition, send intent (null when released before sending), and completion. |
| `outcome`, `httpStatus`, `durationMilliseconds` | null or string, null or integer, null or integer | Yes | Safe outcome, status when headers arrived, and send duration. |

</details>

<a id="schema-webhookdeliveryactionresultdto"></a>

<details>
<summary>WebhookDeliveryActionResultDto</summary>

| Field | JSON type / schema | Required | Meaning / default |
| --- | --- | --- | --- |
| `id` | string (uuid) | Yes | Delivery id. |
| `state` | string | Yes | `pending` after retry, `discarded` after discard. |
| `revision` | integer (int64) | Yes | The delivery's new revision. |
| `retryGeneration` | integer (int32) | Yes | Current retry generation. |

</details>


## Worker operational endpoints

These endpoints belong to **Flowbit.Worker**, on its configured operational listener, not the API's origin. They have no built-in bearer authorization. Configure network exposure as described in [Deployment](deployment.md).

| Method and path | Purpose and response | Parameters/body | Failure behavior |
| --- | --- | --- | --- |
| `GET /health/live` | Process liveness; `200 text/plain` with `Healthy` when live. | None. | Health-check failures return `503` with health status text. |
| `GET /health/ready` | Reports whether every migration in the Worker build has been applied and the Worker has completed its first successful durable-queue query. Webhook problems (unusable key protection with delivery enabled, or a recently failing webhook loop) report `Degraded`, which still answers `200`. | None. | Before both hold it returns `503`; the Worker log lists any pending migrations. The readiness flag then stays set: it is not a continuous database connectivity check or proof that the queue is empty. Receiver outages never affect it. |
| `GET /metrics` | Prometheus exposition; `200 text/plain; version=0.0.4; charset=utf-8`, including the `flowbit_webhooks_*` series listed in [deployment](deployment.md#lifecycle-webhooks). | None. | No custom JSON error contract. |

```http
GET /health/live HTTP/1.1
Host: localhost:8081

HTTP/1.1 200 OK
Content-Type: text/plain

Healthy
```

```http
GET /health/ready HTTP/1.1
Host: localhost:8081

HTTP/1.1 200 OK
Content-Type: text/plain

Healthy
```

```http
GET /metrics HTTP/1.1
Host: localhost:8081

HTTP/1.1 200 OK
Content-Type: text/plain; version=0.0.4; charset=utf-8

# TYPE flowbit_worker_ready gauge
flowbit_worker_ready 1
# TYPE flowbit_worker_jobs_active gauge
flowbit_worker_jobs_active 0
```

The metrics response body is Prometheus text generated by the Worker; metric names and labels are defined in [WorkerTelemetry](../Flowbit/src/Flowbit.Worker/WorkerTelemetry.cs). It is not JSON.

## API development endpoints

`GET /` on the API returns `302 Found` with `Location: /swagger`. In Development, `GET /openapi/v1.json` returns the OpenAPI document (`200 application/json`) and `/swagger` serves the Swagger UI. Those development surfaces are not enabled in Production; the root redirect is not a production health check.

```http
GET / HTTP/1.1
Host: localhost:5017

HTTP/1.1 302 Found
Location: /swagger
```

```http
GET /openapi/v1.json HTTP/1.1
Host: localhost:5017

HTTP/1.1 200 OK
Content-Type: application/json
```

The OpenAPI JSON is intended for Swagger UI, generated SDKs, and AI coding tools. Every published operation has a stable path-derived `operationId`, purpose-specific summary and description, descriptions for parameters and JSON request bodies, status-specific response descriptions, and descriptions for component schemas and their properties. The generated contract also distinguishes bearer authentication, paired message-client credentials, paired task-distributor credentials, and the bearer-or-client alternatives on shared-variable data routes.

OpenAPI generation is guarded by `OpenApiContractTests`: it hosts the real endpoint map without PostgreSQL and fails if a new route lacks a canonical catalog entry, operation IDs collide, descriptive metadata is missing, or the machine-client security pairs regress. Add or change the matching catalog description whenever an HTTP route changes.

The endpoint rules and examples in this reference remain authoritative for service validation, concurrency, business semantics, and workflow-authored header names that static OpenAPI metadata cannot express. In particular, message correlation/idempotency headers and start idempotency headers are selected by the immutable workflow definition rather than by one fixed global header name.

---

[Documentation home](index.md) · [Developer guide](developer-guide.md) · [BPMN support](bpmn-support.md) · [Deployment](deployment.md)
