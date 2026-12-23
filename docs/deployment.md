# Deployment and operations

[Documentation home](index.md) · [Local setup](getting-started.md) · [Developer guide](developer-guide.md) · [API reference](api-guide.md)

Flowbit runs as a .NET 10 API backed by PostgreSQL. Deploy `Flowbit.Worker` when using durable tasks, timers, durable conditionals, signals, administrative batches, or retention cleanup. `Flowbit.Ui` is optional for HTTP integrations. It supports [OpenID Connect sign-in](openid-connect.md) with isolated per-login sessions on one UI instance; its shared test-identity utility is restricted to DevelopmentToken mode in Development.

For a disposable development database and your first working instance, follow [Getting started](getting-started.md). This guide covers deployed services, migration ordering, and operational behavior of the current checkout.

## Contents

- [Deployment layout](#deployment-layout)
- [Local Docker Compose stack](#local-docker-compose-stack)
- [Configuration](#configuration)
- [AI authoring and local OCR](#ai-authoring-and-local-ocr)
- [Authentication boundaries](#authentication-boundaries)
- [Build and publish](#build-and-publish)
- [Database migrations](#database-migrations)
- [Upgrade and compatibility rules](#upgrade-and-compatibility-rules)
- [Call activity rollout](#call-activity-rollout)
- [Cron timer starts](#cron-timer-starts)
- [Lifecycle webhooks](#lifecycle-webhooks)
- [Worker operation](#worker-operation)
- [Capacity planning](#capacity-planning)
- [Monitoring and recovery](#monitoring-and-recovery)
- [Retention and backup](#retention-and-backup)

## Deployment layout

| Component | Requirement | Responsibility |
| --- | --- | --- |
| PostgreSQL | PostgreSQL 17 is the development/test baseline. | Definitions, instances, tokens, work items, variables, shared state, audit, jobs, leases, and incidents. All Flowbit objects and EF migration history use the `flowbit` schema. |
| API | .NET 10 / ASP.NET Core runtime for the framework-dependent publish below. | Authenticated HTTP APIs, validation, synchronous transitions, and durable work creation. |
| Worker | Same runtime and database; needed for features listed above. | Leases and executes durable work, timer schedules, batches, signal deliveries, metrics, and cleanup. |
| UI | Optional ASP.NET Core / Blazor Server application. Its host must resolve IANA time-zone ids: the provided `noble` image includes the data, and Windows hosts map the ids through ICU. | Management and demo client for the API; browser circuits use the server-side API client. Each circuit shows and reads times in its browser's time zone, and uses UTC, labelled on every time, for a zone the host cannot find. |
| Editor | Shared static document and adjacent assets under `Flowbit.Ui/wwwroot/editor/`. | Authors JSON locally or inside Flowbit.Ui. Local file authoring needs neither the database nor a Worker; API saves require API/database access. |

Run API/Worker replicas against the same authoritative database, with matching runtime configuration and compatible binaries. In-memory definition caches are rebuildable. PostgreSQL locking and durable fences coordinate mutations; extra API/Worker replicas do not replace a database availability and recovery strategy. OIDC currently supports one UI instance: its session/token store is in memory and restarting it signs users out.

Terminate HTTPS at a configured hosting boundary or configure Kestrel certificates. For a reverse proxy, configure `ReverseProxy:KnownProxies` with the actual proxy IP addresses and verify the external HTTPS scheme/host and OIDC callbacks. Do not accept arbitrary forwarded headers. The API and UI invoke HTTPS redirection. A browser frontend that calls the API directly also needs an explicit origin/CORS design; the bundled UI calls from its server.

## Local Docker Compose stack

The root [compose.yaml](../compose.yaml) runs PostgreSQL 17, the API, UI, and Worker together. It is a local development setup: every published port binds to `127.0.0.1`, all application hosts use `Development`, and the UI retains its shared test identity. Docker with Linux containers and a current Docker Compose plugin is sufficient; the .NET SDK runs inside the image builds.

For built-in username/password accounts, follow [Docker Compose with password login](local-authentication.md#docker-compose-with-password-login) for localhost HTTPS, or [password login over HTTP on a local network](local-authentication.md#password-login-over-http-on-a-local-network) for development access from other PCs. Both overrides reuse the database and Worker. The `.env` `COMPOSE_FILE` selection makes ordinary Compose commands use the selected override. The test-identity defaults below describe the base file.

Run from the repository root. These commands work in PowerShell and Bash:

```text
docker compose version
docker compose up --build -d --wait
docker compose ps
docker compose logs --tail=100 api worker ui
```

| Service | Default host address | Container address |
| --- | --- | --- |
| UI | [Flowbit.Ui](http://127.0.0.1:15152) and [Test identity](http://127.0.0.1:15152/token) | `http://ui:8080` |
| API | [Swagger](http://127.0.0.1:15017/swagger) and [OpenAPI](http://127.0.0.1:15017/openapi/v1.json) | `http://api:8080` |
| Worker | [Readiness](http://127.0.0.1:18081/health/ready), [liveness](http://127.0.0.1:18081/health/live), and [metrics](http://127.0.0.1:18081/metrics) | `http://worker:8081` |
| PostgreSQL | `127.0.0.1:55439` | `postgres:5432` |

Startup waits for PostgreSQL's `pg_isready` health check before creating the API. The API applies migrations before accepting HTTP requests; a successful `/openapi/v1.json` check then allows the UI and Worker to start. Compose uses `depends_on` with `service_healthy` for this ordering, as described in the [Docker startup-order documentation](https://docs.docker.com/compose/how-tos/startup-order/). The Worker readiness check becomes healthy once no migration from its build is pending and its first durable-queue query succeeds, and remains latched; it does not continuously verify database availability. Compose allows 45 seconds for Worker shutdown, covering its default 30-second drain plus the 10-second allowance for cancelling and releasing unfinished jobs.

The UI calls the API through `http://api:8080`; application database connections use `postgres:5432`. Host port changes do not change these internal addresses. The API and UI receive matching JWT configuration. Both execution hosts allow the sample `depId` claim; supply any additional workflow context values consistently to API and Worker as described under [Configuration](#configuration).

Defaults work without a `.env` file. To customize them, copy [.env.example](../.env.example) to `.env` and edit its values before startup. PowerShell uses `Copy-Item .env.example .env`; Bash uses `cp .env.example .env`.

Use letters, digits, and underscores for the database and user names. Single-quote `.env` passwords containing `$` so Compose preserves them literally. API and Worker receive the password separately through [Npgsql's `PGPASSWORD` support](https://www.npgsql.org/doc/connection-string-parameters#environment-variables), so password quotes and semicolons do not become connection-string syntax.

| Variable | Default | Purpose |
| --- | --- | --- |
| `POSTGRES_DB` | `flowbit` | Initial database name. |
| `POSTGRES_USER` | `flowbit` | Initial PostgreSQL user. |
| `POSTGRES_PASSWORD` | `flowbit-local-only` | Public local-development database password. |
| `POSTGRES_PORT` | `55439` | Host database port. |
| `FLOWBIT_API_PORT` | `15017` | Host API port. |
| `FLOWBIT_UI_PORT` | `15152` | Host UI port. |
| `FLOWBIT_WORKER_PORT` | `18081` | Host Worker operational port. |
| `FLOWBIT_API_DB_POOL_SIZE` | `60` | The API's `Maximum Pool Size`; see [database connections](#database-connections). The Worker sizes its own pool. |
| `FLOWBIT_JWT_ISSUER` | `flowbit-local` | Shared API/UI issuer. |
| `FLOWBIT_JWT_AUDIENCE` | `flowbit-api` | Shared API/UI audience. |
| `FLOWBIT_JWT_KEY` | `flowbit-local-development-signing-key-change-me-2026` | Public local-development signing key. |
| `FLOWBIT_WEBHOOK_CERT_DIR` | `./dev/webhooks` | Host folder mounted read-only into the API and Worker at `/run/flowbit/webhooks`; put `webhook-keys.pfx` there to use [lifecycle webhooks](#lifecycle-webhooks). Without it, webhook secret routes return `503` and everything else works. |
| `FLOWBIT_WEBHOOK_CERT_PASSWORD` | `flowbit-local-webhooks` | Password of that local certificate. |
| `FLOWBIT_WEBHOOK_DELIVERY_ENABLED` | `false` | Lets the Worker send webhook requests. |

The PostgreSQL service has 1 GB of shared memory (`shm_size`). Docker otherwise gives a container 64 MB of `/dev/shm`, and on large tables PostgreSQL's parallel queries then fail with `53100: could not resize shared memory segment`; give any PostgreSQL container you run yourself the same, for example `docker run --shm-size=1g`.

The PostgreSQL service stores data in the Compose-managed `postgres-data` named volume. Database initialization variables apply when the volume is empty; editing `.env` does not rename an existing database or rotate its user's password. Retain the matching values or update PostgreSQL deliberately. Stop the stack while retaining its database with:

```text
docker compose down
```

Run `docker compose up --build -d --wait` again to resume. For an intentional reset of this local stack, `docker compose down --volumes` **deletes its database volume and all saved workflows, instances, and history**. API/UI file logs and UI circuit state are container-local; use Compose logs while investigating failures. Workflow definitions are imported explicitly; startup does not load examples. The standalone [editor](../flowbit-editor.html) still opens directly in a browser with its complete asset folder. UI publishing and Docker builds include that folder automatically. Keep the editor document and adjacent CSS/JS from the same release; hosted integration mounts the shared editor directly into the UI and uses streamed JSON interop, with API requests made by the UI server. Restart a running development UI after adding assets so its static-asset manifest includes them; asset-load errors identify the failed URL.

Each application has a Dockerfile under its project directory. All three require the repository root as build context:

```text
docker build -f Flowbit/src/Flowbit.Api/Dockerfile -t flowbit-api:local .
docker build -f Flowbit/src/Flowbit.Ui/Dockerfile -t flowbit-ui:local .
docker build -f Flowbit/src/Flowbit.Worker/Dockerfile -t flowbit-worker:local .
```

Build stages use the [.NET SDK image](https://github.com/dotnet/dotnet-docker/blob/main/README.sdk.md); the final images run as a non-root user on the [.NET 10 ASP.NET Core runtime image](https://github.com/dotnet/dotnet-docker/blob/main/README.aspnet.md), including the Worker because it hosts HTTP health and metrics endpoints. The runtime variants use Ubuntu Noble.

The UI Dockerfile copies Razor sources before restore so the SDK includes Blazor's framework assets. Its health check requests anonymous `/health/live` and the Blazor client script; it works in either authentication mode. Liveness does not check API/provider/database availability, and the script probe detects missing interactive assets.

This Compose file explicitly selects DevelopmentToken and is not a production deployment template. Changing only `DOTNET_ENVIRONMENT` disables automatic migrations and the API's development OpenAPI health check, and DevelopmentToken outside Development fails startup. For deployment, apply [reviewed migrations](#database-migrations), provide a suitable API readiness probe, configure [OIDC](openid-connect.md) and HTTPS, and follow the upgrade procedure below. The optional [Keycloak Compose file](../compose.oidc.yaml) is a separate local provider for host-run HTTPS API/UI. Before rebuilding against an existing local database after schema changes, stop the stack so old API/Worker processes cannot run during migrations.

## Configuration

ASP.NET Core configuration accepts JSON and environment variables. Use `__` to separate nested environment keys. Supply connection strings and signing/client secrets from your deployment's protected configuration mechanism; checked-in values are development examples.

| Setting / environment key | Applies to | Purpose and current behavior |
| --- | --- | --- |
| `ConnectionStrings:Flowbit` / `ConnectionStrings__Flowbit` | API, Worker, EF tooling | Npgsql connection string. Set explicitly; do not inherit a developer machine's database. Legacy `ConnectionStrings:WorkflowEngine` remains a fallback. Set `Maximum Pool Size` on every API; the API and Worker add statement preparation and `jit=off` unless the string sets them. See [database connections](#database-connections). |
| `DOTNET_ENVIRONMENT` | All hosts | Use `Production` for a deployed service. Development API startup applies migrations automatically and exposes OpenAPI/Swagger. |
| `ASPNETCORE_URLS` | API, UI | Host listener URLs. Worker instead uses `FlowbitWorker:HealthListenUrl`. |
| `Authentication:Mode` | API, UI | Select `OpenIdConnect` for provider sign-in, or `Local` for database-backed login/shared-key tokens. `DevelopmentToken` is accepted only in Development. |
| `Authentication:Local:*` | API only | Local issuer, audience, signing key, password/session limits and initial administrator. See [Local authentication](local-authentication.md). Never copy the key or bootstrap password into UI configuration. |
| `Authentication:Oidc:*` | API, UI | Trusted authority, API audience/scope/claim mapping, and UI client/scopes/PKCE. See the complete [configuration table](openid-connect.md#modes-and-configuration). |
| `Authentication:Session:*`, `Authentication:DataProtection*` | UI | Absolute session lifetime, circuit revalidation, persisted key-ring path and key protection. One UI instance; see [session operations](openid-connect.md#session-behavior-and-operations). |
| `ReverseProxy:KnownProxies` | API, UI | Explicit proxy IP allowlist for forwarded headers, in addition to framework loopback defaults. Both hosts process these headers before HTTPS and authentication. |
| `AllowedHosts` | API, UI | Semicolon-separated direct and forwarded host allowlist. The UI requires explicit public hostnames outside Development in OIDC and Local modes. API configuration is optional and retains its `*` default. |
| `Jwt:Issuer`, `Jwt:Audience`, `Jwt:Key` | API; matching values for development UI | Symmetric test-token validation only in DevelopmentToken mode. No fallback in OpenIdConnect mode. |
| `WorkflowApi:BaseUrl` / `WorkflowApi__BaseUrl` | UI | Server-to-server API address, default `http://localhost:5017`. |
| `WorkflowContext:Config:<name>` / `WorkflowContext__Config__<name>` | API and Worker | Trusted `config.<name>` values for expressions and placeholders, including integration endpoints/credentials. Supply the same required values to both execution hosts. |
| `WorkflowContext:AllowedClaims` / `WorkflowContext__AllowedClaims__0` etc. | API and Worker | Allowlist for `sys.claim.*`. API sample configuration allows `depId`; Worker does not automatically inherit it. Durable jobs store only the caller claims these names resolve to on the enqueuing host, so a claim must be allowed on both hosts to reach Worker-side expressions. |
| `WorkflowAudit:AllowedClaims` / `WorkflowAudit__AllowedClaims__0` etc. | API and Worker | Selected JWT claims captured in history and node detail. Default `[]` disables capture; independent of expression access. See [selected-claim audit](#selected-claim-audit). |
| `WorkflowDurableProcessing:PublicationEnabled` | API | Blocks publication/default selection of definitions requiring durable processing when false. The checked-in API value is true; set false explicitly during a gated rollout. It is not a Worker pause switch. |
| `WorkflowCallActivities:MaxDepth`, `WorkflowCallActivities:MaxOpenInvocationsPerRoot` | API and Worker | Limits checked when a call is admitted: nesting depth (default 8, range 1–32), exact because depth is immutable, and a soft threshold on a tree's open calls (default 256, range 1–4096). Startup fails on a value outside its range. Use identical values on every replica. See [call activity rollout](#call-activity-rollout). |
| `WorkflowMessageDelivery:MaxPayloadBytes` | API | Message request limit, default 1,048,576 bytes. |
| `WorkflowSearch:TimeoutSeconds` / `WorkflowSearch__TimeoutSeconds` | API | How long the count and page of an instance list, inbox, task-management, task-distribution, or node-execution search may run in PostgreSQL, default 15 seconds, range 1–25. A search that passes it returns `400` with the code `search_too_broad` instead of `500`; see [search limits](#search-limits). It must be below the connection string's `Command Timeout` (Npgsql's default is 30 seconds), or the API refuses to start. |
| `WorkflowServiceTasks:MaxTimeoutSeconds`, `MaxResponseBodyBytes` | API and Worker | REST upper bounds, defaults 300 seconds and 1,048,576 bytes. Authored node limits still apply. |
| `WorkflowScript:*` | API and Worker | Jint limits: defaults include 5-second timeout, 100,000 statements, 8,000,000 memory bytes, recursion 128, stack 256, regex timeout 1,000 ms, array size 10,000, and output depth/items/bytes 32 / 10,000 / 1,048,576. |
| `WorkflowDiagnostics:VerifySkips` | API and Worker | For test hosts only; leave it unset in production. The engine leaves out statements that have nothing to do for a definition, node, or task. With this on, each one runs after all, and when a statement would have had work the request fails with `500`, or the job fails and opens an incident after its retries. It adds database work to every transition, and the host logs a warning at startup while it is on. |
| `FlowbitWorker:*` | Worker | Concurrency, lease, polling, operational listener, and cleanup options; see [Worker operation](#worker-operation). |
| `Webhooks:*` | API and Worker | Lifecycle webhook delivery, its own PostgreSQL pool, the operator's destination policy, and the certificate that wraps the shared webhook key ring; see [lifecycle webhooks](#lifecycle-webhooks). Delivery is off by default. |
| `Serilog:*` / `Logging:*` | API/UI / Worker | API/UI use Serilog console and rolling file configuration. Worker uses .NET logging configuration. Route logs to the deployment's collector and protect their access. |

For example, these are configuration names and **public placeholders**, not usable credentials:

```text
ConnectionStrings__Flowbit=Host=DB_HOST;Port=5432;Database=FLOWBIT_DATABASE;Username=FLOWBIT_USER;Password=INJECTED_DATABASE_SECRET
Authentication__Mode=OpenIdConnect
Authentication__Oidc__Authority=https://YOUR_IDENTITY_PROVIDER/ISSUER_PATH
Authentication__Oidc__Audience=YOUR_FLOWBIT_API_AUDIENCE
Authentication__Oidc__ClientId=YOUR_CONFIDENTIAL_UI_CLIENT
Authentication__Oidc__ClientSecret=INJECTED_UI_CLIENT_SECRET
Authentication__DataProtectionKeysPath=/var/lib/flowbit/ui-keys
Authentication__DataProtectionCertificatePath=/run/secrets/flowbit-ui-key-protection.pfx
Authentication__DataProtectionCertificatePassword=INJECTED_CERTIFICATE_PASSWORD
AllowedHosts=YOUR_PUBLIC_UI_HOSTNAME;127.0.0.1
WorkflowContext__Config__exampleApiBaseUrl=https://YOUR_CONTROLLED_SERVICE
WorkflowContext__Config__exampleApiToken=INJECTED_SERVICE_SECRET
WorkflowContext__AllowedClaims__0=depId
WorkflowDurableProcessing__PublicationEnabled=false
FlowbitWorker__HealthListenUrl=http://127.0.0.1:8081
```

Apply each name only to the host identified in the table; the key-ring certificate
example is for a Linux UI deployment. DevelopmentToken load tools must target a
Development API. A custom `LoadTest` environment is not an exemption: it requires
OIDC configuration, and the existing HMAC-minting tools do not acquire OIDC tokens.

Engine and workflow **settings stored in PostgreSQL** are distinct from host configuration. They are managed through [settings APIs](api-guide.md#settings), not arbitrary environment variable names. The [built-in engine settings reference](engine-settings.md) owns the complete inventory, accepted values, runtime defaults, seed migrations, and change timing, including permissions, execution and batch limits, identity, lifecycle capture, and the reserved AI catalog. Engine settings carry `CreatedBy`/`UpdatedBy` from authenticated writes (unknown historical actors are null), including writes through AI model management. Missing/default management roles are generally `admin`; definition-owned permissions remain separate. The `AiAuthoring.Models` row holds the [AI model catalog](#ai-model-catalog) and is managed only through the AI models page and API.

`Authentication.UserIdentityClaim` is a persisted engine setting read at API startup. Configure the intended claim before starting replicas, then restart APIs together when changing it. A configured claim is authoritative and strict; a non-default OIDC `NameClaimType` is the next strict override. Otherwise all modes use `Username`, then the .NET `ClaimTypes.Name` URI, then `sub`/mapped `NameIdentifier`. Only absent claims fall through; an invalid present claim fails authentication. See the [authentication context API](api-guide.md).

### Database connections

Every pool the API and Worker open from `ConnectionStrings:Flowbit`, including retention's and the webhook queue's, adds two settings unless the connection string sets them itself:

| Default | Connection-string setting | Why | To turn it off |
| --- | --- | --- | --- |
| Automatic statement preparation | `Max Auto Prepare=200;Auto Prepare Min Usages=2` | Npgsql prepares a statement the second time a pooled connection runs it, so PostgreSQL stops parsing and planning it on every call. The purchase-request path uses about 165 distinct statements, so 200 per connection holds them all. | `Max Auto Prepare=0` |
| PostgreSQL's JIT compiler off | `-c jit=off`, added to `Options` | Past about 100,000 open tasks PostgreSQL compiled the inbox statement on every call, about 0.75 seconds each. No Flowbit statement measured ran faster with JIT on. | Set `jit` in `Options`, for example `Options=-c jit=on` |

A key counts as set whatever its value, in either spelling Npgsql accepts (`Max Auto Prepare` or `MaxAutoPrepare`). A startup option overrides a database's or role's setting, so `ALTER DATABASE ... SET jit` does not change Flowbit's sessions; set `jit` in `Options` instead. [Capacity planning](#connection-defaults-and-the-gateway-index) records what each setting changed.

Prepared statements cost PostgreSQL memory: a warm API connection held 16–18 MB with them and 7.4 MB without. Allow about 10 MB more for each pooled connection when you size the server.

**Generic plans.** After five executions PostgreSQL may keep one generic plan for a prepared statement instead of planning each call for its values. On a database with 250,000 open tasks that made two reads slower than without preparation: a manager's inbox (1.55 s against 1.32 s) and the node-execution search over one day (1.04 s against 0.61 s). The node-execution search therefore runs in a transaction of its own with `SET LOCAL plan_cache_mode = force_custom_plan`, which brings it back to 0.61 s; inside a caller's transaction it sets the mode back when it returns. The inbox keeps its generic plan: every task action reads it, and replanning it on each call cost 5–17% of purchase-request throughput. Setting `-c plan_cache_mode=force_custom_plan` in `Options` forces custom plans for every statement, the inbox included, but on a small database that cost about 17% of purchase-request throughput.

**Pool size.** Set `Maximum Pool Size` on every API's connection string, so that every API and [Worker](#worker-operation) pool, plus administrative connections, fits below PostgreSQL's `max_connections`. Npgsql's default is 100 connections per pool, the same as PostgreSQL's default limit, so one busy API can take every connection and leave none for the Worker: 132 simultaneous users once failed 42 instance starts with `53300: sorry, too many clients already`. An API whose connection string sets no pool size logs a warning at startup. The Compose stack gives the API 60 (`FLOWBIT_API_DB_POOL_SIZE`). Besides its runtime pool, an API can open up to 2 retention connections and, for webhook management, up to `Webhooks:ConnectionPoolSize` (20). The Worker sizes its own runtime pool.

**One connection for each request.** An API request takes one connection from the runtime pool at its first statement, uses it for all its later statements and transactions, and gives it back before its response is written, or when its handler fails; a request that never reaches the database takes none. Before, it took a connection around each statement or transaction, and Npgsql sent seven statements to reset a connection each time: a plain purchase request now takes 21 connections, one for each HTTP request, where it took 130. `Maximum Pool Size` therefore bounds the API requests that use the database at once, so size it for the requests you expect in flight on each API rather than for their statements. A request that finds the pool empty waits at its first statement for up to the connection string's `Timeout` (15 seconds by default) and then fails with `500`, as any statement did before. The AI assistant's turns and document extraction, which can run for up to 30 minutes, are the exception: they take a connection only while they use one.

**Connection poolers.** Flowbit runs behind a pooler such as PgBouncer without a code change; configure the pooler and the connection strings by its pool mode. In session mode a client keeps one server connection; in transaction mode each transaction may run on a different one.

| Concern | Session mode | Transaction mode |
| --- | --- | --- |
| Prepared statements | Work unchanged. | Use PgBouncer 1.21 or later with `max_prepared_statements` above 0, which prepares each statement again on the server connection that runs it. With an older pooler set `Max Auto Prepare=0`, which cost about a third of purchase-request throughput in the measurements. |
| JIT off | Flowbit sends `-c jit=off` in the `options` startup parameter. If the pooler refuses that parameter, list `options` in PgBouncer's `ignore_startup_parameters`; it then drops it, so turn JIT off for the database instead: `ALTER DATABASE flowbit SET jit = off`. | The same. |
| Worker wake-ups | Work unchanged. | The Worker holds two `LISTEN` connections for wake-ups, which need a session of their own. Connect the Worker directly to PostgreSQL or through a session-mode pool. Through a transaction-mode pool the notifications are not reliable, and jobs start on the Worker's poll (`PollMilliseconds`, 1 second) instead. |
| Migrations | Apply them over a direct connection. Several build indexes or validate constraints outside a transaction. | The same. |

Everything else Flowbit keeps on a session lasts one transaction: its advisory locks are `pg_advisory_xact_lock`, the lifecycle-capture switch is a transaction-local setting, and the node-execution search's plan mode is `SET LOCAL` in its own transaction. Keep `Maximum Pool Size` on every API: behind a pooler it caps the connections to the pooler, and the pooler's own pool caps those to PostgreSQL. No measurement on this page ran behind a pooler.

**Migrations while a host runs.** A host whose prepared statements outlive a schema change gets PostgreSQL error `0A000: cached plan must not change result type` once for each affected statement on each pooled connection; Npgsql then prepares it again and later calls succeed. That happens when a migration changes the type of a column a statement returns, or adds a column to a table a statement reads with `*`. A request that hits it fails with `500`, and a Worker job retries. Measured with 8 users running purchase requests against one API and one Worker:

| Change applied while the hosts ran | Failed requests |
| --- | --- |
| `AddGatewayExecutionInstanceIndex` reverted and applied again (an index built concurrently) | None |
| A nullable column added to `workflow_instances` | None |
| A nullable column added to `user_tasks`, as `AddUserTaskDueDateAndPriority` did | 8 task-management searches within 5 seconds, one for each pooled connection |
| `user_tasks."NodeName"` widened from `varchar(300)` to `varchar(400)` | 80 of 695 purchase requests within about 10 seconds |

Without preparation none of these fails. For a migration that adds or changes columns, stop API and Worker replicas while you apply it, as [database migrations](#database-migrations) describes, or restart them right after it; to keep replicas serving through such a migration instead, run them with `Max Auto Prepare=0` until it is applied.

### Search limits

The count and page statements of ten list and search routes run under PostgreSQL's `statement_timeout`, set for their own transaction to `WorkflowSearch:TimeoutSeconds` (15 seconds by default): the instance list, inbox, task-management, task-distribution, and node-execution routes, each with its `GET` list and `POST` search. A search that passes the limit is cancelled by PostgreSQL and answered `400` with `{"code":"search_too_broad",...}`, and the API logs a warning that names the route and the limit, never a filter value:

```text
A search on POST /api/node-executions/search passed its limit of 15 seconds and was refused as too broad.
```

Entity Framework Core also logs the cancelled statement as an error, as it does every failed database statement: its SQL text with the parameter values hidden, and the `57014` exception. Count the warning, not those errors, to see how often searches are refused.

Before the limit, such a search ran until the client's 30-second command timeout and returned `500`. Reads that follow a page, such as its variables, are not limited. The limit must stay below the connection string's `Command Timeout`, so that PostgreSQL stops the statement first; the API refuses to start otherwise, and refuses a value outside 1–25.

How to size it. Ordinary reads stay far below it: an inbox selects the actor's own and pool tasks through indexes, and searches narrowed to an instance or a business key read only those rows. Searches over a deployment's whole history are what reach it, for example a node-execution search over a month of visits on a database of a million completed instances. Raise it when such searches matter more than the database time they cost, and expect a busy database to refuse searches that an idle one finishes. Frequent warnings mean users search wider than the data allows; give them narrower filters, or look at the [capacity planning](#capacity-planning) figures before raising the limit.

**Wide variable searches and `work_mem`.** A search filtered by an instance variable reads every match through the variable index. With PostgreSQL's default `work_mem` of 4 MB the bitmap of a large match becomes lossy, and PostgreSQL checks millions of rows again: on a database of a million completed instances, a count of 334,697 instances with an amount of 20,000 or more read 7.3 million rows again and took 3.4 seconds, 35.7 seconds with nothing cached. With `work_mem = 64MB` it took 1.8 seconds. Raise `work_mem` for Flowbit's role or database if users run such searches, and allow for it per sorting or hashing step of each concurrent statement when you size PostgreSQL's memory.

### Selected-claim audit

`WorkflowAudit:AllowedClaims` is an opt-in list of JWT claim names. Its default `[]` records no claim snapshots. For example, configure `WorkflowAudit__AllowedClaims__0=depId` to retain the selected claim; this does not make `depId` available to workflow expressions. `WorkflowContext:AllowedClaims` controls expression access separately. Configure API and Worker consistently and restart the hosts when changing this configuration.

Configured names are trimmed and deduplicated case-insensitively; output keys retain the selected spelling. Whole claim names are matched case-insensitively, with support for known JWT/.NET inbound mappings, not arbitrary URI suffixes. Each matching claim contributes a string value in original order, including duplicates; choosing one name does not capture every token claim.

The runtime records selected claims as JSON objects of string arrays in `instance_history` and as independent starting/completing snapshots in `node_executions`. Repeated values are retained. The snapshot belongs to the authenticated caller, including when acting through delegation; `actingFor` identifies the represented owner separately. System-only activity has no JWT snapshot. Durable work carries its captured causal snapshot across Worker execution and retries. Configuration changes affect new captures and do not rewrite existing snapshots.

Select claims with their read audience in mind: instance history is available through the authenticated instance-detail route, while node detail uses node-activity authorization. The allowlist must not include credentials, bearer tokens, or claims whose disclosure is inappropriate for those readers. Snapshots are audit data, not a new source of authorization or workflow expressions.

Apply the additive claim-audit migration before upgrading writers, then deploy matching API, Worker, and UI versions together. Existing rows and older queued jobs remain without a snapshot; there is no historical backfill. Avoid mixed old/new writers when complete claim-event coverage is required. Verify a controlled claim/unclaim and a durable action before enabling capture for general use. `null` means not recorded, and `{}` means capture was enabled but no selected name was present.

Workflow-history retention deletes a row's actor claims with that history row; node-activity retention independently deletes visit snapshots. Database backups include captured claims. Existing retention protections and reactivation restrictions still apply; see [retention and backup](#retention-and-backup).

## AI authoring and local OCR

The API build exports and ships the portable [authoring package](ai-authoring.md).
At startup the API loads it once and verifies its manifest and resource hashes against the
current model. It also builds the assistant's documentation view from it: six guides plus
the canonical examples. Keep the published `authoring` directory with the API binaries; a
missing or incompatible package, or one without these guides, fails startup. Export
requires the repository's documentation and example catalog at build time; deployed
generation uses only the packaged files. No database migration or persistent
conversation store is introduced.

| API setting (`__` separates environment keys) | Default | Purpose |
| --- | --- | --- |
| `WorkflowAi:Enabled` | `true` | Enable model discovery and generation. When `false`, the assistant offers no models even if some are configured. |
| `WorkflowAi:MaxInputCharacters` | `200000` | Bound on the message plus attached document pages. |
| `WorkflowAi:MaxWorkflowCharacters` | `2097152` | Bound on the editor workflow and the proposal. |
| `WorkflowAi:RunTimeoutSeconds` | `1800` | One deadline for the whole run, follow-ups included (1–3600 seconds). There is no separate model-call timeout. Continue starts another run with fresh limits. |
| `WorkflowAi:MaxProviderCalls` | `40` | Model requests per run (1–100); the next request is refused before it is sent and the run pauses. |
| `WorkflowAi:MaxModelOutputTokens` | `32768` | `max_completion_tokens` per model call. A response that reaches it pauses the run. |
| `WorkflowAi:MaxNudges` | `2` | Times the API sends validation errors back to the model before a turn ends as `invalid` (0–5). |
| `WorkflowAi:MaxConcurrentRequests` | `4` | Process-local concurrent runs; more return `authoring_busy` (429). |
| `WorkflowAiDocuments:MaxBytes` / `MaxPages` / `MaxCharacters` | `20971520` / `100` / `200000` | PDF limits; excess input is rejected. |
| `WorkflowAiDocuments:TimeoutSeconds` / `ProcessTimeoutSeconds` | `300` / `45` | Total extraction and individual raster/OCR process deadlines. |
| `WorkflowAiDocuments:MaxRasterDimension` / `MaxConcurrentExtractions` | `4096` / `2` | Maximum raster dimension in pixels and process-local extraction concurrency. |
| `WorkflowAiDocuments:PdfToPpmPath` / `TesseractPath` | `pdftoppm` / `tesseract` | Executable paths; arguments are passed without a shell. |

**How the engine calls the provider.** Requests use OpenAI-compatible chat completions with native tool calls, through the
OpenAI .NET SDK under Microsoft Agent Framework:

- The SDK retry policy is zero, redirects are disabled, and the network timeout equals the run deadline.
- Nothing is retried. A throttled, failed, truncated, or refused call pauses the run with its code, and Continue resumes it.
- Single GLM calls with long reasoning can take several minutes. Configure reverse proxies between the UI and API to pass
  streamed responses without buffering and to keep idle connections open for at least the progress interval (60 seconds),
  with a total allowance of the run deadline plus overhead.
- The dedicated UI authoring HTTP client and stream reader allow 61 minutes, covering the maximum one-hour run; ordinary UI
  API requests retain their six-minute timeout.
- Both turn endpoints accept at most 12 MiB, because a turn carries the conversation state. Each NDJSON frame is at most 8 MiB.

**Conversation state.** It lives only in the open Blazor Server circuit and is sent back with each turn as untrusted,
compressed state:

- Any API replica can resume it; UI restart, circuit loss, close/reset, navigation, or identity/model changes discard it.
- The state is bound to the configured model's id, provider model name, endpoint and reasoning effort, not to its key.
  Changing one of them on the AI models page makes open conversations return `checkpoint_configuration_changed` (409), and
  users start a new conversation. Deleting the model makes the next turn return `unsupported_model` (400). Replacing only
  the key keeps open conversations.
- It contains the conversation, the documentation the model read, and the workflow with credential placeholders. It never
  contains credential values or the provider key, but do not log turn bodies or stream frames.

### AI model catalog

The models the assistant can use are runtime data, not host configuration. Settings administrators (`Settings.RequiredRole`)
add, edit and delete them on the UI's **AI models** page or through the [AI models API](api-guide.md#ai-models). Changes
apply to the next turn without a restart.

- **Storage.** All models are one JSON array in the engine setting `AiAuthoring.Models` (namespace `AiAuthoring`, key
  `Models`). Each entry holds an id, name, base URL, provider model name, optional reasoning effort, the API key, a revision
  and timestamps. A missing row means no models. The generic engine-settings API and page neither list nor change this row.
- **Keys at rest.** Keys are stored as plain text in that row, like other settings values, and are write-only through the
  application: no API, page or log returns them. Anyone who can read `flowbit.engine_settings` or its backups can read the
  keys, so restrict database and backup access. Rotate a key by entering a new one on the AI models page. Encryption at rest
  is not provided.
- **Who controls them.** Settings administrators choose where authoring requests and their content are sent and which
  provider account pays. Every user with `Workflow.RequiredRole` can use every configured model. Grant
  `Settings.RequiredRole` accordingly.
- **Endpoints.** A model's base URL must use HTTPS, except plain HTTP on a loopback address, and must not contain user
  information, a query, a fragment or a `chat/completions` suffix. The API checks the endpoint again before every run. Inside
  a container `localhost` is the container itself, so a model server on the Docker host needs an HTTPS address that the API
  container can reach.
- **Compatibility.** Requests use OpenAI-compatible chat completions with native tool calls and `max_completion_tokens`,
  plus `reasoning_effort` only when the model sets one. Only GLM-5.3-Flash on OpenCode Zen (`https://opencode.ai/zen/v1/`,
  reasoning `high`) has been verified with the agent's tool calls; OpenCode Go uses `https://opencode.ai/zen/go/v1/`.
  Verify any other provider with an authorized account before relying on it.
- **Key length.** A key needs 16 to 4,096 characters. The API matches the key as text to keep it out of conversation state,
  workflows and replies, so a short value would also match ordinary text. For a keyless local server, enter a unique
  placeholder of at least 16 characters.
- **Invalid stored list.** Only the AI models service writes the row. If it is edited directly in the database and no longer
  parses, the assistant returns `provider_configuration` (503) and the AI models API returns 409. Restore the row from a
  backup, or delete it and add the models again:

  ```sql
  DELETE FROM flowbit.engine_settings WHERE "Namespace" = 'AiAuthoring' AND "Key" = 'Models';
  ```

### Upgrading to administrator-managed AI models

Users no longer enter a provider key in the assistant:

- **No models after the upgrade.** The assistant offers only models configured on the AI models page and, until a settings
  administrator adds one, says that no AI models are available. To keep the previous behavior, add GLM-5.3-Flash with the
  endpoint `https://opencode.ai/zen/v1/` (or the Go endpoint), reasoning `high`, and an organization key.
- **Relocated settings.** `WorkflowAi:OpenCodeBaseUrl`, `WorkflowAi:OpenCodeModels` and `WorkflowAi:OpenCodeReasoningEfforts`
  are ignored with a startup warning. Remove them from configuration.
- **API changes.** `GET /api/workflows/ai/models` replaces `GET /api/workflows/ai/providers`. A turn's `modelId` is a
  configured model id and `providerId` is ignored. A turn with an `X-Flowbit-AI-Key` header returns
  `400 api_key_not_accepted`. Conversations open during the upgrade return `409 checkpoint_configuration_changed`.
- **Rollout.** Deploy the API and UI together. No database migration is needed: the model list uses the existing
  `engine_settings` table.

### Upgrading from the command-loop engine

The assistant's former engine has been replaced:

- **Removed:** the `current` and `optimized` execution variants, typed draft edits, requirements review, and parallel
  analysis.
- **Settings that stop AI requests:** `WorkflowAi:ExecutionVariant` (any value) and `WorkflowAi:RequirementsReviewEnabled=true`
  now make AI requests fail with `provider_configuration` (503) until the setting is removed, so a deployment never silently
  loses an engine or a review it relied on.
- **Settings that are ignored:** the other removed settings are ignored with a startup warning — `MaxContextCharacters`,
  `MaxOutputBytes`, `MaxHistoryMessages`, `MaxRepairAttempts`, `RequestTimeoutSeconds`, `MaxRunOutputTokens`,
  `MaxTransportRetries`, `MaxTruncationRecoveries`, `MaxOperationsPerBatch`, `InitialOutputTokens`, `ContextTokens`,
  `RetryBaseDelayMilliseconds`, `MaxParallelAnalysisCalls`, `MaxConcurrentProviderCalls` and `ModelProfiles`.
- **Old clients:** checkpoints and text history from older UIs are refused (`409 checkpoint_configuration_changed`,
  `400 history_unsupported`). Upgrade and restart API and UI together.

No database migration is needed.

**New dependencies.** The API, Worker and evaluation tool carry `Microsoft.Agents.AI` 1.23.0, `Microsoft.Agents.AI.OpenAI`
1.23.0, `Microsoft.Extensions.AI` 10.10, `OpenAI` 2.14.0, and `System.ClientModel` 1.15.0. `Flowbit.Service` references
`Microsoft.Extensions.DependencyInjection.Abstractions` and `Microsoft.Extensions.Logging.Abstractions` 10.0.12, which these
packages require.

**Telemetry.** The `Flowbit.Ai.Authoring` meter exposes:

- `flowbit.ai.provider.calls`, `flowbit.ai.provider.seconds` and `flowbit.ai.run.seconds`;
- `flowbit.ai.tool.calls`, tagged with the tool name and success;
- `flowbit.ai.nudges`.

The same-name `ActivitySource` emits run, provider-attempt, workflow-check and proposal-validation spans. Attach your
existing .NET diagnostics/OpenTelemetry listener to collect them; Flowbit adds no exporter. Tags contain outcomes, codes,
counts and durations, never prompts, outputs, source text, workflow contents, file paths or raw exceptions. Run responses
report model calls, input, cached and output tokens, follow-ups, and whether usage was missing from a response. These are
operational figures, not provider billing totals.

**Headers and privacy.** The provider client sends `Flowbit/1.0` as its user-agent and the conversation id as
`x-opencode-session` to every configured endpoint; the id is random and identifies only the conversation. For each run the
API reads the selected model's key from the model list and sends it only to that model's endpoint; application HTTP-client
header logging is redacted. Do not enable proxy/APM request-body or sensitive-header capture for these routes or for
`/api/ai-models`, whose create and update requests carry keys. The application stores provider keys only in the
`AiAuthoring.Models` engine setting and does not persist conversations. Selected workflow credential fields are masked in
everything the model receives, and their values are restored only in the final proposal. Review each provider's data
handling before sending requirements or PDFs. The hosted UI uses per-login sessions in OpenIdConnect mode and retains the
shared test identity only in DevelopmentToken mode. Conversations remain panel-local and are cleared on close, reset,
disposal, and identity replacement. Routine access-token refresh does not replace the actor or clear the conversation;
session or actor/role changes do. Authentication failures do not replay AI streams.

The API container installs Poppler, Tesseract, and English/Arabic language data.
Text extraction uses PdfPig locally. OCR uses bounded raster sizes, process
timeouts, two concurrent extractions by default, and a private temporary folder
removed on completion, failure, or cancellation. PdfPig's synchronous parsing observes cancellation between
parser calls; native raster/OCR processes are killed on cancellation or deadline.
Allow sufficient ephemeral disk
and restrict container memory/CPU at the deployment boundary. Configure reverse
proxy request limits to permit the PDF allowance plus multipart overhead, or
document any lower deployment limit. An unavailable OCR executable returns a
clear error; text-only extraction remains available. Handwriting and embedded
diagrams are not reliably interpreted.

For Windows development, install a Windows Poppler distribution and Tesseract
with both `eng.traineddata` and `ara.traineddata` in its `tessdata` folder. Add both
executables to PATH or set explicit paths. From the repository root, adapt these
PowerShell paths to your installation:

```powershell
$env:WorkflowAiDocuments__PdfToPpmPath = 'C:\tools\poppler\Library\bin\pdftoppm.exe'
$env:WorkflowAiDocuments__TesseractPath = 'C:\Program Files\Tesseract-OCR\tesseract.exe'
& $env:WorkflowAiDocuments__PdfToPpmPath -v
& $env:WorkflowAiDocuments__TesseractPath --list-langs
dotnet run --project Flowbit/src/Flowbit.Api
```

On Ubuntu (outside the supplied container), install the native dependencies and
check the same programs before starting the API. Bash:

```bash
sudo apt-get update
sudo apt-get install -y poppler-utils tesseract-ocr tesseract-ocr-eng tesseract-ocr-ara
export WorkflowAiDocuments__PdfToPpmPath=/usr/bin/pdftoppm
export WorkflowAiDocuments__TesseractPath=/usr/bin/tesseract
"$WorkflowAiDocuments__PdfToPpmPath" -v
"$WorkflowAiDocuments__TesseractPath" --list-langs
dotnet run --project Flowbit/src/Flowbit.Api
```

The package's provider-neutral rules are independent of live provider availability.
Automated tests use a local provider server and do not require billed requests.
A successful test-server run does not establish live OpenCode compatibility;
perform and record that check using an authorized account before making that claim.

The separate [native document verification](../Flowbit/tests/Flowbit.DocumentTests/README.md)
checks the container's real English/Arabic OCR and mixed-page extraction using synthetic PDFs.

## Authentication boundaries

### User-facing API

`Authentication:Mode=OpenIdConnect` validates JWT access tokens using the trusted provider's discovery/JWKS, expected API audience, and lifetime. Bearer access additionally requires the configured API scope. Roles and the canonical actor claim feed existing runtime authorization; allowlisted custom claims may be used in workflow expressions. Configure [OIDC registration, PKCE, and claim mappings](openid-connect.md) before starting deployed hosts.

`Authentication:Mode=Local` supports database-backed username/password login and external HS256 tokens. Apply `AddLocalIdentity` before switching all API/UI hosts; configure an explicit API-only signing key and bootstrap credentials for an empty directory. The default actor claim is exact-case `Username`. External tokens need no directory account, so deactivation blocks local login/renewal but does not revoke signed access tokens. Use HTTPS and the same protected UI key-ring/host/proxy boundary as OIDC. Bootstrap never resets existing accounts. See [Local operations and limits](local-authentication.md#sessions-and-operational-limits).

In OpenIdConnect mode there is **no API token-issuance endpoint**. The API never redirects callers to the provider or accepts an ID token for API access. The UI signs users in with confidential authorization code and PKCE by default; an explicit `UsePkce=false` option supports a configured confidential compatibility client. Tokens are stored server-side. In OIDC and Local modes, the authenticated UI [`/_info` diagnostic endpoint](openid-connect.md#view-your-current-access-token) explicitly returns the current access token to its owner; refresh and ID tokens are not exposed. Preserve its `no-store` response policy at proxies and exclude its body from response logging.

OIDC sessions are isolated per login, protected in memory, and bounded by an absolute lifetime. Only one UI instance is supported; restarts sign users out. The browser receives an HttpOnly session identifier cookie. Preserve a protected Data Protection key ring outside Development; configure Windows DPAPI or the required Linux certificate. Shared keys alone do not provide distributed sessions. API and Worker replicas remain supported.

`Authentication:Mode=DevelopmentToken` retains the process-wide `TokenState` and `/token` HMAC-SHA256 generator for trusted local testing, using matching API/UI `Jwt:*` settings. It is accepted only in Development; `/token` is unavailable in OIDC and Local modes. The production API never implicitly trusts the development signing key. Deployments that previously ran test-token authentication outside Development must configure OIDC or migrate to Local with its own explicit key before upgrading.

The [Keycloak walkthrough](openid-connect.md#local-keycloak-walkthrough) explicitly selects OpenIdConnect with the public local development client secret and loopback HTTP metadata exception, without changing the selected mode in `appsettings.Development.json`. Run both hosts with their HTTPS launch profiles. The local provider emits `Username` plus [standard profile and email claims](openid-connect.md#profile-and-email-claims) alongside flat roles; the UI requests the corresponding scopes. The ordinary Docker Compose stack and test-token tutorial explicitly override the mode to DevelopmentToken. These local settings are not production provider configuration.

Before switching providers or mode, compare `GET /api/auth/context` for existing users and preserve stored actor values. All modes default to `Username`, then the .NET name-claim URI, then `sub`/mapped `NameIdentifier`; explicit identity overrides remain strict. When upgrading from `flowbit_user`, update the provider mapper first, restart the upgraded API/UI together, and require fresh sign-in/reissued external tokens. An old token without `Username` can otherwise select its provider-generated `sub` as a different actor. No database migration changes assignments or old history. See the [in-place Keycloak update](openid-connect.md#update-an-existing-keycloak-identity-mapper). Machine integration credentials below retain their existing contracts.

All administrative-action catalog, candidate, batch/audit, and direct instance endpoints require a nonblank authenticated actor and `Workflow.RequiredRole`. This engine setting accepts comma-separated roles matched case-insensitively; missing/blank defaults to `admin`, and custom roles replace the default. The HTTP and service/engine entry points share the policy. An administrator override does not relax ordinary task, inbox, claim, assignment, delegation, or multi-instance interrupt authorization. See [administrative HTTP contracts](api-guide.md#instance-administrative-actions).

Queued administrative actions recheck the current role setting per item against the saved preparer roles during preparation and confirmer roles during execution. Unauthorized preparation becomes `ineligible`; unauthorized execution becomes `skipped` with `authentication_changed`. The Worker uses these stored snapshots and does not query an identity provider for live user-role revocation. Setting changes apply to later checks; they do not undo an already authorized transaction, committed successes, or already-committed asynchronous continuations.

### Machine integrations

- Message-start/catch endpoints authenticate node-configured client ID/secret plus required headers, independently of bearer JWTs. Keep their secrets in `config.*`, outside immutable workflow JSON.
- Task-distribution endpoints use workflow-family `X-Client-Id` / `X-Client-Secret` credentials.
- Shared-variable catalog/current-value routes accept either JWTs or managed scoped API clients. Client write scope only permits the value-write surface. Contract/lifecycle/history administration and client creation/rotation/revocation remain JWT-administrator operations. Supplying both credential modes is rejected.
- Signal broadcast routes accept a JWT with a role from `Signals.RequiredRole` or the same managed API clients with the `signals.throw` or `signals.read` scope. A client throws, reads, cancels, and retries only its own broadcasts and never receives the engine's delivery descriptions; the subscription summary is JWT-only. Supplying both credential modes is rejected. The clients keep their shared-variable names, so name and describe each client by what it may do, and give a signal-throwing integration only the scopes it needs. Either signal scope also lets a client read the [signal catalog](api-guide.md#signal-catalog), and a catalog entry with `allowClients` off refuses every client's throws and retries of its name.
- Worker health and metrics endpoints have no built-in authentication. Bind them to a controlled interface or protect them at the network/proxy boundary.

See the [API reference](api-guide.md) for endpoint-specific authorization and error contracts; `AllowAnonymous` on a machine endpoint does not mean its configured credential check is skipped.

## Build and publish

Run from the repository root with the .NET 10 SDK. The commands are identical in PowerShell and Bash and produce framework-dependent binaries; the destination host needs the matching .NET 10 ASP.NET Core runtime. Use a release-specific output directory in your deployment pipeline.

```text
dotnet publish Flowbit/src/Flowbit.Api/Flowbit.Api.csproj -c Release -o artifacts/publish/api
dotnet publish Flowbit/src/Flowbit.Worker/Flowbit.Worker.csproj -c Release -o artifacts/publish/worker
dotnet publish Flowbit/src/Flowbit.Ui/Flowbit.Ui.csproj -c Release -o artifacts/publish/ui
```

The UI publish is optional. Publish does not configure authentication, apply database migrations, install a Windows service/systemd unit, or start a Worker. Configure your process supervisor to restart failed hosts and allow Worker shutdown draining.

After the database migration and [upgrade checks](#upgrade-and-compatibility-rules), run each component from **its own publish directory** so appsettings and static assets resolve correctly. Set required secrets through the host's environment before launch.

PowerShell, API process:

```powershell
$env:DOTNET_ENVIRONMENT = 'Production'
$env:ASPNETCORE_URLS = 'http://127.0.0.1:5017'
$env:Authentication__Mode = 'OpenIdConnect'
# Database and trusted authority/audience are supplied by the deployment environment.
foreach ($flowbitKey in @('ConnectionStrings__Flowbit', 'Authentication__Oidc__Authority', 'Authentication__Oidc__Audience')) {
    if (-not [Environment]::GetEnvironmentVariable($flowbitKey)) {
        throw "Required deployment environment variable is missing: $flowbitKey"
    }
}
Set-Location artifacts/publish/api
dotnet Flowbit.Api.dll
```

Bash, API process:

```bash
export DOTNET_ENVIRONMENT=Production
export ASPNETCORE_URLS=http://127.0.0.1:5017
export Authentication__Mode=OpenIdConnect
# Database and trusted authority/audience are supplied by the deployment environment.
: "${ConnectionStrings__Flowbit:?Set the intended database connection}"
: "${Authentication__Oidc__Authority:?Set the trusted HTTPS authority}"
: "${Authentication__Oidc__Audience:?Set the API audience}"
cd artifacts/publish/api
dotnet Flowbit.Api.dll
```

Use a separate process rooted at the Worker publish directory with `dotnet Flowbit.Worker.dll`, and optionally one at the UI publish directory with `dotnet Flowbit.Ui.dll`. Assign distinct listener ports. Configure the UI's client secret, API origin, protected key ring, and provider callback URLs using the [OIDC deployment contract](openid-connect.md). These listener examples assume HTTPS is handled by the chosen hosting configuration and explicit trusted-proxy settings.

## Database migrations

**Apply reviewed migrations before starting upgraded API/Worker replicas.** Only Development API startup automatically migrates. Production API startup reads persisted settings, so an unmigrated database cannot be treated as an empty ready service. Worker startup does not apply migrations: while migrations included in its build are pending, the Worker logs them, reports not ready, and runs no durable work, timer-start reconciliation, or retention cleanup.

Use a migration identity with DDL permission for the `flowbit` schema and a separate runtime identity with the permissions required by runtime queries, sequences, triggers, and functions. Provision database connectivity before migration; migrations do not provision your database host, backups, or service credentials.

`HashInstanceVariableStringIndex` replaces the case-insensitive string index on `instance_variable_current_values`, which made any write of a string variable longer than about 2.7 KB fail. It builds the new index, then drops the old one, in one transaction that blocks writes to that table while the index builds, so apply it with API and Worker replicas stopped, as for other migrations. Rolling it back fails while any stored string is too long for the old index.

For instance diagram history, stop every Worker before applying `AddInstanceNodeActivityCoverage` and `ClassifyInstanceNodeActivityCoverage`, then restart only upgraded Workers. An older Worker can prune node activity without its new permanent marker; mixed Worker versions are unsupported. Apply both migrations before the upgraded API, and upgrade the API before the UI. Existing API binaries can continue inserting instances during these migrations: the database default records new instances as covered from creation. Finish classification before exposing the new summary route.

The first migration adds the coverage flag conservatively as `false` for existing rows and switches its insert default to `true`. The second classifies existing instances from surviving unseeded plain/message/timer start visits, excluding any instance with `HistoryPrunedAt`. It commits windows of at most 1,000 instance IDs outside a surrounding transaction, captures an upper ID bound, and safely repeats after interruption. Do not wrap this migration's generated SQL in an external transaction. Measure its execution time and database load on a production-sized restored copy before rollout. The local automated test exercises 2,009 instances across three batches; it is not a production capacity measurement.

Legacy instances without sufficient surviving evidence retain unknown coverage. Seeded visits and actual node-activity pruning produce partial coverage. Other-category pruning alone does not lower coverage for instances recorded from creation. Retention never removes the coverage columns; a downgrade that would erase a non-null `NodeActivityPrunedAt` is rejected. Prefer rolling back application binaries while retaining the additive schema, and keep old Workers stopped to preserve the marker contract. See the [coverage columns](database-schema.md#workflow_instances) and [diagram scope](ui-guide.md#read-the-instance-diagram).

The repository's EF Core packages are **10.0.9**. These commands pin `dotnet-ef` to that version in an OS-temporary directory and use the Infrastructure project's `DesignTimeAppDbContextFactory`. Run them from the repository root, independently of the publish-directory examples above. The factory reads `ConnectionStrings__Flowbit` directly; it does not load your API appsettings file.

<a id="automatic-multi-instance-foundation"></a>

### Automatic multi-instance activities

Multi-instance REST service tasks, script tasks, and call activities run one item
per collection element on Workers; see
[BPMN semantics](bpmn-support.md#multi-instance-service-script-and-call-activities)
and the [node reference](node-reference.md#automatic-multi-instance-properties). Once
the migrations below are applied and every replica runs this release, every host
saves, publishes, and runs them; there is no separate feature switch. Publishing a
definition with a body needs `WorkflowDurableProcessing:PublicationEnabled`, like any
other durable definition, and every body needs a running Worker, even for an empty
collection. Each JavaScript item stores its own copy of every `config.*` and
`setting.*` value within its 1 MiB staged-input limit.

**Rollout.** Mixed versions are unsupported: an earlier API or Worker does not
understand the new job kinds, waits, items, and invocations. This order was rehearsed
on 2026-11-14 with every host in the `Staging` environment and
[Local authentication](local-authentication.md), starting from the previous release
running against a restored copy of the synthetic database described under
**Measured cost** below.

1. Stop every API and Worker replica, and every other client of the database. A
   Worker that is killed rather than stopped leaves its leases to expire, and the next
   Worker runs those jobs again.
2. Back up the database. Taken after the stop, the backup is the exact state the
   migrations start from; `pg_dump -Fc` of the 2 GB copy took 8 seconds.
3. Apply the migrations listed below with `database update` from this release's
   build, using the pinned `dotnet-ef` shown in
   [Apply to the intended database](#apply-to-the-intended-database). On the copy, all
   six took 7 seconds.
4. Deploy the API, Worker, and UI of this release together, with the editor assets.
   Refresh open authoring tabs so an earlier editor cannot drop the new fields.
5. Start the replicas. The Worker's `/health/ready` returns `Healthy` once it can lease
   jobs. The API has no health route, so check it with an authenticated request such
   as `GET /api/auth/context`, and confirm with
   [`GET /api/jobs`](api-guide.md#get-apijobs) or the Worker's `/metrics` that jobs
   complete.
6. With `WorkflowDurableProcessing:PublicationEnabled=true` on the API, publish
   definitions with automatic bodies. Start with a small collection and watch the
   body's progress on instance detail before relying on large batches.

A body's jobs wait behind due work already queued. A Worker leases the
highest-priority, oldest due job of each instance and takes instances in the same
order, so a body started on a database with a large backlog of due jobs waits until
the older ones drain. On the rehearsal copy, which still held 239,535 due jobs from
the previous release, a body started after the upgrade had not begun after 90
seconds, while the Worker completed about 0.75 jobs a second. Once the bulk-loaded
instances were cancelled through the API, it ran at once. Drain or cancel such a
backlog before relying on new bodies. After that, the multi-instance examples 08 to
12 and the [multi-instance call](../examples/call-activities/README.md#multi-instance-call)
gave the results their READMEs describe. Human multi-instance executions, calls, jobs
waiting to retry, and incidents left by the previous release continued on the new
binaries.

**Rollback.** Earlier binaries start against the migrated schema: the Worker logs that
the database has migrations its build does not contain, then runs. They are safe only
when no automatic body is open, no published version contains one, and no automatic
job is unfinished. The rehearsal started the previous release, which predates the
multi-instance foundation, while bodies were open. It damaged them and reported only
one of the problems:

- The earlier Worker leased each `multiInstanceItem` job, found that the job no longer
  owned its token's wait, and completed it as stale without running it. The items
  stayed active with no job, so their bodies could not finish, even after returning
  to this release, and no incident was opened.
- It settled a call item's child result as failed (`call_output_invalid`, because an
  item's local output is not a process variable) without telling the body.
- It opened a `job_invariant_violation` incident on a body's queued `asyncBefore`
  entry job.
- The earlier API read service, script, and call nodes without `multiInstance`. It
  started new instances of a published body definition as one ordinary activity,
  which failed, and it imported and published a body definition without its
  `multiInstance`, which stays lost.

Before reverting, on this release:

1. Stop new bodies. Unpublish every published version that contains one (the second
   query below). A family's default version cannot be unpublished, so first publish a
   version without a body and set it as the default.
2. Let open bodies finish, or cancel their instances (the first query). Cancelling
   settles the body, and a call body's children are cancelled through `callCancel`
   jobs.
3. When all three queries return no rows, stop the replicas and start the earlier
   binaries.

```sql
-- Open automatic bodies
SELECT "InstanceId", "NodeId", "ActivityKind"
FROM flowbit.multi_instance_executions
WHERE "ActivityKind" <> 'userTask' AND "Status" = 'active';

-- Published versions that contain an automatic body
SELECT d."Id", d."WorkflowKey", d."Version", d."IsDefault", n->>'name' AS node_name
FROM flowbit.workflow_definitions AS d
CROSS JOIN LATERAL jsonb_array_elements(d."Definition"->'flowNodes') AS n
WHERE d."IsPublished"
  AND n->>'type' IN ('serviceTask', 'scriptTask', 'callActivity')
  AND jsonb_typeof(n->'multiInstance') = 'object';

-- Unfinished automatic jobs, including a call item's messages
SELECT "Id", "InstanceId", "Kind", "Status"
FROM flowbit.workflow_jobs
WHERE "Status" NOT IN ('completed', 'cancelled')
  AND ("Kind" LIKE 'multiInstance%'
       OR "AutomaticMultiInstanceItemId" IS NOT NULL
       OR "CallInvocationId" IN (SELECT "Id" FROM flowbit.call_activity_executions
                                 WHERE "AutomaticMultiInstanceItemId" IS NOT NULL));
```

After these steps, the earlier API and Worker ran a call activity example and new
instances end to end against the migrated database, logging only the migration
warning. Keep the additive schema and its evidence: do not run the down migrations as
a recovery step.

If earlier binaries have already run while a body was open, return to this release.
Retrying a `job_invariant_violation` incident on a body's entry job runs the body
normally. Cancel the instance of any body that no longer progresses, of a call body
whose item the earlier Worker failed, and of an instance an earlier API started from
a body definition, whose job fails again on this release with `job_conflict`. Import
again any body definition an earlier API saved.

**Monitoring.** Watch two kinds of incident. An item incident is on a
`multiInstanceItem` job, which Operations labels **Automatic item #N**, or on a call
item's `callStart` or its child's `callResume`; while it is open the body admits no
further items. A body control incident is on the body's
`multiInstanceDispatch` or `multiInstanceComplete` job: `job_capacity_exceeded` or
`call_capacity_exceeded` when admission cannot proceed with nothing in flight, and
`output_version_conflict` when the published result changed concurrently. Instance
detail reports it as **Needs attention** with `controlIncidentId`, even when every
item has completed. A call body's entry failures wait on its `multiInstanceStart`
job; a service or script body's on its `asyncBefore` job. Filter
[`GET /api/jobs`](api-guide.md#get-apijobs) by these kinds to find queued or stuck
bodies.

A multi-instance call body counts its children against
`WorkflowCallActivities:MaxOpenInvocationsPerRoot` like any other call under the same
root. Reaching that limit holds the body's remaining items pending: its dispatch job
waits and retries with a growing delay of up to a minute, and opens a
`call_capacity_exceeded` incident only when the body has no item of its own in flight
and the delay has reached its maximum; retry it once other calls under the root have
finished. A body can also fill the root by itself, because its window can be larger
than the limit, and its children's own calls are then refused as ordinary calls are,
with a boundary or an incident. Keep `maxConcurrency` times the calls each child holds
open below the limit. The depth limit (`WorkflowCallActivities:MaxDepth`) is checked
once when the body starts, and fails the body before any child exists. A body pins the
target's published default when it starts; that version cannot be unpublished or
deleted until the body settles or is cancelled, and changing the family's default
affects only bodies that start afterwards.

A REST item reads the `config.*` and `setting.*` values its templates and
expressions name when it first runs, and every retry of that item reuses them, as an
ordinary durable service job reuses its snapshot. Rotating a credential therefore
reaches only items that start afterwards: an item that failed with an expired token
keeps failing until an error boundary, an interrupting boundary, or cancellation ends
the body, because items cannot be skipped. The staged values stay in the item row
until the body settles. REST effects are at least once: a request can reach the
receiver again after a lost lease or a Worker restart before its result was saved,
so receivers should deduplicate on a header such as
`Idempotency-Key: flowbit-${sys.jobId}`, which stays the same for every retry of an
item. Once an item's mapped result is saved, recovery never sends its request again.
There is no receiver-specific throttling: a `429` or `Retry-After` response is an
ordinary failed attempt under the node's retry delays, so limit the load on a
receiver with the body's `maxConcurrency` or `Workflow.MultiInstance.MaxConcurrency`.

One instance's automatic items run one database transaction at a time. Each item
stages, saves, and publishes in its own short transaction, and admitting items takes
another. Every one of them locks the instance row. A body's `maxConcurrency` therefore
bounds how many items wait on their external work at once, not how fast one instance
commits them. Different instances run in parallel. In the release-readiness scale run
of 2026-11-14 (one Worker with default settings, PostgreSQL 17 in Docker Desktop on
the same Windows machine with about 0.75 ms per database round trip), a parallel
1,000-item body ran at about 4.3 items per second whether it called REST, NCalc, or
JavaScript. A sequential REST body ran at about 3 items per second and a parallel call
body at about 2.3. A second Worker did not make one instance faster. The engine issued
about 264 statements per item. That figure stayed the same at 250 and 1,000 items and
with two bodies in one instance, and no run opened an incident. Since then, parallel
items that finish together share one pending admission wake instead of each queueing
its own. Rerunning the 1,000-item REST and NCalc bodies on the same machine then gave
4.3 to 5.1 items per second, varying from run to run, with 202 to 218 statements and
about 3.3 instance-row locks per item. Most of each transaction's time is database
round trips, so a database with lower latency raises the per-instance rate.

Every automatic multi-instance size limit (the 1 MiB body snapshot, an item's staged
input and candidate together, its result, and the aggregate) counts the bytes
PostgreSQL prints for the stored JSON, which is what the tables' size checks
measure. That text has a space after each comma and colon and writes numbers in
full, so it can be much larger than compact JSON: an array of zeros takes three
bytes per element, and `1E+300` takes 301. A value over a limit is refused before
it is written.

Apply `20261111144523_AddAutomaticMultiInstanceCore`, then
`20261111144824_ValidateAutomaticMultiInstanceConstraints`, then
`20261111192010_HardenAutomaticMultiInstanceCore`, then
`20261112162436_HashInstanceVariableStringIndex` (described
[above](#database-migrations)), then
`20261113145806_AddMultiInstanceStartJobShape`, then
`20261113145843_ValidateMultiInstanceStartJobShape`; `database update` applies
them in this order. The second migration validates widened constraints outside a
transaction. The third restores the general job index on the body column and adds
the call-pin and invocation item-pair checks; it fails if a database already holds
a nonempty call body without a pin, which no earlier release can create. The fifth
adds the shape check of a call body's `multiInstanceStart` entry job without
scanning `workflow_jobs`, and the sixth validates it outside a transaction. No
earlier release creates `multiInstanceStart` jobs, so validation finds no rows to
refuse. Existing human execution
rows keep activity kind `userTask`; ordinary call activation uniqueness excludes
only rows with an automatic item identity. The additions include body-owned
snapshots, persisted item candidates/results, activation and control-generation
fences, reserved control capacity, and call-item/pin fields.
See the [database schema](database-schema.md#automatic-multi-instance-storage) and the
[concurrency settings](engine-settings.md#automatic-multi-instance-concurrency).

**Measured cost.** These six migrations were measured with every API and Worker
replica stopped, on PostgreSQL 17.5 with default settings and four logical CPUs,
against restored copies of a long-used development database and of a 2 GB synthetic
database built through the previous release's API. The synthetic copy held 296,452
`workflow_jobs` rows (288,802 queued, 800 of them call messages, plus 300 waiting to
retry and 100 in open incidents), 711,960 `node_executions`, 327,890
`execution_tokens`, 316,490 `instance_variable_current_values`, 54,380 `user_tasks`
(33,438 of them items of 16,719 open human multi-instance executions), and 1,800 call
invocations. Applied in one `database update`, the six took 7.7 seconds, of which 2.2
seconds were spent inside statements and most of the rest was `dotnet ef` start-up.
No table was rewritten, and every constraint ended validated. On the synthetic copy,
with the cache warm (the first migration also cold, after a PostgreSQL restart with
the operating-system cache dropped):

| Migration | Time inside statements | Blocks reads and writes on | Blocks writes only on |
| --- | --- | --- | --- |
| `AddAutomaticMultiInstanceCore` | 1.1 s warm and 2.5 s cold, in one transaction of 1.4 s or 2.8 s; its longest statement, an index on `node_executions`, took 0.4 s or 0.6 s | `workflow_jobs`, `node_executions`, `execution_tokens`, `multi_instance_executions`, and `call_activity_executions`, for 1.2 s warm and 2.6 s cold | `workflow_definitions` and `workflow_job_snapshots`, briefly, while their foreign keys are added |
| `ValidateAutomaticMultiInstanceConstraints` | 0.45 s: four checks of 0.08 to 0.15 s, each committed on its own | nothing | nothing |
| `HardenAutomaticMultiInstanceCore` | 0.1 s | `multi_instance_executions` and `call_activity_executions`, briefly | `workflow_jobs`, for 0.1 s |
| `HashInstanceVariableStringIndex` | 0.6 s | `instance_variable_current_values`, briefly, when the old index is dropped | `instance_variable_current_values`, for 0.6 s |
| `AddMultiInstanceStartJobShape` | under 0.01 s | `workflow_jobs`, briefly | nothing |
| `ValidateMultiInstanceStartJobShape` | 0.08 s | nothing | nothing |

Work that existed before the upgrade continues afterwards. On the migrated synthetic
copy, the upgraded API completed the items of a waiting human multi-instance
execution, and the upgraded Worker ran the queued `callStart`, `callResume`, and
`callCancel` messages and queued activity jobs. On a small database prepared the same
way, the upgraded Worker ran jobs that the previous Worker had left waiting to retry,
and an incident retried through the upgraded API.

**Command timeout.** `dotnet ef` runs each statement under Npgsql's default command
timeout of 30 seconds, and that time includes waiting for a lock. Flowbit does not
change it, and `dotnet ef` has no option for it. No statement above took longer than
0.6 s, so on similar hardware a statement would approach the limit only on tables
tens of times larger, or behind a session that still holds a lock: with one open read
transaction on `workflow_jobs`, the first migration waited 30 seconds for its lock,
was cancelled, and rolled back completely. To allow longer statements, add
`Command Timeout=0` (no limit) or a number of seconds to the migration connection
string, for example
`ConnectionStrings__Flowbit="Host=db;Database=flowbit;Username=flowbit_migrator;Command Timeout=0"`;
with it, the same run waited for the lock and finished. A reviewed script applied
with `psql` has no client timeout, but the server's `statement_timeout` and
`lock_timeout` for the migration role still apply. Stop every client of the database
before migrating, not only API and Worker replicas: while a migration statement waits
for an exclusive lock, every later query on that table waits behind it.

**Resume an interrupted migration.** `AddAutomaticMultiInstanceCore`,
`HardenAutomaticMultiInstanceCore`, `HashInstanceVariableStringIndex`, and
`AddMultiInstanceStartJobShape` each run in one transaction, so an interruption rolls
the whole migration back; run `database update` again. The two validation
migrations commit each check on its own and record the migration in
`__EFMigrationsHistory` only after the last one, so an interruption can leave some
checks validated and the migration unrecorded. `dotnet ef` warns that such a
migration would need to be reverted manually; do not revert it. Run
`database update` again: validating a check that is already valid does nothing, and
the rerun validates the rest and records the migration. Both validation migrations
were interrupted this way, one by ending its server session and one by stopping
`dotnet ef`, and a rerun finished each. When `dotnet ef` itself stops, PostgreSQL
keeps running the statement it had sent: in the test, that session went on waiting
for its lock, then validated the check without recording the migration. Before
rerunning, look for such a session and wait for it to end, or cancel it with
`pg_cancel_backend(pid)`; otherwise the rerun waits behind it, within the same
30-second limit.

```sql
SELECT pid, state, wait_event_type, query
FROM pg_stat_activity
WHERE query LIKE '%VALIDATE CONSTRAINT%' AND pid <> pg_backend_pid();

SELECT conrelid::regclass AS table_name, conname, convalidated
FROM pg_constraint
WHERE conname IN ('CK_workflow_jobs_automatic_control_shape',
                  'CK_workflow_jobs_automatic_item_shape',
                  'CK_node_executions_execution_kind',
                  'CK_node_executions_multi_instance_shape',
                  'CK_workflow_jobs_multi_instance_start_shape');
```

Completed-job retention keeps snapshots referenced by bodies. Item results live
on their item rows and survive job and node-activity pruning. A body's staged item
inputs and candidates are cleared when it settles, and workflow-history retention
empties a settled body's input snapshot when it prunes the finished instance, so
item detail then shows no copied element. Publication recovery
preserves automatic candidates and input snapshots; ordinary job recovery keeps
its existing behavior. Only retrying an `output_version_conflict` explicitly
accepts the saved candidate against current output versions and can replace a
more recent value without repeating the activity. Retrying other incidents keeps
the original version fences, so a subsequent output conflict still requires
explicit recovery. This applies to item and aggregate publication, including a
call item's `callResume`. A body's `asyncAfter` continuation runs after the body
has settled and retries as an ordinary job. Catalog lifecycle, access, and
contract checks still apply. Automatic progress reports the current
dispatch/completion job's open incident separately from item counts; a completed
set of items can still need aggregate-publication recovery. While an item's own
job (or a call item's `callStart`) has an open incident, that item counts as
needing attention and the body admits no further items; retrying the incident
resumes admission.

Items cannot be skipped. An item that fails on every attempt, such as one the
receiving API always rejects or one that staged a credential that has since expired,
keeps a body without an applicable error boundary waiting until its instance is
cancelled or an interrupting timer or conditional boundary fires. Cancelling the
instance settles the body at once, discards late HTTP and child results, and stops
call children through `callCancel` jobs; it does not undo remote effects or
committed shared writes. Recommend a catch-all error boundary or an interrupting
deadline on batches that must finish.

### Instance diagram history deployment checks

UI-14 feature acceptance is complete. The following deployment checks remain
outstanding; the [implementation validation record](enhancements/ui-14-instance-diagram-history.md#implementation-validation-record--2026-11-10)
records the automated and browser coverage already completed.

- [ ] Before upgrading a large existing database, measure coverage migration
  duration and database load on a production-sized restored copy, and use the
  result to plan the upgrade window.
- [ ] In a staging environment with authentically aged, retention-eligible node
  activity, let the upgraded Worker perform cleanup and verify that refreshing
  the instance diagram updates retained history counts and the partial-coverage
  notice. Keep screenshot and console evidence. Neither fresh-stack browser
  suite currently covers this walkthrough.

### Generate and review a migration script

This generates SQL without applying it to the target database. Supply an explicit intended connection in the environment rather than relying on the factory's development fallback. Reuse the tool directory on subsequent runs; install the tool only when absent.

PowerShell:

```powershell
if (-not $env:ConnectionStrings__Flowbit) {
    throw 'Set ConnectionStrings__Flowbit explicitly before using EF tooling.'
}
$flowbitEfTools = Join-Path ([System.IO.Path]::GetTempPath()) 'flowbit-docs-tools-10.0.9'
$flowbitEf = Join-Path $flowbitEfTools 'dotnet-ef.exe'
if (-not (Test-Path -LiteralPath $flowbitEf)) {
    dotnet tool install dotnet-ef --version 10.0.9 --tool-path $flowbitEfTools
    if ($LASTEXITCODE -ne 0) { throw 'EF tool installation failed.' }
}
$flowbitMigrationSql = Join-Path ([System.IO.Path]::GetTempPath()) 'flowbit-migrations.sql'
& $flowbitEf migrations script --idempotent `
    --project Flowbit/src/Flowbit.Infrastructure/Flowbit.Infrastructure.csproj `
    --startup-project Flowbit/src/Flowbit.Infrastructure/Flowbit.Infrastructure.csproj `
    --context AppDbContext --output $flowbitMigrationSql
if ($LASTEXITCODE -ne 0) { throw 'Migration script generation failed.' }
Write-Output $flowbitMigrationSql
```

Bash:

```bash
set -euo pipefail
: "${ConnectionStrings__Flowbit:?Set the intended connection explicitly before using EF tooling}"
flowbit_ef_tools="${TMPDIR:-/tmp}/flowbit-docs-tools-10.0.9"
flowbit_ef="$flowbit_ef_tools/dotnet-ef"
if [ ! -x "$flowbit_ef" ]; then
  dotnet tool install dotnet-ef --version 10.0.9 --tool-path "$flowbit_ef_tools"
fi
flowbit_migration_sql="${TMPDIR:-/tmp}/flowbit-migrations.sql"
"$flowbit_ef" migrations script --idempotent \
  --project Flowbit/src/Flowbit.Infrastructure/Flowbit.Infrastructure.csproj \
  --startup-project Flowbit/src/Flowbit.Infrastructure/Flowbit.Infrastructure.csproj \
  --context AppDbContext --output "$flowbit_migration_sql"
printf '%s\n' "$flowbit_migration_sql"
```

Review the generated SQL against the deployed migration history and your upgrade path. An idempotent script checks which migrations have run; that **does not make destructive schema transitions safe** or bypass compatibility guards. Test the full upgrade against a restored copy first.

### Apply to the intended database

After reviewing the SQL, backups, and compatibility requirements, apply the reviewed script through your controlled PostgreSQL deployment process, **or** use the same pinned EF tool and explicit connection:

PowerShell:

```powershell
& $flowbitEf database update `
    --project Flowbit/src/Flowbit.Infrastructure/Flowbit.Infrastructure.csproj `
    --startup-project Flowbit/src/Flowbit.Infrastructure/Flowbit.Infrastructure.csproj `
    --context AppDbContext
if ($LASTEXITCODE -ne 0) { throw 'Database migration failed; do not start upgraded replicas.' }
```

Bash:

```bash
"$flowbit_ef" database update \
  --project Flowbit/src/Flowbit.Infrastructure/Flowbit.Infrastructure.csproj \
  --startup-project Flowbit/src/Flowbit.Infrastructure/Flowbit.Infrastructure.csproj \
  --context AppDbContext
```

The `SeedDefaultSettings` migration inserts missing baseline settings without overwriting administrator values. Development startup does not automatically import the example catalog. Import and publish definitions through the API.

## Upgrade and compatibility rules

Classify the **actual source database and release path** before deployment. The migration history includes additive changes, backfills, removed columns/tables, and guarded cutovers.

| Upgrade path | Required procedure |
| --- | --- |
| Fresh database | Apply the complete migration chain, configure the deployment, start matching binaries, and import current definitions. |
| Compatible additive feature rollout | Apply its migration first, then upgrade every required API/Worker/editor component before publishing or enabling that feature. Follow the feature's compatibility requirements; an additive table alone does not prove old writers are safe. |
| Pre-generic-gateway runtime | The retired parallel-specific runtime/JSON vocabulary is not migrated into live generic scopes. Stop all writers, back up retained data, reset/recreate the Flowbit database/schema under a separate approved runbook, apply current migrations, then import canonical definitions. Do not upgrade old in-flight scopes in place. See [gateway rollout](../Flowbit/README.md#gateway-migration-rollout). |
| Legacy shared-variable conditional wakes | `RemoveSharedVariableConditionalWakes` aborts if dependency, wake, delivery, or incident rows remain. Use a safe-drain release/runbook to replace affected definitions and finish or migrate their instances. Do not delete rows to bypass the guard. Stop all API/Worker replicas for the cutover and deploy API/UI/Worker together. |
| Shared-variable REST and locking contracts | Run [shared-variable-rest-inventory.sql](../Flowbit/tools/shared-variable-rest-inventory.sql). Unsafe REST use must be empty: tasks accessing shared bindings require `asyncBefore`. Review every reported published multi-key definition, then save/republish through the monotonic lock-order validator or drain it. Existing unsafe definitions fail closed at runtime. |
| Shared revision allocator removal | Stop all API/Worker writers, apply `RemoveSharedVariableRevisionState`, deploy matching binaries, then restart. The migration preserves shared-variable data and makes sequence allocation permanent; mixed old/new writers are unsupported. See [shared-variable deployment notes](../Flowbit/README.md#shared-variables). |
| Conditional boundaries, role policies, retention | Apply their migrations before upgraded writers/features. Mixed legacy replicas are unsupported for these contracts. Retention rollback is additionally blocked after history has actually been pruned. |
| Reactivation run boundary | `AddInstanceLastReactivationToken` adds the nullable `workflow_instances.LastReactivationTokenId` and fills it from the `instanceReactivated` history still present. Apply it before upgrading the API, and upgrade every API replica together: an older replica would reactivate without recording the new root token. History that retention already removed cannot be recovered, so the instance diagram of such a reactivated instance may also mark where an earlier run ended. |
| Worker lease rounds and the guaranteed activity share | No migration. Workers of both builds can run side by side during the rollout: each leases from the same queue with its own statements, and a lease means the same in both. An upgraded Worker at its defaults starts three activity jobs ahead of timers while jobs of both classes are due, so under overload its timers start later than before and its scripts, service calls, and signal deliveries no longer wait for them; set `FlowbitWorker:GuaranteedActivityConcurrency` to 0 to keep timers first. An older Worker still leaves an index entry for each job it finishes that later rounds read again until `workflow_jobs` is vacuumed, so compare round times only after every Worker is upgraded. See [sizing the Worker's slots](#sizing-the-workers-slots) and [the Worker's job picking](#the-workers-job-picking). |
| FlowInfo async-after evidence | No migration. Upgrade every API and Worker replica: an older Worker still records an ordinary async-after user-task traversal twice, and an older API still rejects the deciding vote of an `asyncAfter` multi-instance task in a definition using `FlowInfo`. Evidence already recorded is not rewritten, so affected instances keep the extra traversal in that flow's `FlowInfo` count. See [flow evidence](../Flowbit/README.md#instance-wide-flow-evidence-flowinfo). |
| Task due date and priority | `AddUserTaskDueDateAndPriority` adds the nullable `user_tasks."DueAt"` and `"Priority"` columns and a `(Status, DueAt, Id)` index without backfill, and seeds the `UserTasks.DueSoonThreshold` engine setting (`P1D`) when it is missing. The columns are added at once, but the index is built with a normal `CREATE INDEX`, which blocks inserts and updates on `user_tasks` until it finishes; on a large table, apply it when task traffic is low, because running replicas wait on those writes. Apply it first, then upgrade every API, UI, and Worker replica before authoring `dueDate` or `priority`: an older replica creates work items without the values, an older API drops the properties when it saves a definition, and its strict validation and AI authoring reject them as unknown. Existing tasks keep no due date or priority, and definitions without the properties behave as before. |
| Business calendars | `AddBusinessCalendars` adds the `business_calendars` and `workflow_definition_business_calendars` tables and the nullable `timer_subscriptions."ScheduleCalendar"` column, and seeds the `examples.weekdays` calendar when it is missing. Apply it first, then upgrade every API, UI, and Worker replica before a definition names a calendar: an older API drops `calendar` and `dueDateCalendar` when it saves a definition, an older replica counts those durations in wall-clock time, and its strict validation and AI authoring reject them as unknown properties. Every API and Worker host must resolve IANA time-zone ids: the provided `noble` images include the IANA data, and Windows hosts map the ids to their own time zones through ICU. Keep the hosts on one operating-system image, because each computes due times with its own time-zone rules. Definitions without calendars behave as before. See [working-time durations](node-reference.md#working-time-durations). |
| Expression timers | No migration: the authored text fits `timer_subscriptions."ScheduleExpression"`, and the resolved due time uses the existing columns. Upgrade every API, UI, and Worker replica before saving or publishing a definition whose timer catch or boundary uses an [expression schedule](node-reference.md#expression-schedules): an older API rejects the expression as an invalid fixed value, and an older API or Worker fails that timer's activation as an invalid fixed schedule. Before rolling binaries back, drain, cancel, or otherwise retire the definitions and instances that can still activate an expression timer, through supported operations; a saved due time does not make an older runtime safe for the rest of the definition, and persisted timer rows must not be rewritten. Fixed timers, timer starts, and scheduled jobs need no change. |
| Padded names in conditions | No migration. Saving a definition now rejects a conditional catch or boundary condition with spaces inside a bracketed name, such as `[ approved ]`: NCalc keeps the spaces in the name, so the condition could never become true. An API replica that is not yet upgraded still accepts one. Versions saved earlier are not rewritten, can still be published, and run as before, so such a condition still never becomes true; save a new version that writes `[approved]`. An instance waiting at that event, or whose task has that boundary open, cannot change to the new version in place, because the condition differs. |
| NCalc function casing | No migration. NCalc resolves each built-in function only in its own spelling, such as `if` or `Max`. Saving a definition now rejects a conditional event condition, a timer expression, or a shared process-variable validation that writes one in another casing, such as `If` or `max`, and creating a shared variable rejects such a validation; the message names the spelling to use. These expressions never worked: such a condition never became true, and such a shared-variable validation rejected every non-null value. Definitions and shared variables saved earlier are not rewritten and run as before, and writes to such a shared variable are checked as before. A new definition version cannot bind a shared variable whose validation misspells a function, because the binding repeats that validation; create a corrected shared variable under a new key. An API replica that is not yet upgraded still accepts these spellings. |
| Error-boundary HTTP status matching | No migration. Upgrade every API, UI, and Worker replica before saving or publishing a definition with `errorMatch` or several boundaries on one host. An older runtime can ignore the matcher or use the first boundary, and a stale Flowbit.Ui replica drops `errorMatch` when it saves, which turns a filtered boundary into a catch-all. Before rolling back, inventory definitions and live work that use matchers or several boundaries, and replace, drain, or cancel them through supported operations; never edit stored JSON or job rows. This release also changes existing definitions in one way: a connection lost while reading a REST response is now a task failure that keeps the received status. A synchronous task with a boundary routes through it, one without rolls back with `400` instead of failing with `500`, and a durable job records the received status instead of `0` and the raw exception message. A durable service job fences the error variable of every boundary on its host, so a concurrent write to any of them opens `output_version_conflict` even if another boundary would have been selected. A durable script job fences its boundary's error variable the same way when the script fails, or when a write is refused at finalization; retrying the incident works from a new snapshot. A corrupt, ambiguous matcher opens `job_invariant_violation` without a retry. |
| Variable form presentation | No migration. Upgrade every API, UI, and Worker replica before authoring variable `label`, `helpText`, or `options`: an older API drops these properties when it saves a definition, and its strict validation and AI authoring reject them as unknown properties. Definitions saved without them are unchanged. The instance-detail action and interrupt forms now parse entries like the start and task forms, so their `json` and array inputs are submitted as typed JSON instead of text. |
| Call activities | `AddCallActivityExecution` adds the `call_activity_executions`, `call_activity_results`, and `workflow_definition_call_targets` tables, `workflow_instances."CallRootInstanceId"` and `"CallDepth"`, and `workflow_jobs."CallInvocationId"`. Existing instances get root defaults and no history. Follow [call activity rollout](#call-activity-rollout). Its down migration refuses while call instances, invocations, or call jobs remain. |
| Automatic multi-instance activities | Six migrations from `AddAutomaticMultiInstanceCore` to `ValidateMultiInstanceStartJobShape` add body, item, and invocation storage and widen existing checks without backfill. Follow the [automatic multi-instance rollout](#automatic-multi-instance-activities): stop every replica, apply them, deploy API, Worker, and UI together, then publish definitions with automatic bodies. Mixed versions are unsupported. Before reverting binaries, unpublish every version with an automatic body (a family default first needs a body-free default) and drain or cancel open bodies: binaries older than this release silently complete body jobs without running them and republish body definitions without `multiInstance`. |
| Cron timer starts | `AddCronTimerSchedules` adds the nullable `timer_subscriptions."ScheduleTimeZone"` column, allows schedule kind `cron`, and adds two constraints: a cron subscription has a nonblank zone, no calendar, and a timer-start shape, and is never `completed`. `ValidateCronTimerScheduleConstraints` then validates the constraints outside a transaction; if that run stops, apply the migrations again. Neither backfills anything or activates a schedule. Follow [cron timer starts](#cron-timer-starts): apply both, upgrade every API, UI, and Worker replica, and only then save or publish a cron definition. The down migration of `AddCronTimerSchedules` refuses while any cron subscription row remains. |
| Link events | No migration: both type names fit the node-type columns, history notes are unconstrained, and no job, setting, or route is added. Upgrade every API, UI, and Worker replica before anyone saves a definition with an `intermediateLinkThrowEvent` or `intermediateLinkCatchEvent`. No publication switch guards this order. A replica without this release treats a throw as a resting node: a token routed into it stays there with no wait that can resume it, and the instance has to be cancelled. Before rolling binaries back, retire every definition that contains link events and finish or cancel its instances through supported operations. See [link events](node-reference.md#intermediatelinkthrowevent). |
| Signal events | `AddSignalEvents` adds the `signal_subscriptions`, `signal_broadcasts`, `signal_deliveries`, and `signal_broadcast_jobs` tables, the completion reason `signalReceived`, the `signalBroadcasts` retention category, and three `Signals.*` engine settings, and replaces `capture_workflow_incident_lifecycle()`. `ValidateSignalEventConstraints` validates the widened completion-reason check outside a transaction. Nothing is backfilled. Signal boundary events need no further migration: their subscriptions use the same tables. Follow [signal events](#signal-events): apply both, upgrade every API, UI, and Worker replica, and only then save a definition with an `intermediateSignalCatchEvent` or a `signalBoundaryEvent`. The down migration of `AddSignalEvents` refuses while any signal subscription, broadcast, delivery job, or node visit completed by a signal remains. |
| Signal scope by business key or instance | `AddSignalBroadcastScope` adds the nullable `signal_broadcasts."BusinessKey"` and `"InstanceId"` columns and the `CK_signal_broadcasts_scope` check in one transaction. Both columns are null in every existing row, which keeps each broadcast's meaning, and the check scans only `signal_broadcasts`. Follow [signal events](#signal-events): apply it, upgrade every API and UI replica, and only then send `businessKey` or `instanceId`. The down migration refuses while a broadcast with a business-key or instance scope remains. |
| Signal throw and end events | `AddSignalThrowEvents` adds `signal_broadcasts."ThrowerInstanceId"`, `"ThrowerNodeId"`, `"ThrowerNodeName"`, and `"AutomaticActivationCount"` (`NOT NULL DEFAULT 0`), replaces `CK_signal_broadcasts_thrower` to allow the thrower kind `instance`, adds the partial index `IX_signal_broadcasts_open_thrower`, and seeds `Signals.MaxOpenWorkflowBroadcasts` (`10000`), in one transaction and without backfill. Follow [signal events](#signal-events): apply it, upgrade every API, UI, and Worker replica, set a `signalBroadcasts` retention period, and only then save a definition with an `intermediateSignalThrowEvent` or a `signalEndEvent`. This release also makes one rule stricter for every definition: a conditional event that an automatic step wakes, and a call activity's child, now continue that step's count against `Workflow.Async.MaxConsecutiveAutomaticActivations` instead of starting at 0, so an `automatic_loop_limit` incident can now open for a chain of automatic steps through conditional events or calls that ran without a bound before. `Signals.MaxOpenBroadcasts` now counts only broadcasts thrown through the API. The down migration refuses while a broadcast thrown by an instance remains. |
| Signal start events | `AddSignalStartEvents` creates `signal_start_subscriptions`, adds `signal_deliveries."Kind"` (`NOT NULL DEFAULT 'wait'`) and `signal_broadcasts."StartDeliveryCount"` (`NOT NULL DEFAULT 0`), makes `signal_deliveries."SubscriptionId"`, `"InstanceId"`, `"TokenId"`, and `"ActivationId"` nullable, adds `CK_signal_deliveries_kind_shape` `NOT VALID`, and adds and validates `CK_signal_broadcasts_start_count`, in one transaction and without backfill. `ValidateSignalStartConstraints` then validates the shape check and builds `IX_signal_deliveries_start` concurrently, outside a transaction. Follow [signal events](#signal-events): apply both, upgrade every API, UI, and Worker replica, review who can throw signals, and only then save a definition with a `signalStartEvent`. A delivery's `instanceId` is now null for a start that has created no instance, and the recipient limit counts starts. The down migration refuses while a start delivery or a definition with a signal start remains. |
| Signal broadcast lifecycle events | `AddSignalBroadcastLifecycleEvents` creates `capture_signal_broadcast_lifecycle()` and the deferred constraint triggers `TR_signal_broadcasts_lifecycle_insert` and `TR_signal_broadcasts_lifecycle_status` on `signal_broadcasts`, in one transaction. It changes no table, and creating the triggers blocks writes to `signal_broadcasts` for a moment. Nothing is captured until a subscription lists `signalBroadcast.completed`, `signalBroadcast.completedWithIssues`, or `signalBroadcast.cancelled`, and nothing is backfilled. Follow [lifecycle webhooks](#signal-broadcast-events): apply it, upgrade every API and UI replica, then add the types to subscriptions. Existing subscriptions receive no new type until an administrator adds it. The down migration drops the triggers and the function and deletes no row; stored events still deliver. |
| Signal broadcast expiry | `AddSignalBroadcastExpiry` adds the nullable `signal_broadcasts."ExpiresAt"` and `"ExpiredCount"` (`NOT NULL DEFAULT 0`), replaces `CK_signal_broadcasts_status` to allow `expired`, adds `CK_signal_broadcasts_expiry` and the partial index `IX_signal_broadcasts_open_expiry`, and replaces `capture_signal_broadcast_lifecycle()` to add `signalBroadcast.expired`, in one transaction. Both columns change only the catalog, each check scans `signal_broadcasts` once, and nothing is backfilled. Follow the [expiry rollout](#signal-events): apply it, upgrade every API, Worker, and UI replica, add the new type to subscriptions, then send `expiresAfter`. Mixed replicas are unsupported. The down migration refuses while a broadcast has an expiry or the status `expired`, and restores the earlier function and status check. |
| Signal catalog | `AddSignalCatalog` creates `signal_catalog_entries` and `workflow_definition_signal_names`, backfills the second from every stored definition in one scan of `workflow_definitions`, and seeds `Signals.CatalogMode` (`optional`) when it is missing, in one transaction. Nothing behaves differently until an entry exists or the mode is `required`. Follow the [catalog rollout](#signal-events): apply it, upgrade every API, UI, and Worker replica together, then create entries. Mixed API replicas are unsupported: an older one publishes, reactivates, and throws without the catalog. The down migration refuses while any entry exists, archived ones included, and then removes the setting row only when its value is still `optional`. |
| Parallel signal delivery | `AddSignalDeliveryShares` adds `signal_broadcast_jobs."ShareIndex"` (`NOT NULL DEFAULT 0`) and `"ShareCount"` (`NOT NULL DEFAULT 1`) and the check `CK_signal_broadcast_jobs_share`, and seeds `Signals.MaxDeliveryJobsPerDefinition` (`2`) and `Signals.MinDeliveriesPerJob` (`500`) when they are missing, in one transaction. Both columns change only the catalog, the check scans `signal_broadcast_jobs` once, and existing links read as the whole definition. Follow the [parallel delivery rollout](#signal-events): apply it, upgrade every API and Worker replica together (for a rolling upgrade, create `Signals.MaxDeliveryJobsPerDefinition` = `1` first), check the Workers' share slots, and move alerts for large broadcasts to the signal gauges. Mixed replicas are unsupported: an older Worker runs each share job as a job for the whole definition and fails the whole definition's deliveries when it loses a share job's lease. The down migration refuses while a share job is not finished, then removes each seeded setting only when its value is still the seeded one. |
| Signal recipient cap | `RaiseSignalBroadcastRecipientCap` replaces `CK_signal_broadcasts_counts` so `TotalDeliveryCount` may reach 250,000 instead of 100,000, scanning `signal_broadcasts` once, and rewrites the seeded description of `Signals.MaxSubscriptionsPerBroadcast`, in one transaction. Apply it before any replica of this release starts: the release accepts a setting up to 250,000, and a throw above 100,000 fails the older check. The setting's default stays 10,000. The down migration refuses while a broadcast has more than 100,000 deliveries. See [the recipient cap](#the-signal-recipient-cap). |
| Scoped-interrupt lock order | No migration. The shared-variable lock-order check now queues a token that a flow, a fork or join, or an atomic conditional release carries into a `scopedInterruptEvent` at the interrupt's continuation, in the same routing step, as the engine always has. The old check processed that continuation one step later, so it could accept a definition whose real lock order descends and refuse the reverse order. Such a definition, with two or more shared keys and a scoped interrupt, is now refused when saved, and an already-published one fails with `409` before it locks a shared row; republish it with `asyncBefore` before the later acquisition, or drain it. Before upgrading, review the published definitions that contain a `scopedInterruptEvent` among those the second result of [shared-variable-rest-inventory.sql](../Flowbit/tools/shared-variable-rest-inventory.sql) lists. Upgrade the API and Worker replicas together, because both run the check before routing. |
| API request log status | No migration. The API's request log now records the status a mapped error returns, such as `400` or `409`, at Information, and the `503` of an unavailable webhook key ring at Error. Before, it recorded each of these as `500` at Error with a stack trace, while the client received the mapped status. Review log alerts and dashboards that counted those entries as server failures. See [signals and actions](#signals-and-actions). |
| Null characters in request text | No migration. Text with a null character (U+0000) that reaches PostgreSQL, in a query parameter, a JSON body, or a value a synchronous script or service response produced, now returns `400` with a fixed `error` naming the character, instead of `500`; nothing is written, as before. The request log records the `400` at Information, but EF Core still logs the refused command at Error. Every other database error is still `500`. Workers do not change. See [signals and actions](#signals-and-actions). |
| Browser time zones in Flowbit.Ui | No migration, and stored times do not change. Flowbit.Ui now shows times, and reads the date filters on **Activity** and **Webhooks** and the shared-variable client expiry, in each browser's time zone instead of the UI server's, so users in another zone see and enter different wall-clock times than before. Delegation windows stay in UTC. The UI host needs IANA time-zone data, as the [deployment layout](#deployment-layout) describes; without it every time falls back to UTC and says so. See [Times and time zones](ui-guide.md#times-and-time-zones). |
| Database connection defaults and the gateway index | `AddGatewayExecutionInstanceIndex` builds `IX_gateway_executions_InstanceId` with `CREATE INDEX CONCURRENTLY`, outside a transaction, so it can be applied while replicas run: on 2 million rows it took 3.7 seconds and no write waited. If the run stops partway, apply the migrations again; the migration drops an invalid leftover first. Every API and Worker pool now prepares statements automatically and runs with `jit = off` unless its connection string sets `Max Auto Prepare`, `Auto Prepare Min Usages`, or `jit` in `Options` itself; behind a connection pooler follow [connection poolers](#database-connections), which needs PgBouncer 1.21 or later with `max_prepared_statements`, or `Max Auto Prepare=0`, in transaction mode. With preparation on, a host that keeps running through a later migration that changes a returned column fails one call per affected statement and connection with `0A000` before Npgsql prepares it again; see [database connections](#database-connections). An API whose connection string has no `Maximum Pool Size` now logs a warning. |
| Reads at scale: inbox, task management, searches, and the Worker's polling | Three migrations, none changing a column, so prepared statements keep working through them and no host needs a restart. `AddLowerTextArrayFunction` adds the function `flowbit.lower_text_array(text[])` in a transaction. `AddInboxPoolIndexes` builds `IX_user_tasks_open_pool_roles` and `IX_user_tasks_open_pool_no_roles`, and `AddQueuedJobDueIndex` builds `IX_workflow_jobs_queued_due`, each with `CREATE INDEX CONCURRENTLY` outside a transaction, so tasks and jobs keep being written while they build; if a run stops partway, apply the migrations again, which drops an invalid leftover first. Apply them before starting the new API: its inbox statement calls the new function. The ten instance-list, inbox, task-management, task-distribution, and node-execution list and search routes can now answer `400` with the code `search_too_broad` where a search ran out of time and returned `500`; see [search limits](#search-limits). No other response changes. |
| Retention that keeps up | `AddRetentionScanPositions` adds the nullable `retention_coordinator."ScanPositionsJson"` and the table `retention_revisits` in one transaction, without backfill; no returned column changes, so a running API keeps working through it. Stop every Worker, apply it, then start the new Workers: an older Worker beside a newer one would scan by instance id and never use the revisit queue, and mixed retention Workers are unsupported. The first run of each instance history category then starts at the oldest finished instance; see [how retention keeps up](#how-retention-keeps-up). `GET /api/retention` adds `processedThrough` to each policy, and the preview no longer answers `500` when it runs out of time. Its down migration drops both; an older Worker then starts its scans at the lowest instance id, as before. |
| Autovacuum of `user_tasks` | `LowerUserTaskVacuumThreshold` sets `autovacuum_vacuum_scale_factor` to 0.01 on `user_tasks`, so autovacuum vacuums it once dead rows reach 1% of the table instead of PostgreSQL's 20%, and pool inboxes stop reading the entries of tasks that left their pool; see [reads at scale](#reads-at-scale). A table that already has an `autovacuum_vacuum_scale_factor` of its own keeps it. It changes no column and takes a `SHARE UPDATE EXCLUSIVE` lock, which no transition waits for, so hosts can keep running; it waits for a manual `VACUUM` of the table, or an autovacuum that prevents transaction ID wraparound, to finish. On a large table with many dead rows, the first autovacuum starts within a minute: on 5 million tasks with 190,000 dead rows it took 43 seconds and read about 4 GB. The down migration resets only the value it set. |
| Secure administrative actions | This release adds a breaking `Workflow.RequiredRole` gate to previously bearer-only administrative-action catalogs, candidates, audits, and batch mutations, plus direct instance actions. Pause administrative submissions and Workers; upgrade every API/Worker replica before resuming. Older replicas would retain the broader access. Existing audit tables/settings are reused; no new migration is needed for this change. |

Before resuming administrative work, confirm the intended `Workflow.RequiredRole` value and update affected clients to send an authorized actor token. Non-admin batch clients now receive `403`; previously queued items whose stored roles no longer meet the setting become terminal `ineligible`/`skipped` outcomes. Review batch results after resuming the Worker; successful items remain committed. Deploy the updated UI to expose immediate instance actions and role-denial handling. Direct instance actions execute without administrative Worker jobs, while authored asynchronous steps keep their usual Worker requirement.

For shared-variable allocator removal, stop every API and Worker writer before
applying migrations, deploy the matching binaries, then restart them. The
`RemoveSharedVariableRevisionState` migration preserves existing shared-variable
data and advances the sequence above both stored revisions and previously
allocated sequence values. Fresh installations use sequence allocation
automatically after the full migration chain; there is no manual allocator
cutover or mode setting.

Rolling back this migration also requires stopped writers and matching previous
binaries. Its `Down` restores the previous allocator schema in `sequence` mode,
preserving the sequence and shared-variable data. For upgrades that remove other
state, treat the original database backup and matching application release as the
rollback unit: a reverse EF migration cannot reconstruct deleted workflow or
audit data.

### Enabling durable features

1. Apply the compatible schema migration and deploy the matching API with `WorkflowDurableProcessing__PublicationEnabled=false`.
2. Start at least one matching Worker with the same database and required workflow context configuration.
3. Check `/health/ready`, verify queue/incident metrics, and run a controlled durable workflow.
4. Set the API publication gate to true and restart/redeploy APIs with that configuration; publish or select durable definitions as default only after this check.

The gate rejects publication/default selection for async tasks, timers, durable conditionals, signal events, call activities, multi-instance service and script tasks, and call-only starts, including an otherwise synchronous call-only target. Deleting a default is refused when its successor would need the closed gate, rather than promoting a different version. Draft saves remain possible. It does not stop already-published instances or queued work, so it is not a maintenance lock or substitute for stopping writers during an incompatible migration.

### Signal events

A token that reaches an `intermediateSignalCatchEvent` gets a subscription row written by the API or Worker that routed it, and a token that enters the host of a `signalBoundaryEvent` gets one row per signal boundary, cancelled when the host ends. Signal boundaries need no migration of their own: they use the same tables, columns, and completion reason as signal catches. A throw through `POST /api/signal-broadcasts`, or by a workflow's signal throw or end event, freezes the matching rows as deliveries, and Workers deliver them through `signalBroadcastDeliver` jobs. See [signals](bpmn-support.md#signals) for the semantics.

**Rollout.**

1. Apply `AddSignalEvents`, then `ValidateSignalEventConstraints`. The first creates the four signal tables, replaces `CK_node_executions_completion_reason` as `NOT VALID` to add `signalReceived` (a brief lock, no scan of `node_executions`), replaces `capture_workflow_incident_lifecycle()` so that incidents of delivery jobs report no node, and seeds the `signalBroadcasts` retention category (keep forever) and the `Signals.*` [engine settings](engine-settings.md#signal-settings) without overwriting existing rows. The second validates the check outside a transaction, under a lock that lets reads and writes continue. If it stops partway, apply it again: validating a constraint that is already valid changes nothing.
2. Upgrade every API, Worker, and UI replica to the same release, and refresh open authoring tabs. Mixed replicas are unsupported: an API replica without this release routes a token onto a signal catch, or into the host of a signal boundary, without creating its subscription, so no broadcast ever reaches it, and an older Worker cannot process a delivery job.
3. Only then save a definition with a signal event, grant roles through `Signals.RequiredRole`, and give API clients the `signals.throw` or `signals.read` scope. Publishing such a definition also needs `WorkflowDurableProcessing:PublicationEnabled`, because its deliveries need a Worker.

**While the Worker is stopped.** Throws still succeed: they freeze their recipients and queue their jobs. Deliveries wait, and each signal acts on its waits when a Worker returns, and a wait that ended meanwhile is skipped. A broadcast thrown with `expiresAfter` is the exception: once its `expiresAt` passes, none of its deliveries acts, also when a Worker returns. It stays `delivering` while no Worker runs, but it no longer counts toward the open-broadcast limit, and the first delivery job or expiry sweep after a Worker starts ends its pending deliveries as `skipped` with `broadcast_expired` in one statement, without locking any instance, and finishes it as `expired`; the waits stay open. The database server's clock decides: it computes `expiresAt` at the throw and makes every comparison, so an expiry is as exact as that clock, and a failover to a server whose clock differs moves the moment for deliveries that have not ended. See [letting a signal expire](developer-guide.md#let-a-signal-expire). Broadcasts thrown through the API that are still delivering and not past their expiry count against `Signals.MaxOpenBroadcasts`, so a long outage can make new API throws return `409`; broadcasts that workflows threw count against `Signals.MaxOpenWorkflowBroadcasts` in the same way, and a workflow's throw past that budget fails its step. To drop a broadcast that is no longer wanted, cancel it on **Signals** or with `POST /api/signal-broadcasts/{id}/cancel`: its pending deliveries become `cancelled`, and the waits stay open for a later signal.

**Capacity.** A broadcast enqueues delivery jobs for each workflow definition among its recipients, on the `activity` queue. Each job delivers its recipients one transaction at a time, in pages of 100 in ID order, so a failing delivery cannot hold up later ones. A broadcast that reaches several definitions therefore uses several `FlowbitWorker:ActivityConcurrency` slots at once, one for each definition, and none of those jobs is capped. A definition with at least twice [`Signals.MinDeliveriesPerJob`](engine-settings.md#signalsmindeliveriesperjob) recipients (1,000 by default) is split into up to [`Signals.MaxDeliveryJobsPerDefinition`](engine-settings.md#signalsmaxdeliveryjobsperdefinition) jobs (2 by default) with the phase `deliverShare`. Each delivers the waits of its own instances, chosen by a hash of the instance ID, so the jobs run at the same time without meeting on an instance. Each Worker runs at most `FlowbitWorker:SignalShareConcurrency` of these share jobs at once ([Worker operation](#worker-operation)); the jobs of smaller broadcasts are not capped and do not wait behind a large one. At the defaults a split definition takes both of a Worker's two share slots, so another split definition, of the same broadcast or a later one, starts when one of its jobs ends, about six minutes later at 10,000 recipients on the [reference machine](#one-large-signal-broadcast), while its expiry keeps counting. Give the Workers more share slots in total than `Signals.MaxDeliveryJobsPerDefinition` when large broadcasts are thrown close together, or when a family has many waits in several versions, each of which is its own definition. Share jobs still use activity slots and database capacity that other activity jobs share, which is why the default is 2: raise it only where the database has processors to spare during large broadcasts ([measurements](#one-large-signal-broadcast)). Even at 2, other activity jobs start later while a split broadcast delivers, though timers do not: on the reference machine small signal deliveries began 0.73 s after their due time at the 95th percentile instead of 0.24 s during one job, and scripts 1.79 s instead of 0.52 s, with the medians under 0.2 s. This is a known limit; where small broadcasts and scripts must start promptly during large ones, set `Signals.MaxDeliveryJobsPerDefinition` to 1. An unsplit job refreshes the broadcast's counters after each page; a share job at most every two seconds and at its end. Several jobs take database capacity from API requests while they deliver; the [recorded runs](#timers-signals-and-the-worker) give the gain and the cost. The throw inserts every recipient in one statement, so `Signals.MaxSubscriptionsPerBroadcast` also bounds the work of a single throw request.

**Failures.** A delivery to a non-interrupting signal boundary adds a token to its instance, and one that would pass `Workflow.Gateway.MaxActiveTokens` (default 1,000) fails at once with `signal_token_limit` while the boundary keeps listening; once branches have finished, or after raising the setting, use **Retry failed**. An unexpected delivery error leaves that delivery pending and retries its job after 10 seconds, one minute, and five minutes; the final attempt fails it with `delivery_error` and completes the job. A recipient whose durable state is inconsistent (an active wait whose token has moved, or a broken call chain) fails at once with `delivery_error` and an error log, without an incident, so it never holds back the other recipients; repair the instance, then use **Retry failed**. A final lease expiry fails the job's pending deliveries with `lease_exhausted` and opens the usual `lease_exhausted` incident; a share job fails only the deliveries of its own share, and the other jobs of its definition keep delivering. Retrying that incident reruns a job with nothing left to deliver, so use **Retry failed** on the broadcast instead. A share job that waits in a retry delay or an incident leaves its share pending while the other jobs finish; no other job takes over its share. When no other definition still has pending deliveries, that transaction also finishes the broadcast, so it raises `signalBroadcast.completedWithIssues` beside `incident.opened` for subscriptions that list them. When the broadcast's expiry has passed by then, the job's pending deliveries end as `skipped` with `broadcast_expired` instead, because they did not run, the broadcast finishes as `expired`, and the incident still opens. Failed deliveries never change other recipients or the throw.

**Webhook events.** A broadcast that finishes, is cancelled, or is finished by a retry raises a `signalBroadcast.*` [lifecycle webhook event](#signal-broadcast-events), so integrations and alerting need not poll the broadcast routes.

**Rollback.** To roll the binaries back, first retire every definition that contains a signal event (make another version the default, or unpublish or delete it), finish or cancel its instances, and let open broadcasts finish or cancel them. The down migration of `AddSignalEvents` refuses while any signal subscription, broadcast, delivery job, or node visit completed by a signal remains, and never deletes them to pass; to roll the schema back after signals were used, restore a compatible backup.

**Business-key and instance scopes.** A throw can name the instance with one business key in a family, or one instance ([integration guide](developer-guide.md#limit-a-signal-to-one-case)).

1. Apply `AddSignalBroadcastScope`. It holds its lock on `signal_broadcasts` only for the catalog change and one scan of that table.
2. Upgrade every API and UI replica to the same release. Workers need the release too, as for every release, but their delivery code does not change.
3. Only then send `businessKey` or `instanceId`. An API replica without this release ignores an unknown `businessKey` and throws to the whole family, and it refuses an `instanceId` throw because that request names no family. The response shows `businessKey` and `totalDeliveryCount`, so a caller can confirm the scope it got.
4. To roll the binaries back, first stop every caller that sends the new fields; the schema can stay. The down migration of `AddSignalBroadcastScope` refuses while a broadcast with either column set remains, because dropping the columns would make it look as if it had reached its whole family. Retention removes such broadcasts once they are finished and old enough.

**Expiry.** A throw through the API can set `expiresAfter`, after which its deliveries that have not run end as `broadcast_expired` and the broadcast finishes as `expired` ([integration guide](developer-guide.md#let-a-signal-expire)).

1. Apply `AddSignalBroadcastExpiry`. It holds its lock on `signal_broadcasts` for the catalog changes, the two checks' scans of that table, and the replaced capture function. Nothing behaves differently yet.
2. Upgrade every API, Worker, and UI replica. Mixed replicas are unsupported: an API replica without this release ignores `expiresAfter` and throws a broadcast that never expires, which its response shows by having no `expiresAt`, and a Worker without it delivers after the expiry and never writes the status `expired`.
3. Add `signalBroadcast.expired` to the webhook subscriptions that should hear of it. No existing subscription receives it until an administrator adds it.
4. Only then send `expiresAfter`.
5. To roll the binaries back, first stop every caller that sends `expiresAfter`, and let the broadcasts that have an expiry finish, or cancel them; the schema can stay. The down migration refuses while a broadcast with an `ExpiresAt` or the status `expired` remains: dropping the column would turn a broadcast that expires into one that never does, and the restored status check rejects `expired`. Retention removes finished broadcasts once they are old enough.

Each Worker replica runs the expiry sweep every `FlowbitWorker:SignalExpirySweepSeconds` (default 5): one read of the database's clock and one range read of a partial index that is empty unless broadcasts with an expiry are delivering. It settles at most 20 broadcasts a pass whose delivery job is not running, such as a job in an incident, in retry backoff, or behind other activity jobs, so such a broadcast finishes within one interval of its expiry; the job's incident stays open, and retrying it runs a job that finds nothing pending. During an outage, a caller that throws with short expiries is no longer stopped by the limit; each such broadcast costs one settle statement when a Worker returns.

An integration that throws one narrow signal per case keeps a broadcast open for each case until its delivery finishes. Raise [`Signals.MaxOpenBroadcasts`](engine-settings.md#signalsmaxopenbroadcasts) to the peak number of throws in flight; a broadcast without recipients never counts. Flowbit writes no business key to its logs or metrics. The subscription summary takes `businessKey` as a query parameter, as the instance list and inbox take theirs; the API's request log records only the path, but a proxy or host configured to log query strings records the key for all of them.

**Throw and end events.** An `intermediateSignalThrowEvent` or a `signalEndEvent` writes a broadcast, its frozen recipients, and its delivery jobs inside the throwing instance's transaction, through the same writer the API uses. The broadcast names the instance and event as its thrower (`ThrownByKind` `instance`) and is delivered, cancelled, retried, and retained like any other ([semantics](bpmn-support.md#signals)).

1. Apply `AddSignalThrowEvents`. It adds four columns to `signal_broadcasts`, with constant defaults, so PostgreSQL changes only the catalog for them; replaces `CK_signal_broadcasts_thrower`, which scans `signal_broadcasts` once in the same transaction; adds the partial index `IX_signal_broadcasts_open_thrower` on `ThrownByKind` for delivering broadcasts; and seeds [`Signals.MaxOpenWorkflowBroadcasts`](engine-settings.md#signalsmaxopenworkflowbroadcasts) (`10000`) without overwriting an existing row. Existing rows keep a `user` or `client` thrower and are not changed.
2. Upgrade every API, Worker, and UI replica to the same release. Mixed replicas are unsupported: an API or Worker replica without this release knows neither type, so it strands a token on a throw event or a signal end event without throwing, and an older Worker starts a new automatic chain at every delivery, so a loop of signals is not counted. From this step on, every definition follows the stricter chain rule below.
3. Set a retention period for the `signalBroadcasts` [category](#retention-and-backup) if none is set. A definition that throws stores one broadcast, with its payload, for each throw, even when nothing waits, and the category keeps rows forever by default.
4. Only then save a definition with a throw or end event. Publishing it also needs `WorkflowDurableProcessing:PublicationEnabled`, and publishing or setting a default requires every workflow family its scopes name to have a definition. No signal role is checked when such a definition is published or throws.

**Stricter chain rule for every definition.** `Workflow.Async.MaxConsecutiveAutomaticActivations` counts consecutive automatic activations along the work, and a person's action, a message, a timer, an administrative variable update, and a throw through the API start a new chain. With this release the count is handed over where the work changes tokens or instances, whether or not the definition uses signals: a conditional boundary's branch, or the host token it interrupts, continues the count of the step whose values woke it, or of the token that entered its host when the boundary is already true then; a released conditional catch continues the greater of its own count and that step's; a call activity's child starts at the calling token's count; and a call's result gives the parent's token the greater of its own count and the child's. Before, a conditional boundary's branch or interrupted host and a call's child started at 0, and a released conditional catch and a call's result kept the count they had. An `automatic_loop_limit` incident can therefore open for a chain of automatic steps through conditional events or calls that ran without any bound before; it needs 1,000 automatic activations (the default) without a person, a message, or a timer between them. Review such loops, or raise the setting to restore the earlier reach. A delivery of a signal that a workflow threw continues the throwing token's chain plus one, so signals that circulate between workflows stop at the same limit with a failed delivery; see the [loop guard](developer-guide.md#guard-against-signal-loops).

**Refused throws.** A throw that cannot be built, or that `Signals.MaxOpenWorkflowBroadcasts` or `Signals.MaxSubscriptionsPerBroadcast` refuses, fails its step: a request returns `400` and changes nothing, a Worker job retries by its policy and then opens a `job_execution_failed` incident, and a signal delivery fails with `signal_delivery_rejected` ([causes and messages](node-reference.md#refused-signal-throws)). Each refusal increments the `flowbit.signals.throw_refusals` counter of the `Flowbit.Runtime.Signals` meter, tagged with its `cause`, and logs the warning `Instance {id} node {id} did not throw its signal: {cause}.` in the process that ran the step. Only the Worker has a metrics endpoint: its `/metrics` lists the refusals in Worker jobs and signal deliveries as `flowbit_signal_throw_refusals_total{cause}`. A throw refused in an API request is counted in the API process, which exports no metrics, so look for its warning in the API's log. See [signals and actions](#signals-and-actions).

**Capacity.** A throw holds the throwing instance's lock, and any shared-variable rows its step holds, while it freezes its recipients, so a throw to thousands of waits makes that step slower; `Signals.MaxSubscriptionsPerBroadcast` bounds it. Each broadcast with recipients adds delivery jobs to the `activity` queue beside service and script jobs. While no Worker runs, every throw from a workflow keeps a broadcast open, and once `Signals.MaxOpenWorkflowBroadcasts` broadcasts are open, further throws fail their steps; with a throw in a user's path, users then see their actions refused. An automatic task with `asyncBefore: true` in front of the event moves the throw, and such a refusal, into a Worker job. The Worker's backlog gauge reads the counters stored on the open broadcasts, so many open broadcasts do not slow its sampling.

**Rollback.** To roll the binaries back, first retire every definition that contains a throw or end event (make another version the default, or unpublish or delete it), and finish or cancel its instances; the schema can stay. A broadcast already thrown does not depend on its thrower. The down migration of `AddSignalThrowEvents` refuses while a broadcast thrown by an instance remains, because the restored check accepts only `user` and `client`; retention removes such broadcasts once they are finished and old enough.

**Start events.** A `signalStartEvent` starts its family each time a signal with its name is thrown to the family or to all workflows, while its version is the published default. `signal_start_subscriptions` holds one row per family and name; the operations that change a family's default write it in their own transaction, under the family's exclusive lock, and no Worker reconciles it. A throw freezes one start delivery per listening family beside its waits, and share-locks the rows it reads.

1. Apply `AddSignalStartEvents`, then `ValidateSignalStartConstraints`. The first changes only the catalog for its new columns and nullability, creates the new table, and validates the broadcast count's check, which reads one row per broadcast. The second validates `CK_signal_deliveries_kind_shape` and builds `IX_signal_deliveries_start` with `CREATE INDEX CONCURRENTLY`, outside a transaction, without blocking writes; a run that stops partway is finished by applying it again.
2. Upgrade every API, Worker, and UI replica to the same release. Mixed replicas are unsupported: an API replica without this release changes a default without moving the family's start subscriptions, and a Worker without it cannot run a start delivery.
3. Review who can throw signals: from the first published signal start on, every user with a role from `Signals.RequiredRole`, every managed client with `signals.throw`, and every published workflow that throws the name can start that workflow. No role is checked when a start is delivered.
4. Only then save a definition with a signal start. Publishing it also needs `WorkflowDurableProcessing:PublicationEnabled`.

**What a publish can wait for.** A publish, default change, or deletion of a family that has signal starts first locks the family's subscription rows, so it waits for a throw that has frozen one of them until that throw's transaction ends, and the family's starts wait behind it. A throw from a workflow step that goes on to a synchronous service task holds its rows for that call's timeout; put an automatic task with `asyncBefore` in front of such a throw. A deletion of the default that waits for a throw then sees its pending start and refuses with `409`, as it does for any pending delivery.

**Stopping a family from listening.** Set as the default a version without the signal start. The family stops listening when that change commits, and a start that was frozen but not yet delivered is then skipped with `subscription_ended`. This is also how to stop a loop of starts: families that start each other stop at `Workflow.Async.MaxConsecutiveAutomaticActivations`, but a loop that widens, where several families start on one name and throw another onward, is bounded only by `Signals.MaxOpenWorkflowBroadcasts`. If a family's rows ever disagree with its default, for example after a mixed rollout, setting the default again rebuilds them.

**Capacity.** A start delivery creates one instance in a transaction of its own and shares the delivery job and the `activity` queue with waits. A broadcast freezes at most one start per family, and `Signals.MaxSubscriptionsPerBroadcast` counts starts with waits.

**Rollback.** To roll the binaries back, first set another default for, or delete, every definition with a signal start, and let its start deliveries finish; the schema can stay. The down migration of `AddSignalStartEvents` refuses while a start delivery or a definition with a signal start remains, because the restored `NOT NULL` columns would reject the first and nothing would deliver the second; retention removes finished broadcasts with their deliveries once they are old enough. `ValidateSignalStartConstraints` checks the same two conditions first, so a refused downgrade changes nothing. A version that started instances cannot be deleted while they exist, so once a signal start has been used, keep the schema and roll back only the binaries.

**Signal catalog.** The [signal catalog](api-guide.md#signal-catalog) gives signal names a payload contract and throw permissions. Saving and publishing definitions, reactivating instances, and throwing, cancelling, and retrying through the API read it; deliveries, starts, workflows' throws, and the Worker never do, so a catalog problem cannot stop a running instance. `workflow_definition_signal_names` records the signal names of every version, cataloged or not, so a catalog write finds the versions that use a name without scanning definitions.

1. Apply `AddSignalCatalog`. It creates the two tables, fills `workflow_definition_signal_names` from every stored definition in one scan of `workflow_definitions` (the five signal event types, with names that pass the name rule), and seeds [`Signals.CatalogMode`](engine-settings.md#signalscatalogmode) as `optional` with a description, without overwriting an existing row. Nothing behaves differently yet.
2. Upgrade every API, UI, and Worker replica together. Mixed API replicas are unsupported: an API replica without this release publishes definitions, reactivates instances, and accepts throws without checking the catalog, and saves versions without recording their signal names, so a later catalog write cannot see them.
3. Create entries, starting with the names that **Names in use without an entry** on the **Signal catalog** page lists. Each creation is checked against the published versions and the versions with running instances that use the name; **Review changes** shows any problem first. Add every entry role to `Signals.RequiredRole` as well, or only users who hold both can throw the name.
4. Optionally set `Signals.CatalogMode` to `required` once that list is empty. Publishing and API throws then need an entry for every signal name; drafts still save, and published definitions keep running.

- **Locks.** Every definition save and publication takes the shared transaction advisory lock of each signal name it uses, in ordinal order, after the family lock; a reactivation takes its version's name locks before it locks the instance; an API throw takes the shared lock of its one name; and a catalog write takes the exclusive lock of its one name. A catalog write reads the live versions in pages of 50 and stops once it has found more problems than the five it lists, so saves and throws of that name wait for it only briefly. A definition without signal events takes no name lock.
- **Names ending with `.`.** The name rule allows a final `.`, and the catalog routes carry the name in the path. Some reverse proxies and URL normalizers remove a trailing dot from a path segment, so such an entry cannot be read or changed through them. Configure the proxy to keep the path as sent, or avoid such names.
- **Clients.** A managed client that throws a name which gains an entry with `allowClients` off starts to get `403` on its throws and retries. Before narrowing a name, list its broadcasts thrown by people and clients on **Signals** to see who throws it.
- **Rollback.** Rolling back removes the protection that entries give: their throw roles and `allowClients` stop applying, and nothing checks payloads. The older binaries ignore the catalog tables, so the binaries can be rolled back alone, but versions they save meanwhile get no recorded signal names and a later upgrade does not add them, so catalog writes cannot see those versions. To roll back the schema as well, delete the entries with SQL first, knowing that their restrictions end: the down migration of `AddSignalCatalog` refuses while any entry exists, archived ones included, and removes the `Signals.CatalogMode` row only when its value is still `optional`. The next upgrade then backfills every version again.

**Parallel delivery.** A broadcast with many waits of one definition is delivered by several share jobs at once ([capacity](#signal-events) above). Nothing a caller, a receiver, or an instance sees changes except how soon the last delivery runs; the API, the **Signals** page, and webhook events are unchanged, and the **Jobs & incidents** page shows the phase `deliverShare`.

1. Apply `AddSignalDeliveryShares`. It adds `ShareIndex` (default 0) and `ShareCount` (default 1) to `signal_broadcast_jobs`, which changes only the catalog, adds `CK_signal_broadcast_jobs_share`, which scans that table once, and seeds [`Signals.MaxDeliveryJobsPerDefinition`](engine-settings.md#signalsmaxdeliveryjobsperdefinition) (`2`) and [`Signals.MinDeliveriesPerJob`](engine-settings.md#signalsmindeliveriesperjob) (`500`) without overwriting existing rows. Existing links read as share 0 of 1, the whole definition. For a rolling upgrade, create `Signals.MaxDeliveryJobsPerDefinition` with the value `1` before this step; the seed then keeps it, and nothing is split until you raise it.
2. Upgrade every API and Worker replica to the same release. Mixed replicas are unsupported: a Worker without this release runs each share job as a job for the whole definition, so the jobs meet on the same instances and waste work, and its lost-lease statement fails every pending delivery of the definition. No delivery ends twice, because each delivery locks its row and checks that it is still pending.
3. Check that at least one Worker has share slots, and size `FlowbitWorker:SignalShareConcurrency` and `Signals.MaxDeliveryJobsPerDefinition` together. A deployment whose Workers all have `SignalShareConcurrency` 0 never delivers a split broadcast.
4. Move alerts for large broadcasts from the queue gauges to the signal gauges. `flowbit.worker.queue.runnable.depth`, `flowbit.worker.queue.oldest.age`, the `flowbit.worker.queue.lag` histogram, the runnable count of `GET /api/jobs/statistics`, and retention's overload check leave share jobs out, because a Worker holds them back on purpose while its share slots are busy. `flowbit.signals.deliveries.pending`, `flowbit.signals.broadcasts.oldest_open.age`, and `flowbit.worker.jobs.signal_share.active` show that work ([signals and actions](#signals-and-actions)).
5. To roll the binaries back, set `Signals.MaxDeliveryJobsPerDefinition` to `1`, and let split broadcasts finish or cancel them. The down migration refuses while a share job is not finished, because the older statements would fail a whole definition's deliveries for one lost share, and removes each seeded setting only when its value is still the seeded one. A share job with an open incident counts as not finished: retry the incident on **Jobs & incidents** while a Worker of this release with a share slot runs, and the job completes once nothing of its share is pending.

**Recipient cap.** The hard cap of `Signals.MaxSubscriptionsPerBroadcast` rises from 100,000 to 250,000; its default stays 10,000. Apply `RaiseSignalBroadcastRecipientCap` before any replica of this release starts, because a throw above 100,000 fails the older database check. It replaces `CK_signal_broadcasts_counts`, which scans `signal_broadcasts` once, and rewrites the setting's seeded description. Raise the setting only for the broadcasts that need it, with splitting on, and read [what such a broadcast costs](#the-signal-recipient-cap) first. To roll back, lower the setting to at most 100,000 and let larger broadcasts finish and be removed: the down migration refuses while a broadcast has more than 100,000 deliveries.

## Call activity rollout

A call crosses instances through durable jobs, so it needs Workers and matching binaries everywhere. A legacy API ignores the `callOnly` start restriction, the call fence, and the abandon hook, and a legacy Worker treats an unknown job kind as an async continuation. Mixed call-aware and legacy replicas are therefore unsupported once a call node or `callOnly: true` has been published. Definitions without these features remain valid.

1. Back up the database.
2. Freeze API and UI authoring, import, publication, and default selection of definitions that use `callActivity` or `callOnly: true`. Enforce this operationally until every replica is upgraded: an old API can drop `callOnly` before validating, so the new gate alone cannot protect requests routed to it.
3. Set `WorkflowDurableProcessing:PublicationEnabled` to false on the API, because the checked-in value is true. This also holds back other durable definitions during the rollout, while already-published work keeps running.
4. Apply the additive migration.
5. Upgrade every API and Worker replica and the matching editor assets, with identical `WorkflowCallActivities` values. Refresh open authoring tabs so an old editor cannot strip the new fields.
6. Verify Worker health, then confirm the gate refuses both a call node and a call-only start while allowing drafts.
7. Lift the freeze, set the gate to true, restart the APIs, publish and default the child, then publish and start the parent.

**Admission and capacity.** A call that passes its input, depth, and capacity checks reserves one slot until it settles. A call blocked before admission holds no slot and has an open incident; retrying repeats admission, so it can succeed once capacity frees up. An admitted retry reuses its slot. `MaxOpenInvocationsPerRoot` is a soft threshold, not an exact quota: at most `C × M` reservations can exist with `C` simultaneous admission transactions for a root and a limit of `M`, and when all `C` observe the same count `N` the bound is `N + C × (M − N)`. For example, `M = 4`, `N = 3`, and `C = 3` can reach six. Lowering a limit blocks new admissions above it without revoking reservations or cancelling work. It never shortens the ancestry check on existing descendants, which follows persisted depth up to the supported maximum of 32.

**Cancellation lag.** Cancelling a parent settles its calls immediately and fences every descendant, so commands on them return `409`. The descendants become terminal only when their `callCancel` jobs run: normally moments later, longer with a backlog, and not at all while Workers are stopped. Until then their tasks stay visible. A job that exhausts its retries opens an incident, and the child stays fenced until an operator retries it or cancels the child, which also closes the incident. Cancellation does not undo external effects, and an in-flight REST request cannot be recalled, though its late result is fenced out.

**Rollback.** Before any call data exists, the down migration can run. Afterwards it refuses, and rollback means a forward repair or a database restore, because dropping these tables would cut live parents from their children.

**Retention.** The invocation row stays for the instance's lifetime as the relationship. Captured values become eligible under the existing `workflowHistory` policy after settlement, aged from the parent's terminal time, so there is no new category. Open call jobs, undelivered results, and referenced definitions are not removed.

## Cron timer starts

A timer start can run on a [cron schedule](node-reference.md#cron-schedules) in an IANA time zone. The API validates the expression and zone when a definition is saved; the Worker calculates each occurrence with the pinned Cronos 0.13.0 package and its host's time-zone data, saves it as a UTC instant, and fires it through the existing timer-start subscription and queue. No new job kind, table, or external scheduler is involved.

**Rollout.** Workers released before this feature cannot read cron, and the schema gate only warns a Worker about newer migrations, so this order is the guard:

1. Apply `AddCronTimerSchedules` and `ValidateCronTimerScheduleConstraints`. The first adds `timer_subscriptions."ScheduleTimeZone"` and the constraints `NOT VALID` in one transaction, which needs no table scan. The second validates each constraint in its own statement outside a transaction. Validation takes a lock that lets reads and writes continue, so running Workers keep firing timers while it scans; existing rows satisfy the constraints. If validation stops partway, for example at a `statement_timeout` or a killed deployment, apply the migrations again: validating a constraint that is already valid changes nothing, and the second migration is recorded only when all three are valid.
2. Upgrade every API, UI, and Worker replica to the same release. Refresh open authoring tabs, because an older editor drops `cron` and `timeZone`.
3. Confirm that every API and Worker host resolves the zones you will use, with compatible time-zone data, as described below.
4. Only then save, publish, or set as default a definition with a cron timer start.

**If the order is broken.** An older Worker that leads timer-start reconciliation fails the whole pass while a cron default awaits its first activation, which stalls timer-start activation and missing-job repair for every family on the passes it leads; upgrading that Worker clears it. An older Worker that leases a cron occurrence starts the instance and then completes the subscription, which the database refuses (`CK_timer_subscriptions_cron_not_completed`): the start rolls back, the job retries, and then it opens an incident. Retry that incident once every Worker is upgraded. The constraint equally stops a defect from ending a cron schedule after one firing.

**Time-zone data and the calculator.** Each API host checks zones against its own data when saving, and each Worker calculates occurrences with its own. Keep them on one operating-system image: the provided `noble` images include the IANA data, and Windows hosts map IANA ids through ICU, where the suggestion list can be incomplete. A due time already saved never moves when zone rules change; occurrences calculated afterwards use the Worker's new data. A zone a Worker cannot resolve fails visibly; nothing falls back to UTC. Previews use the API's data and promise nothing about Worker timing.

**Misfires and downtime.** With `* * * * *`, an occurrence stored for 08:00 still runs when the Worker reaches it at exactly 08:01:00; at 08:01:00.001 it is a misfire that starts nothing, and the schedule moves to 08:02, skipping the 08:01 occurrence. A Worker that was stopped for days resumes with the first occurrence after its current time, in one lookup; missed runs are never replayed. Each run starts a new instance even if earlier ones are open.

**Failures.** A cron timer start whose first occurrence cannot be calculated, because the Worker cannot resolve its zone or finds no occurrence within 36,525 days, keeps a paused subscription with its expression and zone and a `timer_schedule_failed` incident. A failure to calculate the next occurrence while firing rolls back the instance, the successor, and the job completion together, so no start commits without its successor; the job retries and then opens a `job_execution_failed` incident. A later retry checks lateness again and may skip that occurrence.

**Rollback.** Before rolling back binaries, make a version without a cron timer start the default of each affected family, or unpublish or delete the cron versions, so their schedules and queued jobs are retired through supported operations. The down migration also refuses while any cron subscription row remains, cancelled ones included, and never deletes history or strips zones to pass. Retiring a schedule cancels its row but keeps it; only deleting the version removes the row, and a version that has started instances cannot be deleted. To roll the schema back past such a version, restore a compatible backup.

## Lifecycle webhooks

Lifecycle webhooks send committed instance, task, delegation, incident, and signal broadcast events to external receivers. Settings administrators manage subscriptions in the [UI](ui-guide.md#lifecycle-webhooks) or [API](api-guide.md#lifecycle-webhooks); receivers follow the [developer guide](developer-guide.md#lifecycle-webhooks). Three independent controls govern it:

| Control | Where | Effect |
| --- | --- | --- |
| Capture switch | Protected `Webhooks.CaptureEnabled` row in `flowbit.engine_settings`; edit through Engine settings/API or `flowbit.set_lifecycle_event_capture` | Whether database triggers record events. Off on fresh installs. Only canonical `true`/`false` values are stored; deletion is refused. Changes affect subsequent committed transitions without a process restart. |
| `Webhooks:DeliveryEnabled` | Each Worker | Whether that Worker sends requests. Off by default. Fanout, lease recovery, and archive settlement keep running while it is off. |
| Subscription state | Webhooks page or API | Whether a subscription matches new events. |

The webhook catalog reports the capture row's latest edit time/actor as `changedAt`/`changedBy`. API same-value or description-only saves update that metadata; only Boolean toggles create management audit entries. The SQL helper keeps unchanged calls as no-ops and advances timestamps monotonically on a toggle. For direct database operations, use this helper with the actual operator identity.

### How capture works

Deferred constraint triggers on `workflow_instances`, `user_tasks`, `workflow_incidents`, `user_delegations`, and `signal_broadcasts` run at commit, in the order the rows changed, and record each event that matches at least one active subscription in `lifecycle_events`. A failure there fails the source commit; a receiver failure happens later in the Worker and can never fail it. A transition with no matching subscription writes nothing, so a deployment without subscriptions pays one switch read and one subscription query per qualifying change. Capture takes no row locks and reads subscriptions without waiting on management or dispatch.

Data-repair scripts that change those five tables and must not announce their changes run `SET LOCAL flowbit.lifecycle_events = 'off';` inside their transaction. Repair migrations do the same unless they deliberately announce their changes.

### Configuration

| `Webhooks` option | Default | Meaning |
| --- | ---: | --- |
| `DeliveryEnabled` | `false` | Worker only: send requests. |
| `MaxConcurrentSends` | 16 | Worker HTTP sends in flight, separate from workflow-job slots. Each subscription is further limited by its own concurrency (default 4, at most 16), enforced in PostgreSQL across Workers. |
| `FanoutBatchSize` | 100 | Events turned into deliveries per transaction. |
| `PollSeconds` | 5 | Authoritative polling interval; `flowbit_lifecycle_events` notifications are wakeup hints. |
| `HttpTimeoutSeconds` | 15 | Total time for DNS, connection, TLS, and response headers. |
| `LeaseSeconds` / `HeartbeatSeconds` | 60 / 15 | Delivery lease and its renewal. A lost lease cancels the local request. |
| `MaxResponseHeaderKilobytes` | 16 | Larger response headers fail the attempt. Response bodies are never read. |
| `ConnectionLifetimeSeconds` | 120 | Pooled HTTP connection lifetime; addresses are re-checked on every new connection. |
| `ConnectionPoolSize` | 20 (API: 4) | The webhook queue's own PostgreSQL pool, at least 4. A sending Worker needs one connection per concurrent send for its short prepare, heartbeat, and finalize transactions, plus four for the notification listener, fanout, acquisition, and key-ring reads; below `MaxConcurrentSends` + 4 it logs a startup warning, because a result that cannot be saved in time is sent again. Sends never hold a connection during HTTP. Add the pool to each API and Worker replica's connection budget. |
| `Network:AllowedHosts` | `[]` | `host` or `host:port` entries the operator trusts: they may use a port other than 443 and resolve to private addresses. Subscription administrators cannot change this policy. |
| `Network:AllowedCidrs` | `[]` | Address ranges any receiver may use, for internal HTTPS receivers. |
| `Network:AllowLoopbackHttp` | `false` | Lets local fixtures use their own `http://127.0.0.1` receiver. Startup refuses it outside Development. |
| `KeyProtection:CertificatePath` / `CertificatePassword` | none | PKCS#12 certificate with a private key that wraps the webhook key ring. Required on the API and every Worker. |
| `KeyProtection:PreviousCertificates` | `[]` | `{ "Path", "Password" }` entries for earlier certificates, so keys wrapped before a certificate change still unwrap. |

**Destinations.** Subscriptions save only absolute HTTPS URLs on port 443 (or an allowlisted host and port) without user information or fragments. Every new connection resolves the host itself, refuses loopback, private, link-local, metadata, multicast, and other non-public addresses unless allowlisted, including IPv4-mapped and other alternate IPv6 forms, and connects to a checked address while keeping the hostname for TLS and SNI. Redirects, proxies, cookies, and credentials are never used. Logs, metrics, and audit entries carry only the destination's scheme, host, and port: the path and query can contain a receiver token.

### Signing keys and the key ring

Subscriber secrets are protected with ASP.NET Data Protection under the application name `Flowbit.Webhooks`. Its key ring is stored in `flowbit.webhook_data_protection_keys`, so the API (which creates and rotates secrets) and the Workers (which sign) share it without a shared volume. Every ring key is wrapped with the configured certificate, so database backups contain only wrapped keys. There is no fallback to machine-local or ephemeral keys. Key protection is unavailable on a host without a usable certificate, and on a host whose certificates cannot unwrap every key in the ring: there create, rotate, test, resume, and retry return `503` with the reason, and the Worker sends nothing and, when delivery is enabled, reports `Degraded` readiness and logs the reason in its health check's warning. A delivery whose own secret cannot be decrypted even after the ring is reloaded fails with `signing_unavailable`. Revoke that subscription's previous key if it has one, rotate its secret with no overlap, then retry the delivery: a rotation with an overlap keeps the unreadable key in use, and deliveries keep failing.

Create a certificate for each environment and give only the API and Worker read access to it. PowerShell:

```powershell
New-Item -ItemType Directory -Force dev/webhooks | Out-Null
$certificate = New-SelfSignedCertificate -Subject "CN=Flowbit webhook key ring" -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy Exportable -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(5)
Export-PfxCertificate -Cert $certificate -FilePath dev/webhooks/webhook-keys.pfx -Password (ConvertTo-SecureString "flowbit-local-webhooks" -AsPlainText -Force) | Out-Null
Remove-Item "Cert:\CurrentUser\My\$($certificate.Thumbprint)"
```

Bash:

```bash
mkdir -p dev/webhooks
openssl req -x509 -newkey rsa:3072 -sha256 -days 1825 -nodes -subj "/CN=Flowbit webhook key ring" -keyout dev/webhooks/webhook-keys.key -out dev/webhooks/webhook-keys.crt
openssl pkcs12 -export -inkey dev/webhooks/webhook-keys.key -in dev/webhooks/webhook-keys.crt -out dev/webhooks/webhook-keys.pfx -passout pass:flowbit-local-webhooks
rm dev/webhooks/webhook-keys.key dev/webhooks/webhook-keys.crt
```

`.pfx` files are ignored by Git, and the repository includes the `dev/webhooks` folder, so Docker never creates it with another owner. **Back up the certificate with the database and keep it across restores and upgrades.** Data Protection rotates its own ring keys automatically; that is separate from rotating a subscriber's secret.

**Restoring a backup.** A database restored with its certificate works on another host and operating system: the subscriptions, their keys, and their outstanding deliveries come back, and receivers verify the restored stack's requests with the secrets they already hold. The certificate may live at another path. As soon as a Worker with delivery on starts, the restored copy sends the backup's pending deliveries to the backup's receivers, signed with their production secrets. Before restoring into a test or staging copy, keep `Webhooks:DeliveryEnabled` off on its Workers. Then archive its subscriptions, or point them at test receivers and discard their outstanding deliveries, before you turn delivery on.

**Changing certificates.** Configure the new certificate as `CertificatePath` and the old one under `PreviousCertificates` on every API and Worker. A change does not re-wrap the key ring. Data Protection wraps a ring key once, when it creates it, and creates the next only as the current one nears its expiry, 90 days after its creation by default. Every key that exists at the change therefore stays wrapped by the old certificate, and so do the secrets created after the change, until the next key appears. Keep the old certificate under `PreviousCertificates` while any row it wrapped remains. A host without it is unavailable. Flowbit cannot re-wrap rows, and deleting them makes every secret they protect unreadable, which is the certificate-loss procedure below.

Each row of `flowbit.webhook_data_protection_keys` embeds the certificate that wrapped it. To see which rows a certificate wrapped, compare fingerprints. SQL:

```sql
SELECT "Id", "FriendlyName",
       encode(sha256(decode(substring("Xml" from '<X509Certificate>([^<]*)</X509Certificate>'), 'base64')), 'hex') AS certificate_sha256
FROM flowbit.webhook_data_protection_keys ORDER BY "Id";
```

PowerShell:

```powershell
$certificate = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2((Resolve-Path dev/webhooks/webhook-keys.pfx), "flowbit-local-webhooks")
[System.BitConverter]::ToString([System.Security.Cryptography.SHA256]::Create().ComputeHash($certificate.RawData)).Replace('-', '').ToLowerInvariant()
```

Bash:

```bash
openssl pkcs12 -in dev/webhooks/webhook-keys.pfx -nokeys -passin pass:flowbit-local-webhooks | openssl x509 -outform der | sha256sum
```

OpenSSL 3 may need `-legacy` on `openssl pkcs12` for a file exported with an older algorithm.

**If the certificate is lost**, every subscriber secret is unrecoverable, and Flowbit never generates replacement secrets. Hosts stay unavailable while the ring holds keys that no configured certificate can unwrap. Recover in this order, because the hosts notice deleted ring rows within seconds, without a restart. From then on a Worker with delivery on fails every pending delivery of an active subscription with `signing_unavailable` at once:

1. Set `Webhooks:DeliveryEnabled=false` on every Worker and restart it. Captured events then keep their deliveries pending. A Worker whose delivery is off reports `Healthy` readiness even while key protection is unavailable; the `503` of a create or test still names the problem. Pausing subscriptions also holds their deliveries, but a paused subscription captures nothing new.
2. Configure a new certificate as `CertificatePath` on every API and Worker, keeping any earlier certificate you still have under `PreviousCertificates`, and restart them.
3. Back up the database, then delete the ring keys the lost certificate wrapped; their certificate fingerprints show which they are. When it was the only certificate, that is every row: `DELETE FROM flowbit.webhook_data_protection_keys;`
4. For every subscription, rotate its secret with no overlap, `"overlapSeconds": 0`, and reconfigure its receiver with the new secret. No restart is needed after the delete; the first rotation creates the new ring key. A subscription that still has a previous key in its overlap refuses the rotation with `409` until you revoke that key (`revoke-previous-secret`). Do not keep an overlap: the old key stays `previous`, and every delivery fails with `signing_unavailable` until it is revoked or its overlap ends. The **Rotate secret** form on the Webhooks page starts at an overlap of 3600; enter 0.
5. Set `Webhooks:DeliveryEnabled=true` again and restart the Workers; resume any subscription you paused. The deliveries held since step 1 are then sent, signed with the new secrets. Deliveries that failed with `signing_unavailable`, because delivery was on when the rows were deleted, need a bulk retry for each subscription. Each request retries up to 1,000; repeat it while `hasMore` is `true`.

### Rollout

1. For a fresh installation, apply the migration chain, including `AddOutboundLifecycleWebhooks` and `ConsolidateLifecycleCaptureSettings`, with capture and delivery off. It creates the tables, functions, and triggers; `CREATE TRIGGER` briefly blocks writes to the four source tables, so use the normal migration window. There is no historical backfill.
2. Configure the certificate and network policy on every API and Worker; update Compose, environment, or mounts. Back up the database and the certificate.
3. Deploy matching API, Worker, and UI versions. The Worker's schema gate waits for required migrations. Do not run older binaries after capture consolidation; they query the removed table.
4. Create a paused subscription for a test receiver, send a test event with delivery enabled on one Worker, and activate the subscription. Then choose **Enabled** (`true`) for `Webhooks.CaptureEnabled` in Engine settings or use the SQL helper below. Capture applies to transitions committed after the setting transaction commits:

   ```sql
   SELECT flowbit.set_lifecycle_event_capture(true, 'operator@example.com');
   ```

5. Verify a real lifecycle event, signatures, deduplication, retries, backoff, bulk recovery, backlog, and the retention preview before production subscriptions are activated.

**Existing-database capture consolidation.** `ConsolidateLifecycleCaptureSettings` adds nullable `CreatedBy`/`UpdatedBy` to `engine_settings`, imports the capture row, replaces its SQL functions, and drops `lifecycle_event_capture_state` without a compatibility view. Back up first, stop all API and Worker writers, apply the migration, deploy matching API/UI/Worker versions, then restart and verify `Webhooks.CaptureEnabled`, the webhook catalog, and Worker metrics before resuming traffic. Mixed old/new versions are unsupported; an older Worker accepting a newer schema does not make its removed-table queries compatible. The migration rejects an existing canonical or equivalent capture key with a diagnostic; resolve that collision deliberately before retrying rather than overwriting it.

The import preserves the old Boolean and last operator/time. Both initial timestamps use the old `ChangedAt` because the original creation time is unknown; `CreatedBy` remains null. Other existing engine rows also retain null actors. New authenticated writes populate attribution.

**Rollback.** Disabling delivery (`Webhooks:DeliveryEnabled=false`) keeps captured work and keys. An application rollback across consolidation requires stopping writers and coordinating the schema downgrade: its Down migration reconstructs the current capture switch and original functions, but removes all engine-setting actor columns and their data. Restore older binaries only after that downgrade. Do not use the original webhook feature's destructive Down migration as routine rollback for retained or pending data.

**Emergency stop.** For a receiver outage, pause the subscription or disable delivery: captured work is preserved. Turn capture off only for a trigger defect, because transitions committed while it is off are never recorded:

```sql
SELECT flowbit.set_lifecycle_event_capture(false, 'operator@example.com');
```

### Signal broadcast events

`AddSignalBroadcastLifecycleEvents` adds `signalBroadcast.completed`, `signalBroadcast.completedWithIssues`, and `signalBroadcast.cancelled`, captured when a [signal broadcast](#signal-events) finishes. Every writer of a broadcast's status is covered without application code: a delivery job's recount, a throw that reaches nothing, a cancel, a retry, and the reconciliation of a delivery job that lost its last lease. Fanout and delivery treat the new types as any other. `AddSignalBroadcastExpiry` replaces the capture function to add a fourth type, `signalBroadcast.expired`, raised by the transaction that finishes an expired broadcast: a settle by a delivery job or the expiry sweep, the lost-lease reconciliation, or a recount. The three earlier bodies do not change, and the fourth adds `expiredCount`; follow its [rollout](#signal-events) and add the type to subscriptions before callers send `expiresAfter`. A broadcast that expires with failed deliveries raises only `signalBroadcast.expired`, so alerting subscribes to both it and `signalBroadcast.completedWithIssues`.

1. Apply `AddSignalBroadcastLifecycleEvents`. Creating its triggers blocks writes to `signal_broadcasts` for a moment. Nothing is captured yet, because no subscription lists a new type.
2. Upgrade every API and UI replica. An API replica without this release refuses the new types with `400`, and a UI without it does not offer them. Workers deliver the new events with or without this release; upgrade them with the rest.
3. Add the types to subscriptions. Capture starts with the first broadcast that finishes after the edit commits; nothing is backfilled.
4. To roll the binaries back, nothing must be stopped: the triggers keep capturing for subscriptions that list the types, and Workers keep delivering. A UI without this release drops the new types from a subscription when it saves an edit of it.

A deployment that upgrades its binaries before the migration offers the types and captures nothing until the migration is applied. The capture switch, `Webhooks.CaptureEnabled`, stops broadcast events with every other event.

A deployment whose subscriptions list none of the new types pays one gate read for each finished broadcast and writes nothing; a matching subscription adds one read of the broadcast, one insert, and one notification to the transaction that finishes it, which already holds that broadcast's row lock. The function reads no payload and takes no lock.

**A broadcast that stays open raises nothing.** A broadcast stays `delivering` while one of its delivery jobs waits in an incident other than a lost lease, and no broadcast event announces that. Receivers that must hear of every problem also subscribe to `incident.opened`.

**Recovering from a capture defect.** A failure in `capture_signal_broadcast_lifecycle()` fails the commit that finishes the broadcast, as for every capture trigger: the recount's job retries and then opens an incident, and the broadcast stays `delivering` with every delivery finished. Such broadcasts count against `Signals.MaxOpenBroadcasts` or `Signals.MaxOpenWorkflowBroadcasts` until throws are refused, a workflow's throw that reaches nothing fails its step, and retention never removes them. To recover:

1. Turn capture off with the emergency stop below. Finishes committed while it is off raise no event.
2. Retry the incidents of the `signalBroadcastDeliver` jobs. Each job runs again, finds nothing pending, and recounts, which finishes its broadcast.
3. Fix forward, then turn capture back on.

### Monitoring and runbooks

The Worker's `/metrics` adds `flowbit_webhooks_capture_enabled`, `flowbit_webhooks_fanout_pending`, `flowbit_webhooks_fanout_oldest_age_seconds`, `flowbit_webhooks_queue_depth{state}`, `flowbit_webhooks_queue_oldest_due_age_seconds`, `flowbit_webhooks_subscriptions_backing_off`, `flowbit_webhooks_subscriptions_paused`, `flowbit_webhooks_sends_in_flight`, `flowbit_webhooks_attempts_total{outcome}`, `flowbit_webhooks_automatic_pauses_total{reason}`, `flowbit_webhooks_leases_recovered_total`, `flowbit_webhooks_archive_discarded_total`, `flowbit_webhooks_loop_failures_total`, and the `flowbit_webhooks_send_duration_seconds` summary; the `Flowbit.Webhooks` meter carries the same measurements. Labels are bounded codes, never ids, URLs, or actors. Logs name event and delivery ids, never payloads, URLs beyond their origin, signatures, or keys.

| Symptom | Action |
| --- | --- |
| Deliveries stay pending | Check `capture_enabled`, a Worker with delivery enabled, `fanout_pending`, and readiness. A paused subscription holds its work; only tests are sent while paused. |
| Growing backlog for one subscription | Check `subscriptions_backing_off` and the subscription's health on the Webhooks page. Backoff holds its queue without spending attempts; fix the receiver, or pause the subscription. Lower its concurrency if the receiver is overloaded. |
| A subscription paused itself | `receiverGone` means the receiver answered `410`; `receiverUnavailable` means 72 hours of continuous backoff whose probes kept failing. A backoff that went more than an hour without a probe, for example because its queue emptied, starts again at the next failure instead. Fix the receiver, resume, then retry failed deliveries in bulk. Nothing is backfilled for the paused period. |
| Many failed deliveries | Filter by failure code. Correct the cause, then retry in bulk, or discard what the receiver no longer needs. Failed deliveries are kept until retried or discarded. |
| Readiness `Degraded` with key protection | Read the reason in the Worker's log (the `webhooks` health check's warning) or in the `503` of a create or test. Restore the certificate configuration on that host. Putting the right file back at the configured path is enough: hosts recover within seconds without a restart. When the reason says the ring cannot be unwrapped, add the earlier certificate under `PreviousCertificates`. If the certificate is lost, follow the recovery steps above. |
| A trigger defect blocks commits | Turn capture off (emergency stop above), fix forward, then turn it back on. Transitions committed meanwhile are not recorded. |
| `lifecycle_events` or deliveries grow | Configure the `webhookDeliveries` and `lifecycleEvents` [retention](#retention-and-backup) categories. Audit entries, subscription revisions, and the key ring are kept indefinitely in this release; include them in sizing. |

## Worker operation

The Worker claims available queue rows using PostgreSQL `FOR UPDATE SKIP LOCKED`: concurrent workers skip rows another claiming transaction has locked. Those short row locks establish persisted leases; the Worker then uses lease generations and activation fences throughout execution. Multiple replicas can process independent work while instance transitions remain serialized where required.

| `FlowbitWorker` option | Default | Operational meaning |
| --- | ---: | --- |
| `MaxConcurrency` | 8 | Total dispatcher slots. |
| `ActivityConcurrency` | 6 | The most activity jobs at once: script and service tasks, signal deliveries, and batch jobs. The defaults leave two slots that only timer and other control jobs use. |
| `GuaranteedActivityConcurrency` | 3 | How many activity jobs the Worker starts ahead of timer and control jobs: from 0 to `ActivityConcurrency`; unset, half of `ActivityConcurrency`, rounded up. While fewer activity jobs run than this, a free slot goes to a due activity job first; otherwise control jobs come first. It holds no slot empty: with no activity job due, control jobs take every free slot. 0 puts control jobs first always, as before the option existed. The start line logs the value. See [sizing the Worker's slots](#sizing-the-workers-slots). |
| `SignalShareConcurrency` | 2 | How many share jobs of [split signal broadcasts](#signal-events) this Worker runs at once, inside its activity slots: from 0 to `ActivityConcurrency`; unset, 2, the default number of jobs of one split definition, or two fewer than `ActivityConcurrency` when that is less, and never below 1 unless `ActivityConcurrency` is 0. Raise it with `Signals.MaxDeliveryJobsPerDefinition` ([measurements](#one-large-signal-broadcast)). Every other job, the delivery jobs of small broadcasts included, ignores it, and timers keep their control slots. Share jobs count as activity jobs toward `GuaranteedActivityConcurrency`. A Worker with 0 leases no share job and is not woken by one; a deployment in which every Worker has 0 never delivers a split broadcast. The start line logs the value. |
| `BatchSize` | 32 | Maximum queue acquisition batch. |
| `MaxPerInstance` | 4 | Per-instance activity concurrency bound. |
| `LeaseSeconds` | 60 | Job ownership duration. |
| `HeartbeatSeconds` | 20 | Renewal interval; must be less than half the lease. |
| `LeaseCheckMilliseconds` | 1000 | Local lease check frequency. |
| `HeartbeatCommandTimeoutMilliseconds` | 2000 | Bounded renewal command timeout; validation reserves time for retry before expiry. |
| `PollMilliseconds` | 1000 | Authoritative queue polling interval. PostgreSQL notifications are wake-up hints, and a finished job refills its slot without waiting for the next poll. |
| `IdleBackoffMilliseconds` | 5000 | Idle backoff bound; persisted due/lease deadlines can shorten it. |
| `SignalExpirySweepSeconds` | 5 | How often, from 1 to 3,600 seconds, each Worker settles up to 20 [signal broadcasts past their expiry](#signal-events) whose delivery job is not running. Each pass reads the database's clock once and claims each broadcast with `SKIP LOCKED`, so replicas never wait for each other; a failed pass logs a warning and the next one runs. |
| `TimerStartReconcileSeconds` / `TimerStartReconcileBatchSize` | 1 / 100 | Reconcile bounded batches of workflow families whose published default has a timer start, or that still own an open timer-start subscription, under a PostgreSQL advisory leader. Each Worker checks an immutable default version for timer starts once; later passes read only key columns. |
| `ShutdownDrainSeconds` | 30 | Graceful drain: stopping ends acquisition while running jobs keep their leases and may finish. Jobs still running afterward are cancelled and their leases released for immediate recovery. The host shutdown timeout adds ten seconds; allow the process supervisor at least that much stop time. |
| `HealthListenUrl` | `http://0.0.0.0:8081` | Unauthenticated operational listener. Bind deliberately. |

Worker option validation rejects inconsistent or out-of-range values at startup. Its runtime connection pool is capped at **the larger of 16 and `MaxConcurrency` + 8 connections per process**, and never exceeds the configured `Maximum Pool Size`. A configured maximum below `MaxConcurrency` + 8 logs a startup warning, because lease checks can then time out under load. Retention uses a separate pool capped at two, and [webhooks](#lifecycle-webhooks) a separate pool of `Webhooks:ConnectionPoolSize` (default 20). Size PostgreSQL connection capacity for every API/Worker replica and administrative connection, not just the dispatcher slot count.

External HTTP effects have **at-least-once** semantics. Retries may repeat a call after failure or lease loss; use the stable job ID as the remote service's idempotency key. Variable-version conflicts prevent silent overwrite and can open incidents. A timed-out caller, cancelled host, or database rollback cannot undo a remote side effect.

A captured result is the invocation boundary. If finalizing it fails unexpectedly, the Worker keeps the result and retries finalization after a five-second, database-timed delay without repeating the external call. `flowbit_worker_finalization_retries_total` counts these retries; a steadily rising value indicates a persistent finalization defect to investigate in the Worker logs.

### Sizing the Worker's slots

A Worker runs two classes of jobs. *Control* jobs are timer firings and other short engine steps. *Activity* jobs are script and service tasks, signal deliveries, and batch jobs: they run authored code or wait for another system, so one can hold its slot for a long time. Three options divide the slots between them.

| Slots | At the defaults | What runs there |
| --- | ---: | --- |
| `MaxConcurrency` minus `ActivityConcurrency` | 2 | Control jobs only. |
| `GuaranteedActivityConcurrency` | 3 | A due activity job first; a control job when no activity job is due. |
| The other slots of `ActivityConcurrency` | 3 | A due control job first; an activity job when no control job is due. |

- **Under a backlog of both classes** a Worker at its defaults runs three activity jobs and five control jobs. Before the option existed it ran eight control jobs, and scripts, service calls, and signal deliveries waited until the timers had drained.
- **No slot is held empty.** The guaranteed slots run control jobs while no activity job is due, and the other way round.
- **To put timers first again,** set `GuaranteedActivityConcurrency` to 0.

Read the wait of each class from the Worker's `/metrics` before changing an option:

| Series | What it tells |
| --- | --- |
| `flowbit_worker_control_queue_lag_seconds` and `flowbit_worker_activity_queue_lag_seconds` | How long jobs of each class waited after their due time: the sum divided by the count over an interval is the mean wait. Share jobs of split broadcasts are left out. |
| `flowbit_worker_queue_runnable_control_depth` and `flowbit_worker_queue_runnable_activity_depth` | The jobs of each class that are due now, sampled every five seconds. |
| `flowbit_worker_jobs_active` and `flowbit_worker_jobs_activity_active` | The slots that run a job now, and how many of them run an activity job. |
| `flowbit_worker_acquisition_duration_seconds` and `flowbit_worker_acquisition_empty_total` | The Worker leases jobs in rounds, one at a time. The sum divided by the count is the time of a round; the counter is the rounds that leased nothing. |

| What you see | What to change |
| --- | --- |
| Activity jobs wait, control jobs start on time, and the activity slots in use stay at the guaranteed number | Raise `GuaranteedActivityConcurrency`, or add a Worker. |
| Timers wait and activity jobs start on time | Lower `GuaranteedActivityConcurrency`, or raise `MaxConcurrency` alone, which adds slots that only control jobs use. |
| Both classes wait and every slot runs a job | The Worker is short of slots. Raise `MaxConcurrency` and `ActivityConcurrency` together if the database has processors to spare; otherwise add a Worker on another machine. |
| Both classes wait and slots are free | The database or the Worker's machine is the limit, not the slots; more slots will not help. See [timers, signals, and the Worker](#timers-signals-and-the-worker). |
| Service tasks call a slow service | Each call holds an activity slot until it answers. Size `ActivityConcurrency` for the calls in flight; see [REST service tasks](#rest-service-tasks). |
| Scripts start late beside a large signal broadcast | A split broadcast's share jobs count as activity jobs, so they can hold `SignalShareConcurrency` of the guaranteed slots while it delivers. Raise `GuaranteedActivityConcurrency` by that number. |

Each Worker applies its own options. The connection rule above does not change with them, because every slot is inside `MaxConcurrency`.

## Capacity planning

PostgreSQL sets most of Flowbit's throughput. Every transition is a short transaction that locks its instance row, so different instances run in parallel while the work inside one instance runs one transaction at a time; see [automatic multi-instance activities](#automatic-multi-instance-activities) for what that means for one large body. Requests are chatty: in the runs below, each HTTP request ran about 20 database transactions, counting every statement outside an explicit transaction as one. Timer firings, signal deliveries, and the tasks the Worker runs are Worker jobs, which need capacity of their own. Size the database first, keep its round trips short, and measure your own hardware and processes with the [lifecycle load test](../Flowbit/tools/LifecycleLoadTest/README.md). The improvements these measurements suggest are proposed in [PERF-01](enhancements/perf-01-throughput-and-worker-capacity.md). The runs of 2026-11-25 and 26 below predate its fixes, the [connection defaults and the gateway index](#connection-defaults-and-the-gateway-index), [reads at scale](#reads-at-scale), and [the Worker's job picking](#the-workers-job-picking), which changed several of their figures.

### Connection defaults and the gateway index

Recorded on 2026-12-07 on the same machine, at commit `9966d78` and with PERF-01's first fixes on top of it: the [database connection defaults](#database-connections) and the index `IX_gateway_executions_InstanceId`. PostgreSQL 17 ran in Docker Desktop at its default configuration with `--shm-size=1g`; the API had `Maximum Pool Size=60`. Each rate is the median of three 3-minute runs of 8 purchase-request users after a warm-up, all three listed.

| Database | Build | Purchase requests per second | **Approve**, p50 / p95 |
| --- | --- | --- | --- |
| Small, fresh | Preparation off | 3.07, 3.27, 3.66 | 397 / 527 ms |
| Small, fresh | Defaults | 4.52, 4.95, 4.94 | 279 / 342 ms |
| About a million completed requests | Before the fixes | 1.36, 1.38, 1.39 | 979 / 1,652 ms |
| About a million completed requests | Index only | 3.61, 3.75, 3.73 | 352 / 443 ms |
| About a million completed requests | Index and defaults | 4.96, 4.72, 4.93 | 283 / 395 ms |

- **Preparation raised throughput by half** on the small database and gave steadier runs. Preparing after 5 uses instead of 2 changed nothing (4.96, 4.95, 4.92). Measured again after many more runs on the same database, the build as it ships ran 4.87, 4.88, 4.87.
- **Open tasks.** On 250,000 open tasks the inboxes took 1.06–1.35 s with JIT off and 3.4–3.9 s with it on, with or without preparation; task management still took 6.4 s. Prepared statements' [generic plans](#database-connections) made a manager's inbox 2.5–17% slower than without preparation and the node-execution search over one day 72% slower, until that search was made to plan each call (0.61 s).
- **History no longer slows transitions.** Before the index, the engine's reads of an instance's gateway executions scanned the whole table, 18,300 times in three runs, and took 95% of the database's time. With it the history database ran as fast as the small one.
- **Worker jobs keep up longer.** With 300 timer users and 8 signal users on one Worker with its default 8 slots, reminder script jobs began 0.58–0.80 s after their due time at the median and about 7 s at p95, against 7.5–9.1 s and 12.7–17.0 s without preparation; signal cases completed 1.06–1.17 per second against 0.24–0.34, and every reminder fired before its task closed. Timer firings began within 0.73 s at p95. The Worker finished about 23 jobs a second, its limit on this machine.
- **132 users at once** (8 purchase-request, 120 timer, 4 signal, `--ramp 0`) completed every case with the API's pool at 60: PostgreSQL saw at most 75 connections, and the timer cases' start request waited up to 5 s at p95 for a pooled connection.
- **Memory.** A warm API connection held 16–18 MB of PostgreSQL memory with preparation and 7.4 MB without. Budget about 10 MB more for each pooled connection when you size PostgreSQL's memory.
- **More statements, each cheaper.** With prepared statements Npgsql resets a pooled connection with seven light statements instead of `DISCARD ALL`, so the database counted about 2,200 statements per purchase request instead of about 920, at about 5% of its execution time.

### Purchase requests on a development machine

Recorded on 2026-11-25 at commit `a367ede` on one Windows machine with 4 logical processors and 32 GB. The API and a Worker ran as Release builds in Development with DevelopmentToken and warning-level logs. PostgreSQL 17 ran in Docker Desktop on the same machine with its default configuration, and the load tool and an idle Compose stack shared the machine too. Every run used the [purchase-request showcase](../examples/showcases/01-purchase-request-approval.json) with 20% of requests going to the board vote. One complete request made about 7.4 writes and 15.2 reads.

| Run | Complete requests per second | **Approve**, p50 / p95 | Host CPU |
| --- | ---: | --- | ---: |
| 8 virtual users, 3 minutes | 3.87 | 363 / 451 ms | 97% |
| 16 virtual users, 3 minutes | 4.13 | 629 / 829 ms | 99% |
| 32 virtual users, 2 minutes | 4.11 | 1.2 / 1.7 s | 99% |
| 16 virtual users with `--no-browse`, 2 minutes | 4.53 | 737 / 936 ms | 99% |
| 16 virtual users with `--starts-only`, 1 minute | 42.9 starts | — | 98% |

- **Saturation.** The machine was saturated from 8 users on: more users left throughput flat and only waited longer. A repeat of the 8-user run with the README's `dotnet run` commands gave 3.63 requests per second. No request failed and no transaction deadlocked in about 5,500 instances.
- **Where the time went.** PostgreSQL used 50–60% of the host's processor time, about 2.2 processors, and the API about 24%, one processor; the Worker used under 1%. On this machine one complete request cost about 0.54 processor-seconds of PostgreSQL and 0.23 of the API.
- **Reads are cheap.** Leaving out the browsing reads raised throughput by about 10%; the writes set the rate.
- **Storage.** A completed request added about 50–54 KB and about 100 rows. `node_executions` was the largest table, at about 1.7 KB a row. A request that only started added about 12 KB.

These runs used a small database: about 5,500 instances and 205 MB, with at most about 2,600 open. Timers and signals, REST service tasks, webhooks, several API and Worker processes, many open tasks, and months of history are covered below.

### Timers, signals, and the Worker

Recorded the same day on the same machine with the load test's timer and signal cases, which its [README](../Flowbit/tools/LifecycleLoadTest/README.md#what-each-case-does) describes, against a fresh database and an API whose pool was capped at 60 connections. Timer firings run on the Worker's `control` queue; script tasks the Worker runs, such as each reminder's, and signal deliveries run on its `activity` queue.

A mixed run of 8 purchase-request users, 120 timer users, and 4 signal users for 3 minutes, with one Worker at its default settings:

- **No failures.** Every case completed, and all 792 reminders fired before their tasks closed.
- **Throughput.** Purchase requests ran at 1.78 per second, against 3.6–3.9 alone, because the Worker's jobs and the timer and signal cases' own requests shared the machine. Timer cases ran at 2.21 per second, about 5 timer firings, and signal cases at 0.54, about 1.24 deliveries. The Worker finished about 9.5 jobs per second.
- **Timers.** Timer jobs began 0.07–0.08 s after their due time at the median and 0.27–0.29 s at p95. The task a timer opens existed 0.34–0.48 s after it was due at the median, 0.65–0.79 s at p95, and 1.6 s at most.
- **Signals.** The task a signal opens existed 0.4–0.45 s after the throw at the median, 1.75–1.95 s at p95, and 4.6 s at most, whether an API throw reached a boundary by business key, a signal end event reached another instance, or a throw started an instance.
- **Where the time went.** PostgreSQL used 42% of the host's processor time, the API 14%, and the Worker 8%; the host was 82% busy.

Timer and signal cases alone, with 8 signal users, to find the Worker's limit:

| Timer users | Worker `MaxConcurrency` / `ActivityConcurrency` | Jobs finished per second | Timer jobs began after due, p50 / p95 | Reminder script jobs began after due, p50 / p95 | Signal throw to task, p50 / p95 |
| ---: | --- | ---: | --- | --- | --- |
| 300 | 8 / 6 (defaults) | 21 | 0.05 / 0.19 s | 6.6 / 8.5 s | 1.2–1.5 / 7.6–8.7 s |
| 300 | 16 / 12 | 21.5 | 0.11 / 0.27 s | 1.5 / 3.5 s | 1.3–1.5 / 3.0–3.5 s |
| 600 | 16 / 12 | 26 | 7.4 / 11.4 s | 127 / 176 s | 0.3–0.6 / 48–178 s |

- **Worker capacity.** One Worker on this machine finished about 21–26 jobs per second, while PostgreSQL used 39–48% of the host. Count one job for each timer firing, each script or service task the Worker runs, and each signal delivery, and keep the expected peak well below what your Workers finish.
- **Activity jobs wait first.** At 21 jobs per second, timer jobs stayed on time while reminder scripts waited 6.6 s at the median, and signal deliveries up to 9 s, with the default 8 slots. Doubling the slots cut the scripts' wait to 1.5 s, though each job then ran longer, about 0.35 s instead of 0.2 s, because the database was busier.
- **Past capacity, work is late, not lost.** With 600 timer users more jobs came due each second than the Worker finished. Timers fired 7–12 seconds late, activity jobs and signal deliveries waited 2–3 minutes, and no case failed; the backlog drained once the load stopped. A task can then close while its reminder scripts are still queued, and its instance completes when they run.
- **Connection pools.** The first mixed run, started before the cap and with all 132 users at once, failed 42 instance starts with `500` (`53300: sorry, too many clients already`) in its first minute. An API connection string without `Maximum Pool Size` lets Npgsql open 100 connections per API process, PostgreSQL's default `max_connections` is also 100, and the Worker needs its own. The Compose stack now gives the API 60, and with that pool the same 132 users completed without an error on 2026-12-07; see [database connections](#database-connections).

### One large signal broadcast

Recorded on 2026-11-26 on the same machine with the load test's [large broadcast](../Flowbit/tools/LifecycleLoadTest/README.md#large-broadcast): 10,000 claims of [signal example 01](../examples/signals/01-signal-catch-policy-change.json) waiting in one family, one API throw to them, and one Worker with 6 activity slots and 4 share slots, the defaults of the time. The runs set `Signals.MaxDeliveryJobsPerDefinition` to 1, 2, or 4; its default became 2 after them. The database already held about 60,000 claims from earlier runs. Each delivery ran about 54 statements, which include the timer boundary each claim cancels. Processor use is in processors of the 4, measured over the delivery; "rest" is everything outside PostgreSQL's container, the Worker, and Docker Desktop's network backend, which carries every statement between the two.

| Build and jobs | Deliveries per second | Time for 10,000 | Busy processors (PostgreSQL / Worker / network / rest) |
| --- | ---: | ---: | --- |
| Before EVENT-04G, one job | 16.4 | 611 s | 1.87 (0.31 / 0.26 / 0.18 / 1.12) |
| Before EVENT-04G, 2 versions, one job each | 31.1 | 321 s | 2.91 (0.58 / 0.43 / 0.26 / 1.64) |
| Before EVENT-04G, 4 versions, one job each | 54.0 | 185 s | 3.66 (1.23 / 0.77 / 0.36 / 1.31) |
| EVENT-04G, `Signals.MaxDeliveryJobsPerDefinition` 1 | 17.0 | 589 s | 1.71 (0.33 / 0.26 / 0.17 / 0.94) |
| EVENT-04G, `Signals.MaxDeliveryJobsPerDefinition` 4 | 52.1 | 192 s | 3.69 (1.24 / 0.78 / 0.36 / 1.31) |

- **One job waits on round trips.** With one job, more than half the machine was idle: each delivery's statements run one after another, so the rate follows the round-trip time between the Worker and PostgreSQL rather than either one's processor. Four share jobs delivered 3.1 times as fast as one and used the machine almost fully; each of the four ran about 190 seconds and began within 0.25 s of its due time. Four jobs in one definition delivered as fast as four definitions with a job each.
- **The throw.** The throw request took 0.16–0.18 s for 10,000 recipients with one job or with four, and the split read no setting more than its one query.
- **What it costs requests.** The same broadcast thrown while 8 purchase-request users ran for 3 minutes, without the browsing reads (`--no-browse`), because the claims delivered earlier left 60,000 tasks without roles in every inbox, and a full inbox page then took 8 seconds:

  | Purchase requests | Per second | **Approve**, p50 / p95 | Broadcast's deliveries per second |
  | --- | ---: | --- | ---: |
  | Alone | 3.95 | 373 / 485 ms | — |
  | During the broadcast with one job | 3.51 | 452 / 583 ms | 14.2 |
  | During the broadcast with 4 share jobs | 2.73 | 579 / 750 ms | 32.0 |

  Four jobs took 22% of the request throughput that remained with one job, and delivered 2.3 times as fast on a saturated machine. The run with 2 share jobs was not made with purchase requests. A deployment whose database has no capacity to spare during large broadcasts keeps the default of 2, or sets 1, which delivers as before the split.
- **What it costs other Worker jobs.** The same broadcast thrown while 120 timer users and 4 signal users ran for 3 minutes, as in [timers, signals, and the Worker](#timers-signals-and-the-worker). The table gives how long after their due time other jobs began, p50 / p95:

  | During the broadcast | Broadcast's deliveries per second | Small signal deliveries | Reminder script jobs | Timer firings |
  | --- | ---: | --- | --- | --- |
  | No broadcast | — | 0.05 / 0.12 s | 0.09 / 1.11 s | 0.02 / 0.11 s |
  | One job | 14.6 | 0.07 / 0.24 s | 0.12 / 0.52 s | 0.03 / 0.14 s |
  | 2 share jobs (the default) | 24.5 | 0.10 / 0.73 s | 0.16 / 1.79 s | 0.05 / 0.17 s |
  | 4 share jobs, Worker with 6 activity slots (the default) | 34.9 | 1.17 / 6.19 s | 2.25 / 8.31 s | 0.07 / 0.27 s |
  | 4 share jobs, Worker with 10 activity slots | 29.6 | 0.26 / 1.96 s | 0.43 / 3.73 s | 0.09 / 0.34 s |

  Timers kept their control slots and stayed on time. Small broadcasts and scripts were not held back by the share cap, but four share jobs left them two of the six activity slots on a database that was then saturated, so they began later: signal cases completed at 0.32 per second against 0.91 without the broadcast. More activity slots removed about two thirds of the wait; the rest came from the database's load. Two share jobs, the default, kept the median delay of other activity jobs under a second, though their p95 still rose. Where other activity jobs must start promptly during large broadcasts, give the Workers more activity slots than share slots plus the activity jobs that run at once, or set `Signals.MaxDeliveryJobsPerDefinition` to 1.
- **The defaults.** `Signals.MaxDeliveryJobsPerDefinition` defaults to 2 because of the table above: two jobs delivered 1.7 times as fast as one while other activity jobs still began well under a second late at the median, and four jobs on a Worker with 6 activity slots delayed them by seconds. `FlowbitWorker:SignalShareConcurrency` defaults to 2 for the same reason: with more share slots, two split definitions delivering at once, such as two large versions of one family, would again put four share jobs on one Worker. Raise both to 4 where the database has processors to spare during large broadcasts, with more activity slots than share slots plus the activity jobs each Worker runs at once.
- **Expect less on a busy database.** Several jobs help only while PostgreSQL and the Worker have processors to spare. A machine that one job keeps busy delivers no faster with more jobs; measure yours before raising `Signals.MaxDeliveryJobsPerDefinition`.

### The signal recipient cap

Recorded on 2026-11-26 on the same machine, before the cap of [`Signals.MaxSubscriptionsPerBroadcast`](engine-settings.md#signalsmaxsubscriptionsperbroadcast) rose from 100,000 to 250,000: the API with the higher cap and no Worker, PostgreSQL 17 at its default memory settings, and 700,000 active subscriptions inserted by SQL in random order beside about 150,000 real ones. They point at no instance, so these runs say nothing about delivery, only about the statements that handle a whole broadcast. Each statement is the code's own: the API requests were timed with `pg_stat_statements`, and the Worker's recount, lost-lease, and settle statements and retention's delete were run in `psql`, rolled back except the delete. Each limit is a third of the 30-second command timeout, except the recount, which runs every two seconds for each share job, and the lost lease of one share, which runs inside a Worker's lease round.

| Statement | 100,000 recipients | 250,000 recipients, two runs | Limit |
| --- | ---: | ---: | ---: |
| Throw to one definition (request; its freeze) | 1.6 s (1.4 s) | 3.3 / 3.5 s (3.1 / 3.2 s) | 10 s |
| Throw to 250 definitions, 500 share jobs at 250,000 | 1.7 s | 4.1 / 4.3 s | 10 s |
| Refused throw: freeze, then delete | 1.6 s | 3.9 / 4.0 s | 10 s |
| Cancel | 1.7 s | 4.9 / 4.3 s | 10 s |
| Settle of an expired broadcast | 1.4 s | 3.9 / 3.8 s | 10 s |
| Retry when every delivery failed | 1.9 s | 5.5 / 5.2 s | 10 s |
| One recount; just after an update of every delivery | 35 ms; up to 95 ms | 81 ms; up to 226 ms | 250 ms |
| Lost lease of one share of four | 0.6 s | 1.5 / 1.5 s | 2 s |
| Lost lease of a job that owns the whole definition | 1.8 s | 5.4 / 4.4 s | 10 s |
| Retention's delete of one finished broadcast | 0.24 s | 0.30 / 0.40 s | 10 s; 5 s timeout |

- **Storage.** A throw of 250,000 wrote about 145 MB of write-ahead log, and the deliveries took about 40 MB of table and 45 MB of index, about 170 and 190 bytes each; a cancel or retry rewrites every row again. At 100,000 a throw wrote about 65 MB.
- **Retention batches.** Retention deletes up to `FlowbitWorker:RetentionBatchSize` (250) broadcasts in one statement, under a 5-second timeout. Two finished broadcasts of 250,000 took 0.7–0.8 s together, so a batch of about a dozen such broadcasts can pass the timeout. Retention then rolls back, pauses, and retries the same batch, so it makes no progress past it. The cap of 100,000 had the same limit at about thirty broadcasts (two took 0.3 s). A deployment that keeps many broadcasts above 100,000 lowers `RetentionBatchSize`.
- **Holding rows.** A throw from a workflow holds the throwing instance for the freeze, 3 s and more at 250,000, and a cancel or settle holds the broadcast's row for its update, so the jobs' recounts and a second cancel wait behind it.

### REST service tasks

Recorded on 2026-11-25 on the same machine with the load test's [REST cases](../Flowbit/tools/LifecycleLoadTest/README.md#rest-cases), one API with 60 connections, and one Worker at its default settings. A stub inside the load tool answered each call after a fixed delay. A REST case is shorter than a purchase request: a start, whose service task calls the stub, then one task.

A service task without `asyncBefore` calls the service inside the start request's transaction:

| Call time | Users | Cases per second | Start request, p50 / p95 | Sessions idle in a transaction, average / most | Host CPU |
| --- | ---: | ---: | --- | --- | ---: |
| 100 ms | 16 | 19.5 | 406 / 624 ms | 7.8 / 15 | 97% |
| 100 ms | 64 | 21.3 | 1.38 / 1.99 s | 21.4 / 43 | 99% |
| 1 s | 16 | 11.8 | 1.14 / 1.22 s | 13.2 / 16 | 68% |
| 1 s | 64 | 20.9 | 1.82 / 2.23 s | 32.9 / 54 | 97% |

A service task with `asyncBefore` is a Worker job that calls the service between its own short transactions:

| Call time | Users | Cases per second | Job began after its due time, p50 / p95 | Start to the next task, p50 / p95 | Host CPU |
| --- | ---: | ---: | --- | --- | ---: |
| 100 ms | 16 | 11.0 | 0.10 / 0.22 s | 0.40 / 0.58 s | 92% |
| 100 ms | 64 | 11.9 | 2.31 / 3.42 s | 2.84 / 4.01 s | 95% |
| 1 s | 16 | 4.7 | 0.05 / 0.47 s | 1.18 / 1.61 s | 53% |
| 1 s | 64 | 5.0 | 6.77 / 10.21 s | 7.91 / 11.37 s | 52% |

- **A synchronous call holds its transaction.** While the service answers, the request keeps the instance's row lock and one pooled connection. With 1-second calls and 64 users, up to 54 of the API's 60 connections sat idle inside a transaction. A slower service or more simultaneous starts would exhaust the pool, and requests would then wait for a connection until Npgsql's connection timeout, 15 seconds by default, and fail. Use `asyncBefore` for any service that can take more than a few hundred milliseconds, or size `Maximum Pool Size` for the calls in flight at once.
- **A Worker makes about six calls at once.** A job holds no transaction during its call, but it occupies one of the Worker's `ActivityConcurrency` slots (6 by default). One Worker finished about 12 jobs per second with 100 ms calls, with the host saturated, and 5 per second with 1-second calls, with the host half idle. For slow services, raise `ActivityConcurrency` and `MaxConcurrency` or add Workers; see [Worker operation](#worker-operation).
- **Retries.** With 5% of jobs answered `503` once, each of those jobs was called exactly twice and its task existed 2.6 seconds after the start at the median, the example's 2-second retry delay plus the call. The other jobs were unaffected.
- **Storage.** A REST case added 13–24 KB.

### Webhooks

Recorded on 2026-11-25 and repeated on 2026-11-27 for [INT-02](enhancements/int-02-webhook-verification-follow-ups.md#performance-package-a-2026-11-27), on the same machine. The load test's stub was the [receiver](../Flowbit/tools/LifecycleLoadTest/README.md#rest-service-tasks-and-webhooks), and the webhook settings were the defaults: 4 concurrent sends per subscription and 16 per Worker. Every subscription took every event type; a purchase request raised about 15 events. Figures from 2026-11-27 come from two runs or more.

Capture and fanout alone, with delivery turned off on the Worker, 8 purchase-request users, and 3 minutes per run. The row for 10 subscriptions is one run of 2026-11-25, compared with that day's 3.75 requests per second without subscriptions:

| Subscriptions | Purchase requests per second | Change | Database growth per request |
| ---: | ---: | ---: | ---: |
| 0 | 3.64, 3.76 | — | 52–59 KB |
| 1 | 3.48, 3.44 | −6% | 63–69 KB |
| 10 | 3.39 | −10% | 134 KB |
| 100 | 3.23, 3.34 | −11% | 765–795 KB |

- **Concurrent starts.** With 16 and 32 users only starting purchase requests, capture cost 6% to 10% of the starts per second. At 16 users the median of three runs went from 41.4 per second to 37.7 with one subscription and 37.4 with 100; at 32 users the mean of two went from 44.2 to 41.6 and 39.6. Sessions waiting on a lock rose to about 2 of 32. That fits PostgreSQL committing transactions that notify one at a time, and every transaction that stores an event notifies.
- **One large commit.** A multi-instance task with 1,000 children records 1,001 events in one commit. With 100 subscriptions the start commit took about 460 ms instead of 295 ms, and the stop commit 375–405 ms instead of 205–215 ms. Each commit added about 1.7 MB to `lifecycle_events`. A Worker then turned the 2,002 events of one round into 200,200 deliveries in about 22 seconds.
- **Subscription statistics.** The capture triggers look up the active subscriptions for every event. With 100 active subscriptions and PostgreSQL statistics that were missing or taken while they were paused, as right after creating them, that lookup took about 1 ms per event instead of 0.05 ms. The 1,000-child commits then took 1.3–1.8 seconds. The slow plan appeared only while the subscription tables were small: with 100 archived subscriptions beside the 100 active ones, the same statistics cost 0.13 ms per event. Fewer active subscriptions were not measured. Autovacuum corrects the statistics only after 50 rows plus a tenth of the table have changed. After creating or resuming many subscriptions, run `ANALYZE flowbit.webhook_subscriptions, flowbit.webhook_subscription_revisions;`. [PERF-01](enhancements/perf-01-throughput-and-worker-capacity.md#webhook-capture-lookup-effort-s-one-migration) plans a lookup that does not depend on the statistics.
- **Delivery rate.** A backlog built beforehand was delivered with nothing else running. The stub, asked to answer in 100 ms, answered in 107–109 ms. One subscription then received 25.7–26.1 deliveries per second, and ten together 110.8–111.8. With the delay set for a measured 100 ms answer, the rates were 27.0–27.9 and 113.9–116.1, which meets the targets in [INT-02](enhancements/int-02-webhook-verification-follow-ups.md): 25 and 100 per second. The lower rates of 2026-11-25, 22.6 and 94.7, were measured while purchase requests still ran. Without receiver time, one subscription received 86–89 deliveries per second and ten 220–224, with the host 3.6 of 4 processors busy.
- **What one delivery costs.** About 9.2 database transactions and 25.5 statements with one subscription, and 7.4 and 24.9 across ten. Half of the transactions are Npgsql's resets of pooled connections, which `pg_stat_database` counts. Around its HTTP request a delivery spends 17–22 ms in the database, most of it in finalize's wait for its subscription's dispatch-state row. The send slots were busy 82–88% of the time.
- **More sends do not help a full Worker.** With eight subscriptions that together allowed 16 sends, a Worker with 32 sends and a pool of 36 delivered 98.5 per second, against 103.4–103.7 with the default 16.
- **Delivery under load.** With one subscription and 8 purchase-request users on 2026-11-25, the requests raised about 42 events per second, more than one subscription delivers, so the backlog grew for the whole run. Deliveries arrived 2 minutes after their event at the median and 2.9 minutes at p95, the queue drained 3 minutes after the run, and purchase requests ran at 2.99 per second, 20% fewer than without webhooks.
- **Correctness.** No delivery repeated or failed, and every signature verified.
- **Planning.** Multiply the events per second at peak by the subscriptions that take them, and keep the result below the rates above; subscribe each receiver to the event types it needs. Each delivery adds about 0.9 KB with its indexes: 944 bytes over 200,200 deliveries. Lifecycle events and deliveries stay until their [retention](#retention-and-backup) categories remove them.

### Several API and Worker processes

Recorded overnight on 2026-11-25 on the same machine: the mixed load of 8 purchase-request, 120 timer, and 4 signal users for 3 minutes against one database. The load tool sent each request to the next API in turn, so the steps of one case ran on different APIs. One API had 60 connections; two had 30 each.

| APIs + Workers | Purchase requests per second | Timer cases per second | Signal cases per second | Worker script jobs began after due, p50 / p95 | Signal throw to task, p95 | Host CPU |
| --- | ---: | ---: | ---: | --- | --- | ---: |
| 1 + 1 | 1.83 | 2.20 | 0.56 | 0.32 / 3.09 s | 1.7–1.9 s | 81% |
| 2 + 1 | 1.79 | 2.21 | 0.54 | 0.36 / 3.75 s | 1.9–2.3 s | 82% |
| 1 + 2 | 1.57 | 2.20 | 0.60 | 0.29 / 0.59 s | 0.6–0.7 s | 83% |
| 2 + 2 | 1.59 | 2.20 | 0.58 | 0.29 / 0.94 s | 0.7–0.8 s | 83% |

At the Worker's limit, with 300 timer users and 8 signal users and two APIs:

| Workers | Jobs finished per second | Job run time, p50 | Worker script jobs began after due, p50 / p95 | Signal throw to task, p95 |
| ---: | ---: | --- | --- | --- |
| 1 | 21.6 | 0.18–0.20 s | 9.6 / 16.5 s | 13–16 s |
| 2 | 21.5 | 0.31–0.41 s | 4.4 / 10.4 s | 7.6–8.4 s |

- **Correct across processes.** In every run no request failed, every case completed, no job completed twice, no incident opened, and no transaction deadlocked. Two APIs each served half the requests, and two Workers each took jobs.
- **No added capacity on one machine.** All processes shared four processors and one PostgreSQL. A second API changed nothing, and a second Worker shortened the waits for Worker jobs but made each job and the purchase requests slower. These runs show that replicas work together, not how they scale; measure scaling with PostgreSQL on its own server.
- **A Worker stopping.** Two Workers with `LeaseSeconds` 15 and `HeartbeatSeconds` 5 ran the mixed load plus 8 REST job users, and one was killed 75 seconds in while it ran a job. Every case completed. Once the stopped Worker's two leases expired, the other Worker ran those jobs again; the stopped attempts are recorded as `leaseLost`, and no job completed twice. One REST call was sent a second time with the same job id, because [external effects are at least once](developer-guide.md#integrate-automatic-work-and-durable-jobs); its task appeared 16 seconds after its start instead of about one second.
- **Connections.** PostgreSQL saw up to 36 connections with one API and one Worker, up to 57 with two of each, and up to 80 with two of each at the Worker's limit, beside its default limit of 100.

### Many open tasks

Recorded on 2026-11-26 on the same machine, with one API and one Worker. The load test's [`--park-at`](../Flowbit/tools/LifecycleLoadTest/README.md#many-open-tasks) left purchase requests open: 150,000 at the manager's review, each a task assigned to one of 100 managers, then 50,000 at the budget check, each leaving an unclaimed task in the Finance pool and a supplier selection waiting for assignment. Each probe is one request at a time, and the table gives the median of 30; the number in brackets is the rows the probe found.

| Open tasks | Database | A manager's inbox | An inbox from the Finance pool | Task management, first page | Active node executions | Running instances |
| ---: | ---: | --- | --- | ---: | ---: | ---: |
| 0 | 35 MB | 7 ms (0) | 7 ms (0) | 7 ms | 4 ms | 6 ms |
| 50,000 | 617 MB | 381 ms (500) | 110 ms (0) | 2.9 s | 119 ms | 26 ms |
| 100,000 | 1.2 GB | 3.0 s (1,000) | 1.09 s (0) | 2.9 s | 181 ms | 34 ms |
| 150,000 | 1.8 GB | 3.3 s (1,500) | 1.12 s (0) | 3.8 s | 255 ms | 42 ms |
| 250,000 | 3.5 GB | 3.6 s (1,500) | 3.4 s (50,000) | 6.4 s | 499 ms | 44 ms |
| 250,000, `jit = off` | 3.5 GB | 0.99 s (1,500) | 0.85 s (50,000) | 6.3 s | 458 ms | 36 ms |

Instance detail stayed at 20–30 ms and its diagram history at 3–4 ms, and a search by business key stayed under 90 ms.

- **An inbox costs as much as all open work.** The inbox query reads every active task that the actor's roles could match, joins every running instance, and only then applies the assignee and claim rules; then it counts and ranks the result. The count and the page each do this. A manager with 1,500 tasks waited as long as for a pool of 50,000, and an empty inbox cost 1.1 seconds.
- **PostgreSQL's JIT compiler adds most of it.** Past about 100,000 open tasks the inbox query's estimated cost crosses PostgreSQL's `jit_above_cost`, and compiling the query took about 0.75 seconds of each call. With `jit = off` the inboxes at 250,000 open tasks took 0.85–1.2 seconds instead of 3.2–3.8. Flowbit's sessions now run with JIT off unless the connection string sets `jit`; see [database connections](#database-connections).
- **Task management counts everything.** Its first page counts every open task a manager may see, joining each to its token and instance: 2.9 seconds at 50,000 open tasks and 6.4 at 250,000, with or without JIT.
- **Transitions do not slow down.** Starting a request took the same time from 0 to 150,000 open tasks, about 43 per second. On top of 250,000 open tasks, 8 users without the inbox page reads ran 3.76 purchase requests per second. With the inbox page before every action, they ran 0.20 per second, and 0.79 with JIT off: the inbox page then took 8.6 and 1.8 seconds under that load.
- **The Worker scans every queued job when it polls.** Each request parked at the manager's review held a queued timer job three working days ahead. The Worker's query for its next wake-up read all of them on every poll, 128 ms on average as the queue grew to 150,000. Over the 2.7-hour run that came to about 30% of one processor of PostgreSQL time, though no job was due.
- **Storage.** A request waiting at the manager's review took about 12 KB, and one waiting at the budget check about 35 KB.

### Months of history

Recorded on 2026-11-26 on the same machine, with one API and one Worker. Eight users ran 100,000 purchase requests in 8.1 hours. The load test's [`copy-history.sql`](../Flowbit/tools/LifecycleLoadTest/README.md#months-of-history) then copied them nine times, each copy moved back 30 more days, for about 1,007,000 completed requests over nine months, about 3,700 a day; copying took 26 minutes, and a comparison through the API found every copy of 20 random requests the same as its original. The PostgreSQL container ran with `--shm-size=1g` for the probes at a million requests; see the first finding. The first row is the small database of the open-task runs, with the 8-user purchase rate recorded [above](#purchase-requests-on-a-development-machine).

| Completed requests | Database | Purchase requests per second, 8 users | A completed instance's detail | Instances, filtered by amount | Instances, by business key | Node executions completed in the last day |
| ---: | ---: | ---: | ---: | --- | ---: | --- |
| 300 | 35 MB | 3.87 | 21–26 ms | 17 ms (60) | 14 ms | 23 ms (3,720) |
| 100,000 | 5.3 GB | 2.37 | 65–68 ms | 307 ms (32,177) | 48 ms | 1.5 s (1.24 million) |
| 1,007,000 | 48 GB | 1.31 | 128–149 ms | 4.4 s (322,678) | 100 ms | over 30 s, `500` (1.37 million) |

Inboxes, task management, and diagram history stayed under 10 ms with no open tasks. While the 100,000 requests ran, the rate fell steadily from 3.79 per second in the first hour to 2.87 in the eighth, with no failure, deadlock, or rollback, and no request slower than 3.6 seconds; the database grew 54 KB a request, and `node_executions` was the largest table, at 2.3 GB.

- **PostgreSQL in Docker needs more shared memory.** Docker gives a container 64 MB of `/dev/shm` unless told otherwise, and on the large tables PostgreSQL's parallel queries failed with `53100: could not resize shared memory segment`, so the node-execution search and the retention preview returned `500`. Start a PostgreSQL container with `--shm-size=1g` (`shm_size` in Compose) or more.
- **Every transition reads the instance's gateway history by scanning the table.** `gateway_executions` has only partial indexes on `InstanceId`, for active rows, so the engine's reads of all gateway executions of an instance scan the whole table, about five times for each purchase request. One read averaged 7 ms over the first 33,000 requests, took 114 ms after 100,000, and 320–400 ms after a million. This is why purchase requests slowed as history grew, and why instance detail did too. The index `IX_gateway_executions_InstanceId` removed it: on a million completed requests the rate returned to that of a small database, and a completed instance's detail took 19–30 ms; see [connection defaults and the gateway index](#connection-defaults-and-the-gateway-index).
- **Searches across all history get slow.** An instance search filtered by a variable took 4.4 seconds over a million instances, and a node-execution search covering 1.37 million visits did not finish within the API's 30-second command timeout and returned `500`. Searches narrowed to a business key or one instance stayed fast.
- **Open work on top of history is far worse.** After 32,625 requests were parked at the manager's review on top of the million completed ones, a manager's own inbox of 327 tasks took 57 seconds, with each of its two statements just under the 30-second timeout, and with JIT on or off. Task management's first page took 48 seconds and the first page of running instances 6.3. The inbox statement's generic plan (`EXPLAIN (GENERIC_PLAN)`) reads all 4.6 million task rows and all instances before filtering, although the same filters alone found the 327 tasks through the indexes in 0.19 seconds. Parking slowed from 35 to about 20 requests per second as the open work grew, and up to 14 sessions waited on locks.
- **Retention could not keep up with this volume.** Each retention run removed the history of about 20 finished instances per category: one instance per batch, at most 20 batches or 30 seconds per category. A run removed 288 history rows, 8 variable rows (the others are protected current values), 172 node visits, and 5,000 completed jobs, and took about 90 seconds; the Worker's hourly runs therefore cleared about 480 finished instances a day per category. The Retention page's preview also failed on this database, at its 5-second statement limit. PERF-01's third phase changed both; see [retention at scale](#retention-at-scale).

### Reads at scale

Recorded on 2026-12-09 on the same machine, at commit `ac79d87` before and with PERF-01's second phase after: the inbox selects the actor's own and pool tasks through indexes before it applies its rules, task management decides its manager-role check once for each definition version, the node-execution search sorts the matches of a page, the Worker's polling has an index on queued jobs' due time, and the [search limit](#search-limits) applies. The open-task database is the one of [many open tasks](#many-open-tasks), with 250,000 open tasks; the combined database is the one of [months of history](#months-of-history), with about a million completed requests and 30,000 parked at the manager's review. Each probe is the median of 30, one request at a time; each rate the median of three 3-minute runs at 8 users. The [PERF-01 results](enhancements/perf-01-throughput-and-worker-capacity.md#phase-2-results-2026-12-09) have every figure.

| Read | Database | Before | After |
| --- | --- | ---: | ---: |
| A manager's inbox, 1,500 tasks | Open-task | 1.37 s | 36 ms |
| The Finance pool's first page, 50,000 tasks | Open-task | 1.14 s | 0.36 s |
| An actor with no tasks | Open-task | 262 ms | 10 ms |
| Task management's first page | Open-task | 6.6 s | 0.39–0.57 s |
| A manager's inbox, 300 tasks | Combined | 451 ms | 22–30 ms |
| Task management's first page | Combined | 3.4 s | 0.25 s |
| Node executions completed in 27 days, 1.25 million | Combined | `500` after 30 s | 2.5 s |
| Instances filtered by amount, 334,697 | Combined | 4.9 s | 4.6 s, or `400` with a cold cache |

- **Inboxes cost the actor's own work.** A manager's inbox no longer waits for all open work, and an empty one costs 10 ms. A role pool still costs what it holds, about 7 ms for each 1,000 open tasks, because every task of the pool is a candidate and the total is exact.
- **Pool inboxes between vacuums of `user_tasks`.** Recorded on 2026-12-12 on the combined database. A role pool's inbox also reads an index entry for every task that has left the pool since `user_tasks` was last vacuumed, because the GIN pool index cannot drop an entry by itself. PostgreSQL's default waits for dead rows of 20% of the table, about a million on 5 million tasks: over 3 hours of purchase runs at 8 users, the inbox page went from 33 to 121 ms at the median and the rate from 4.90 to 3.92 per second. The migration `LowerUserTaskVacuumThreshold` sets the table's `autovacuum_vacuum_scale_factor` to 0.01. With it, autovacuum vacuumed the table every 25 minutes, for 29–62 seconds each time, and over the same 3 hours the rate stayed at 4.76–4.97 per second and the inbox page at 27–29.5 ms. The threshold grows with the table, so with tens of millions of tasks lower the scale factor, or set it to 0 with a fixed `autovacuum_vacuum_threshold` such as 50,000; the migration keeps a value the table already has. Watch `n_dead_tup` and `last_autovacuum` for `user_tasks` in `pg_stat_user_tables`. The [PERF-01 results](enhancements/perf-01-throughput-and-worker-capacity.md#vacuuming-user_tasks-2026-12-12) have every figure.
- **With the inbox before every action**, 8 users completed 2.76–2.82 purchase requests per second on 250,000 open tasks, against 0.59–0.62 before; the inbox page took 0.18 s at the median under that load, against 2.3 s.
- **Searches end with `400`, not `500`.** A node-execution search over a month of a million requests' history takes about 2.5 seconds wherever the month lies. A search over all history can still pass the 15-second limit, especially right after a restart or a large scan has emptied PostgreSQL's cache: the instance search by amount took 16.9 seconds cold and 4.6 warm. See [search limits](#search-limits) for `work_mem` and how to size the limit.
- **An idle Worker no longer reads its queue.** With 150,000 queued timer jobs and none due, its wake-up, queue statistics, and lease statements averaged 0.02–0.05 ms, against 27–60 ms; over five idle minutes all its statements took about 0.06 seconds of PostgreSQL time, against 8.8.
- **Small databases are unchanged.** On a fresh database 8 users ran 4.63–4.91 purchase requests per second with the new indexes and the search limit, and 4.50–4.96 without the limit in alternating runs, against 4.80–4.91 before: the indexes and the limit's extra round trip cost nothing these runs could measure.

### Retention at scale

Recorded on 2026-12-11 and 12 on the same machine and the combined database, at commit `4ee3f82` before and with PERF-01's third phase after: retention reads finished instances in finish order from saved positions, several in a batch, gives each category a turn of 30 seconds of database work, continues at once while a category has a backlog, and pauses the longer of `RetentionBatchDelayMilliseconds` and three times a batch's work; see [how retention keeps up](#how-retention-keeps-up). A 240-day policy for workflow history, variable history, node activity, and administrative audits made the 201,464 oldest requests old enough. The Worker ran at its defaults. The [PERF-01 results](enhancements/perf-01-throughput-and-worker-capacity.md#phase-3-results-2026-12-12) have every figure.

| Category | Before, one hour | After, 4 hours | After, per day |
| --- | --- | ---: | ---: |
| Workflow history | None; the scan's first statement passed its 5-second limit | 33,680 requests | about 202,000 |
| Variable history | None | 78,911 requests | about 473,000 |
| Node activity | None | 44,503 requests | about 267,000 |
| Administrative audits | None | All 201,464, in the first run | |

- **What sets the pace.** A batch of 250 rows took 20–25 ms of database work, so the 1-second pause between batches set the pace: about 12,000 requests' history in a 30-second turn of 21–25 minutes. A purchase request holds about 26 history rows, 12 variable rows, and 14 node visits; most variable rows and a third of the node visits stay, because current values refer to them.
- **Beside the load.** In alternating 30-minute runs at 8 users, purchase requests ran at 4.30–4.90 per second with retention working and 3.92–4.85 without, and against the mean of the runs on either side retention cost between −2.8% and +2.3%. No session waited on a lock and the busy check never paused retention.
- **Autovacuum.** Retention's deletes leave dead rows that autovacuum removes. On `node_executions`, with 14 million rows, autovacuum starts after about 2.8 million dead rows, about a day of this retention; with a lower threshold it ran for 8 minutes 40 seconds over 1.7 million dead rows and its 22 indexes, while the purchase load lost 2.8%.
- **Inboxes between vacuums of `user_tasks`.** These runs showed pool inboxes slowing down until `user_tasks` was vacuumed, with retention on or off: over 50,000 purchase requests in three hours, the inbox page went from 33 to 121 ms at the median and the purchase rate from 4.90 to 3.92 per second, and a `VACUUM` of `user_tasks` took 26 seconds and restored both. A later migration has autovacuum vacuum the table sooner; see [reads at scale](#reads-at-scale).
- **Previews answer.** Every category answered in under a second at 240 days, 1 day, and 36,500 days, with a lower bound where it could not count everything, where three of them returned `500` before; after the backlog was cleared, in 0.1 seconds or less.
- **A run with nothing new** used 30 ms of PostgreSQL time in all, against a scan that started again at the lowest id on every run before.

### The Worker's job picking

Recorded on 2026-12-19 on the same machine and a database of its own, at commit `44cdcab` before and with PERF-01's fourth phase after: a Worker leases jobs in rounds of four round trips, its ranking statement reads only the first due jobs of a class, and a [share of its slots](#sizing-the-workers-slots) goes to activity jobs first, 3 at the defaults. One API with a pool of 60 and one Worker at its defaults ran timer users and 8 signal users for 3 minutes of new work, two runs of each build in alternation; the REST rows add 16 REST users whose service answered after one second. Times are how long after its due time a job began, p50 / p95. The [PERF-01 results](enhancements/perf-01-throughput-and-worker-capacity.md#phase-4-results-2026-12-18) have every figure.

| Load | Build | Jobs leased per second | A round took | Timer jobs | Script and service jobs | Signal deliveries |
| --- | --- | ---: | ---: | --- | --- | --- |
| 300 timer users | Before | 23.2 | 33.5 ms | 0.04–0.07 / 1.0–1.5 s | 0.61–0.73 / 5.8 s | 0.31–0.33 / 2.4–2.7 s |
| 300 timer users | After | 23.6–23.7 | 15.8–18.9 ms | 0.03–0.07 / 1.5–4.2 s | 0.28–0.44 / 2.6 s | 0.18–0.22 / 1.4–1.5 s |
| 600 timer users | Before | 25.4–28.3 | 59–69 ms | 0.52–1.0 / 3.5–7.4 s | 144–170 / 160–178 s | 21–32 / 156–169 s |
| 600 timer users | After | 33.2–33.8 | 21.7–22.4 ms | 7.0–7.3 / 10.3–13.1 s | 29 / 42–47 s | 12 / 39–43 s |
| 300 timer users and REST calls | Before | 22.6–22.9 | 28.9–29.8 ms | 0.04–0.08 / 0.9–1.7 s | 4.1–4.8 / 8.0–9.1 s | 3.4–4.5 / 7.8–9.9 s |
| 300 timer users and REST calls | After | 22.9–23.3 | 14.0–16.6 ms | 0.04–0.08 / 1.1–2.7 s | 2.8–3.2 / 6.2–7.5 s | 2.7–3.2 / 5.3–7.8 s |

- **Rounds take half as long.** A slot stays empty while the round that refills it runs, so shorter rounds keep more slots busy: with 600 timer users 5.9–6.0 of the 8 slots ran a job on average, against 4.8–5.0, and the Worker leased 17–33% more jobs a second. Part of the gain is that a finished job no longer leaves an index entry that every later round reads again until `workflow_jobs` is vacuumed; before the phase those entries slowed rounds through a day of load.
- **The share decides which class waits.** With 600 timer users the machine was 94–95% busy and more jobs came due each second than the Worker finished. At the default share timers began about 7 seconds late, where before the phase scripts waited two to three minutes behind them. With 300 users timers waited up to 4.2 seconds at p95 during waves of timers, while scripts waited at most 2.6 seconds. To put timers first, set `GuaranteedActivityConcurrency` to 0; PERF-01 has runs with the share at 0, 2, and 4.
- **Service calls.** REST cases completed 2.02–2.25 per second against 1.77–1.88, and the task after a REST job existed within 6.5–8.4 seconds of the job's creation at p95, against 8.9–10.6; the service's second is part of that time.
- **More slots or a second Worker did not help on this machine.** 12 slots of which 9 for activity jobs gave about the waits of 8, and two Workers with 600 timer users finished 31 jobs a second together, against 33–34 for one, with the machine 97% busy. The two Workers completed no job twice. Add slots or Workers where the database and the Workers' machines have processors to spare; see [sizing the Worker's slots](#sizing-the-workers-slots).
- **An idle Worker** on 150,000 queued jobs with none due used 80 ms of PostgreSQL time in five minutes. With 30,000 due jobs the ranking statement takes about 1 ms, against 85–123 ms before. When more due jobs of one instance stand at the head of the queue than a round reads, 64 or more, the statement ranks every due job as before the phase, 0.1–0.2 seconds at 30,000.
- **Purchase requests** alone, 8 users in three runs of each build in alternation, ran 4.93–5.06 per second against 4.91–4.98. A [large broadcast](#one-large-signal-broadcast) of 10,000 deliveries beside 600 timer users delivered 23.0 per second with its two share jobs, and none failed.

### Estimating daily volume

A rate measured at saturation is a ceiling; latency rises steeply as load approaches it, so plan peaks well below it. With the [connection defaults and the gateway index](#connection-defaults-and-the-gateway-index), the machine above ran about 4.9 purchase requests per second at 8 users on a small database and on a million completed requests alike. At half that ceiling it would carry about 4.9 × 0.5 × 28,800 ≈ 70,000 purchase requests in an 8-hour business day, and about 99,000 at 70%. With 250,000 open tasks and the inbox opened before every action it ran 2.8 per second (see [reads at scale](#reads-at-scale)). A process with more steps costs more, roughly in proportion to its writes.

Measure a production design rather than scaling these figures. As a starting point only, the processor costs above suggest that PostgreSQL on its own 16-processor server at 70% would carry about 20 such requests per second, with about five processors of API replicas; that assumes linear scaling, which has not been tested, and lock waits or WAL writes may limit it first. Also plan for:

- **One instance at a time.** Work inside one instance stays serial on any hardware.
- **Worker jobs.** Estimate the timer firings, signal deliveries, and Worker-run tasks per second at your peak, and add Workers or slots until both classes of jobs start within your tolerance. One Worker on the machine above finished about 23 jobs a second when that was all the load asked for, and 33–34 under overload; see [the Worker's job picking](#the-workers-job-picking) and [sizing the Worker's slots](#sizing-the-workers-slots).
- **Connection limits.** Set `Maximum Pool Size` on every API replica so that all API and [Worker](#worker-operation) pools, plus administrative connections, fit below PostgreSQL's `max_connections`, and give PostgreSQL about 10 MB of memory more for each pooled connection that prepares statements; see [database connections](#database-connections).
- **Storage growth.** At the figures above, 60,000 requests a day add about 3 GB a day. History is kept forever unless you configure [retention](#retention-and-backup). At its defaults retention removed the history of about 200,000 purchase requests a day per category on the [recorded machine](#retention-at-scale), but about half of what a request stores stays whatever the policy (tasks, current values and the rows they refer to, flow summaries, tokens, and instances), and the space retention frees is reused rather than returned to the disk.
- **Open work and history.** An inbox costs the actor's own work, but a role pool still costs about 7 ms for each 1,000 open tasks it holds, so plan large shared pools with that in mind; see [reads at scale](#reads-at-scale). Completed instances no longer slow transitions, but wide searches across them still take seconds, and the [search limit](#search-limits) refuses one that passes 15 seconds.
- **External calls and webhooks.** Give any service task slower than a few hundred milliseconds `asyncBefore`, size Worker slots for the calls in flight, and keep events per second times subscriptions below the [delivery rates](#webhooks).
- **PostgreSQL in Docker.** Give the container at least 1 GB of shared memory (`--shm-size=1g`, or `shm_size` in Compose); the default 64 MB fails parallel queries on large tables.
- **Upgrade downtime.** Several upgrades require stopping every API and Worker replica; see [upgrade and compatibility rules](#upgrade-and-compatibility-rules).

## Monitoring and recovery

### Operational endpoints

These endpoints belong to the **Worker listener**, not the main API:

| Endpoint | Result | Meaning and limits |
| --- | --- | --- |
| `GET /health/live` | 200 `Healthy` while the host responds. | Process self-check; no database check. |
| `GET /health/ready` | 503 `Unhealthy` while migrations included in this Worker build are pending, and until the first successful queue acquisition query; then 200 `Healthy`. 200 `Degraded` reports a webhook problem without failing job processing. | Readiness is latched once both hold. It does not revert after later database outages and does not prove continuing queue progress. Webhook receiver outages never affect it. |
| `GET /metrics` | 200 Prometheus text. | Queue/lease/attempt/incident, runtime, and call activity measurements; restrict exposure. |

PowerShell:

```powershell
Invoke-WebRequest -Uri 'http://127.0.0.1:8081/health/live' -UseBasicParsing
Invoke-WebRequest -Uri 'http://127.0.0.1:8081/health/ready' -UseBasicParsing
Invoke-RestMethod -Uri 'http://127.0.0.1:8081/metrics'
```

Bash:

```bash
curl --fail-with-body http://127.0.0.1:8081/health/live
curl --fail-with-body http://127.0.0.1:8081/health/ready
curl --fail-with-body http://127.0.0.1:8081/metrics
```

The API has no dedicated production health endpoint in this checkout. `/` redirects to `/swagger`, while `/swagger` and `/openapi/v1.json` are Development-only; they are not production readiness probes. Monitor host responsiveness plus a controlled authenticated API/database operation appropriate to your monitoring identity.

### Signals and actions

The `Flowbit.Runtime.CallActivities` meter exposes `flowbit.call.events`, tagged with the history note and failure code; `flowbit.call.fence_stops`; and the `flowbit.call.start_queue_age` and `flowbit.call.cancel_age` histograms. The Worker's `/metrics` endpoint exports them as `flowbit_call_events_total{event,failure_code}`, `flowbit_call_fence_stops_total`, and the `flowbit_call_start_queue_age_seconds` and `flowbit_call_cancel_age_seconds` summaries. It counts only what that Worker process records, so calls abandoned through the API, such as a parent cancelled over HTTP, appear only on a .NET diagnostics or OpenTelemetry listener in the API process. Metric tags are stable notes and codes, logs add invocation, root, and child identifiers and states, and neither carries mapped values. To see cancellations still in progress, run these read-only queries. The second lists instances whose own call was cancelled; a deeper descendant joins it when the cascade reaches its parent, and until then its detail reports `parentCall.cancellationInProgress`:

```sql
-- The age of open call-cancel jobs.
SELECT "Id", "InstanceId", "CallInvocationId", "Status", now() - "CreatedAt" AS age
FROM flowbit.workflow_jobs
WHERE "Kind" = 'callCancel' AND "Status" NOT IN ('completed', 'cancelled', 'skipped')
ORDER BY "CreatedAt";

-- Fenced children still running: their own incoming call was already cancelled.
SELECT c."ChildInstanceId", c."Id" AS invocation_id, now() - c."SettledAt" AS since_cancelled
FROM flowbit.call_activity_executions c
JOIN flowbit.workflow_instances i ON i."Id" = c."ChildInstanceId"
WHERE c."State" = 'cancelled' AND i."Status" = 'running'
ORDER BY c."SettledAt";
```

The `Flowbit.Runtime.Signals` meter counts `flowbit.signals.broadcasts`, tagged with `thrower_kind` (`user`, `client`, or `instance`) and `has_recipients`, with the `flowbit.signals.recipients` histogram of recipients per throw, `flowbit.signals.deliveries`, tagged with the delivery's `status` and `result_code`, and `flowbit.signals.throw_refusals`, tagged with the `cause` that refused a workflow's throw: `chain_limit`, `business_key`, `payload`, `payload_size`, `open_broadcasts`, or `recipients`. Throws through the API happen in the API process, and a workflow's throw happens in whichever process runs its step, so these measurements appear only on a .NET diagnostics or OpenTelemetry listener in that process. Every refused throw also writes the warning `Instance {id} node {id} did not throw its signal: {cause}.` in the process that ran it, naming IDs and the cause, never a business key or a payload value; for a throw refused in an API request, that warning in the API's log is the place to look. The Worker's `/metrics` exports the deliveries it finished as `flowbit_signal_deliveries_total{status,result_code}` and the throws refused in its jobs and deliveries as `flowbit_signal_throw_refusals_total{cause}`. Deliveries that an [expiry](#signal-events) ended appear as `status="skipped",result_code="broadcast_expired"`; a settle adds the number it ended at once, and each settle also writes the information line `Signal broadcast {id} expired; {n} pending deliveries were skipped.` without a name or payload. A delivery job that is in mid-page when the sweep settles its broadcast can count one expired delivery more than the settle did: the counter serves dashboards, not audits. It also samples two gauges every five seconds from the database: `flowbit_signals_deliveries_pending`, the deliveries still pending, summed from the counters stored on the broadcasts that are still delivering (it can run ahead of the deliveries by the page a job is working on), and `flowbit_signals_broadcasts_oldest_open_age_milliseconds`, the age of the oldest broadcast that is still delivering, which is 0 when none is. Labels never carry signal names, payloads, instance IDs, or throwers. A steadily rising backlog or age means no Worker is delivering, or one broadcast is very large; check the delivery jobs and cancel a broadcast that is no longer wanted. The gauge `flowbit_worker_jobs_signal_share_active` (`flowbit.worker.jobs.signal_share.active`) counts the share jobs of [split broadcasts](#signal-events) the Worker runs now, at most its `SignalShareConcurrency`. The queue gauges (`flowbit_worker_queue_runnable_depth`, its two depths by queue class, and `flowbit_worker_queue_oldest_age_milliseconds`), the `flowbit_worker_queue_lag_seconds` summary with its two summaries by queue class, and retention's overload check leave share jobs out, because a Worker holds them back on purpose while its share slots are busy; alert on the two signal gauges for large broadcasts instead. A second split broadcast that waits for a share slot shows as a pending backlog and an ageing oldest broadcast while the share gauge stays at its maximum.

Observe queue depth and oldest age, timer lateness, acquisition/instance-lock latency, lease loss, retries, finalization retries, output conflicts, open incidents, signal backlog, and retention work. .NET meters are named `Flowbit.Worker`, `Flowbit.Runtime.Jobs`, `Flowbit.Runtime.CallActivities`, `Flowbit.Runtime.Signals`, and `Flowbit.Webhooks`. A successful startup readiness response alone cannot detect a stuck queue; compare these signals over time and inspect Worker logs.

The API writes one request-log entry per request, `HTTP {method} {path} responded {status} in {elapsed} ms`, giving the status the client received. A client error the API maps, such as `400`, `401`, `403`, or `409`, is logged at Information after a warning that names its cause. `5xx` responses are logged at Error: `503` while the webhook key ring is unavailable, and `500`, with its exception, when nothing maps a failure. Alert on Error entries, not on every unsuccessful status.

Text with a null character (U+0000), which PostgreSQL cannot store, is a mapped client error: the API answers `400`, and its warning names only the SQLSTATE, `22021` for a text value or `22P05` for a `jsonb` value. EF Core still logs the refused command at Error, as it logs every failed database command, so such a request also produces Error entries from `Microsoft.EntityFrameworkCore.*` whose exception carries one of those SQLSTATEs. For `22P05`, that exception's data includes PostgreSQL's context line, which quotes the JSON value up to the null character, and a database that sets `log_parameter_max_length_on_error` quotes `22021` parameters the same way; Flowbit's own entries never do. A Worker job that meets the same refusal, from a script or a service response, keeps its usual retries and incident.

Use the UI Operations page or the role-protected jobs/incidents APIs. `WorkflowJobs.RequiredRole` defaults to `admin`. Collection endpoints use opaque keyset cursors; use detail/attempt endpoints to inspect evidence rather than expecting large execution snapshots in every list row.

Practice against a controlled local service with the
[durable-job examples](../examples/durable-jobs/README.md). They correlate
`sys.jobId` and `sys.jobAttempt` with remote calls and show both automatic
recovery and a fenced incident retry. The retry request has no JSON body and
queues work; inspect subsequent Worker attempts before treating recovery as
complete.

| Symptom | Recovery approach |
| --- | --- |
| Durable tasks or timers stay queued | Check matching Worker processes, target database, configuration, due times, lease expiry, queue metrics, and logs. Turning the publication gate on does not start a Worker. |
| REST failure or exhausted retries | Inspect the incident/attempt, correct the integration, then use the fenced retry endpoint. Account for any remote effect already performed. |
| Output-version conflict | Inspect intervening variable/shared-value changes and the failed attempt. Resolve the business state before requesting a new attempt. |
| `job_conflict` incident | A durable job hit a conflict while its token still waited on it, or while its timer boundary still had that occurrence to fire, so it stopped rather than strand that work. **Operations** shows `Workflow job conflict at node #N.`, and `details` from `GET /api/incidents/{id}` gives the cause. One cause is a write to an archived shared key, which can happen when an older instance is reactivated after its key was retired. Correct the cause, for example by reactivating the key, then retry. The retry runs the job again, including its REST call. If the cause cannot be corrected, cancel the instance. |
| Call stays **Blocked** or **Queued** | Read the incident's `call_*` code. `call_target_unavailable` or `call_target_incompatible`: publish a fitting default. `call_depth_exceeded` or `call_capacity_exceeded`: let open calls settle or review the limits. Then retry. A retry cannot create a second child. |
| Parent waits with **Result ready** and an incident | Delivery failed and the frozen result is kept. Correct the parent's state, then retry; if the result itself is invalid, a retry cannot succeed, so cancel the parent. **Cancel instance #N** on that incident does so, and the incident closes because nothing is left to deliver. |
| Descendant stays `running` after a parent's cancel | Check Workers and the `callCancel` query above. Retry an incident on that job; its owner may already be terminal, which is allowed. **Cancel instance #N** on that incident cancels the child directly instead, which also closes the incident. |
| `job_invariant_violation` naming a call chain | An instance's persisted call ancestry is inconsistent, so nothing transitions on it. Investigate the rows; do not edit them to force progress. |
| Automatic multi-instance item incident (`multiInstanceItem`, or a call item's `callStart` or `callResume`) | The body admits no further items until it is retried; items already running finish. Correct the cause, then retry: only that item runs again, and an item whose result was already saved publishes it without repeating its HTTP call, script, or child. An `output_version_conflict` retry publishes the saved result over the newer value, so check that value first. See [automatic multi-instance activities](#automatic-multi-instance-activities). |
| Automatic body shows **Needs attention** with every item done | Its `multiInstanceComplete` job could not publish the result, usually an `output_version_conflict` on the result variable. Retry the incident; saved item results are published without running items again. |
| Signal broadcast stays `delivering` | Check that a Worker runs and processes its `signalBroadcastDeliver` jobs, and watch `flowbit_signals_deliveries_pending`. Deliveries wait while no Worker runs; a broadcast without an expiry never expires, so cancel it if it is no longer wanted. One whose `expiresAt` has passed is settled as `expired` by the first delivery job or expiry sweep after a Worker starts, within `FlowbitWorker:SignalExpirySweepSeconds`; until then it no longer counts toward the open-broadcast limit. See [signal events](#signal-events). |
| Signal broadcast is `expired` although the Worker was healthy | The expiry counts from the throw and includes the time deliveries wait in the queue: one job delivers a definition's recipients one at a time, about 16 to 20 a second on the reference machine, and a definition with at least 1,000 recipients is split, by default, into two jobs that deliver together. A split broadcast also waits while another one holds the Workers' share slots. Compare `expiresAfter` with `totalDeliveryCount`, the queue's backlog, and `flowbit_worker_jobs_signal_share_active`, and size the expiry for the whole broadcast, or give the Workers more share slots. See [letting a signal expire](developer-guide.md#let-a-signal-expire). |
| A large signal broadcast delivers with one job, or its share jobs stay queued | One job: the definition has fewer than twice `Signals.MinDeliveriesPerJob` recipients, or `Signals.MaxDeliveryJobsPerDefinition` was `1` at the throw; the split is decided once, at the throw. Queued share jobs: every Worker's share slots are busy with another split definition, which at the defaults fills a Worker's two, or every Worker has `FlowbitWorker:SignalShareConcurrency` 0, which leases none. Check each Worker's start line for its share slots. See [signal events](#signal-events). |
| Signal deliveries fail with `signal_payload_invalid` | The payload did not fit a signal catch's or boundary's typed mappings, and those instances still wait. Throw a new signal with a corrected payload, or move the instances to a version with corrected mappings and use **Retry failed** on the broadcast. |
| Signal deliveries fail with `signal_token_limit` | Each signal on a non-interrupting signal boundary starts a branch, and the instance already holds `Workflow.Gateway.MaxActiveTokens` active tokens. The boundary still listens. Let branches finish or raise the [setting](engine-settings.md#workflowgatewaymaxactivetokens), then use **Retry failed** on the broadcast. A boundary that branches on every broadcast may need its branches modeled to finish sooner. |
| `lease_exhausted` incident on a `signalBroadcastDeliver` job | The job's final lease expired, so its pending deliveries failed with `lease_exhausted`; for a share job (phase `deliverShare`), only those of its share, while the other jobs keep delivering. Use **Retry failed** on the broadcast once it has finished; retrying the incident finds nothing left to deliver. |
| Saving, publishing, or setting the default of a definition fails with `Signal ... event #N ... catalog entry ...` | A signal event does not fit its name's [signal catalog](api-guide.md#signal-catalog) entry, or, in `required` mode, its name has no entry (`... which has no entry in the signal catalog; this deployment requires one before publication.`). Setting a default counts as publication, so in `required` mode rolling back to an older version that uses an uncataloged name needs an entry for that name first. Drafts are refused only for archived names, unknown members or paths, and types that do not fit; publication also checks completeness. Change the definition, or have a settings administrator create or change the entry. `POST /api/workflows/validate` lists every problem. See [signal catalog checks](node-reference.md#signal-catalog-checks). |
| Creating, changing, or reactivating a catalog entry returns `409` with `... does not fit live workflow versions: ...` | Published versions, or versions with a running instance, use the name in a way the entry would break. The message names at most five; `POST /api/signal-catalog/preview` lists up to 200. Publish versions that fit, finish or move the running instances, and unpublish the old versions, or keep the entry compatible with an optional or `json` field. |
| A throw returns `400` with `... payload field '...' is null; leave out an optional field instead of sending null.` | No catalog field may be JSON null, because a receiver's mapping refuses null unless its target is nullable. The caller leaves the member out. A workflow's throw gets the matching publication rule: an optional payload entry whose variable can be null must set `required`. |
| Changing a catalog entry returns `400` with `Missing required properties: ...` | A change replaces the whole entry and must state `fields`, `throwRoles`, `allowClients`, and `allowWorkflows`. Read the entry, change what you need, and send it all back with its `updatedAt`. |
| Archiving a catalog entry returns `409` with `... cannot be archived: ...` | Something still uses the name: a published version, a version with running instances, an open signal wait, a family that starts on it, or a delivering broadcast. `GET /api/signal-catalog/entries/{name}/usage` counts each; retire them first. |
| Nobody can throw a cataloged signal, or throws return `403` with `signal_catalog_forbidden` | A user needs a role from `Signals.RequiredRole` and one of the entry's `throwRoles`; when no entry role is in `Signals.RequiredRole`, only users who hold both can throw. Add the entry's roles to [`Signals.RequiredRole`](engine-settings.md#signalsrequiredrole). A client needs an entry with `allowClients` on. The thrower of a broadcast can always cancel it. |
| A reactivation preview shows `signal_catalog_mismatch` | An entry that the instance's version uses changed since the version was published. The instance can be reactivated once its version fits the entry again. |
| A catalog entry whose name ends with `.` returns `404` behind a proxy | The proxy removed the trailing dot from the path. Configure it to keep the path as sent; see [signal events](#signal-events). |
| `automatic_loop_limit` incident | Fix or review the automatic loop. Since signal throw and end events, the count also follows a chain through conditional events that automatic steps wake and into and out of call activities, so a loop through them that ran without a bound before now stops here; see [signal events](#signal-events). A manual retry grants a fresh bounded allowance to the same stable job; it is not an unlimited retry exemption. |
| A request or job fails with `Signal throw event #N ...` or `Signal end event #N ...` | A workflow's throw was refused, and its step failed: a request returned `400` and changed nothing, a job retries and then opens a `job_execution_failed` incident whose job's failure description names the event, and a delivery fails with `signal_delivery_rejected`. The message names the cause: a missing business key or payload value, the chain limit, or `Signals.MaxOpenWorkflowBroadcasts` or `Signals.MaxSubscriptionsPerBroadcast`. Correct the value, let open broadcasts finish (check the Worker), or raise the setting, then repeat the request, retry the incident, or use **Retry failed** on the broadcast. See [refused throws](node-reference.md#refused-signal-throws). |
| `timer_schedule_failed` incident | A timer start's first due time could not be computed: its business calendar is missing, the Worker host does not know the calendar's or the cron schedule's time zone, the calendar cannot count the duration within 36,525 days, or the cron schedule has no occurrence within 36,525 days. The timer start stays paused. Fix the calendar or the host's time-zone data, then retry the incident; the next timer-start reconciliation schedules it again or opens a new incident. |
| A cron timer start's job fails with `... has no occurrence within 36,525 days ...` or `... cannot be scheduled: timeZone ...` | Calculating the next occurrence failed while the job fired, so the instance it started was rolled back with it. The job retries and then opens a `job_execution_failed` incident. Fix the Worker host's time-zone data, then retry; the retry checks lateness again and may skip that occurrence. See [cron timer starts](#cron-timer-starts). |
| A timer-start job fails with `CK_timer_subscriptions_cron_not_completed` | A Worker that cannot read cron, released before cron timer starts, tried to end the schedule after one firing. The start rolled back. Upgrade every Worker, then retry the incident. |
| `... timer.timeDuration cannot be scheduled: ...` (or `timer.timeDate`) | A timer expression could not be scheduled from the instance's data: a variable it reads has no value, its result is not a valid date or duration (often a `datetime` without an offset), or its calendar cannot count the result. A request that reached the timer was rejected with `400` and left no incident; the API logs one warning without values, naming the instance, token, node, and property. In a Worker job, the job retries and then opens an incident. **Operations** shows that incident only as `Workflow job failed at node #N.` with type `job_execution_failed`; the message is the job's `lastFailureDescription` from `GET /api/jobs/{id}`. Correct the variable, for example with an administrative variable update, then repeat the request or retry the incident. A due time that was saved cannot be changed in place; see [correcting a schedule](developer-guide.md#expression-timers). |
| Worker stops during execution | A graceful stop lets running jobs finish within `ShutdownDrainSeconds`, then releases unfinished leases so a healthy replica recovers them at once; the interrupted attempt is recorded as `leaseLost` with failure code `workerShutdown`. After a crash or forced kill, recovery waits for lease expiry. Do not clear job or lease rows manually; execution fences determine whether a result is still valid. |
| Stale task/action/version operation returns 409 | Reload current state and follow compatibility/action discovery; do not force IDs or rewrite database state. |

See the [complete API reference](api-guide.md) for retry request fields and endpoint-specific 400/401/403/404/409 responses. Workflow-version changes have preview/compatibility surfaces, and terminal reactivation has explicit blockers; neither is a general repair command for arbitrary database state.

## Retention and backup

Retention is persisted deployment policy, managed through `/api/retention`. The five history/audit categories, the two webhook categories, and `signalBroadcasts` initially keep data forever. `webhookDeliveries` removes succeeded and discarded deliveries, attempts first, aged from settlement; pending, retrying, leased, and failed deliveries stay protected until they settle or are discarded. `lifecycleEvents` removes events, aged from the event time, only after fanout finished and no delivery references them. Webhook cleanup never sets `HistoryPrunedAt` or changes reactivation eligibility. `signalBroadcasts` removes finished signal broadcasts aged from their completion, with their payloads, deliveries, and job links; a broadcast that is delivering or has a pending delivery stays protected, and deleting a broadcast frees its idempotency key. Its delivery jobs fall under `completedJobs`, and the history rows and node visits its deliveries wrote follow `workflowHistory` and `nodeActivity`. A payload is business data kept until this category removes it, so do not put secrets in signal payloads. A workflow with a signal throw or end event stores a broadcast for every throw, even when nothing waits, so set a period for `signalBroadcasts` before publishing one. The first upgraded Worker initializes completed-job and resolved-incident retention from `CompletedJobRetentionDays=30` and `ResolvedIncidentRetentionDays=90`; subsequent restarts do not overwrite saved policies. Use matching bootstrap values on every replica.

Cleanup is performed by the Worker, including manually requested runs. It yields to a busy queue, uses bounded transactions, preserves referenced/current records, and resumes durable progress. Defaults are batches of 250, a 1,000 ms batch delay, 5,000 ms idle delay, a busy threshold of 100 runnable jobs, and 30-second queue lag. The share jobs of a [split signal broadcast](#signal-events) that wait for a share slot count toward neither, because a Worker holds them back on purpose. Tune with database I/O and workflow latency measurements.

History is kept forever until a period is set: the Retention page shows a notice, and the Worker logs it once at startup, while workflow events, variable history, node activity, administrative audits, and shared-variable history all keep forever.

### How retention keeps up

**Finish order and positions.** The four instance history categories (`workflowHistory`, `variableHistory`, `nodeActivity`, `administrativeAudits`) read finished instances in the order they finished, through `IX_workflow_instances_FinishedAt_Id`. Each of their six tables keeps a position on the coordinator row: the finish time and id of the last finished instance it has dealt with. A run starts where the last one stopped, so a run that finds nothing new costs one index probe a table, and the order of instance ids does not matter. A batch reads up to 20 times `RetentionBatchSize` instances after the position (5,000 by default), up to `RetentionBatchSize` of their rows, locks only the instances that own a row to delete, by id, skipping any that is locked, deletes, sets the markers, and moves the position, in one transaction. A longer period puts the cutoff behind the position, and nothing happens until the cutoff passes it again; a shorter one continues from the position. A position never lies after a cutoff, which is at least a day old, so no instance is missed while the hosts' clocks differ by less than a day. `GET /api/retention` reports the position as `processedThrough` on each of these policies, and the Retention page as **History removed for instances finished before**.

**The revisit queue.** An instance that was locked when the scan reached it, and one whose row a deletion in another category released (a node visit or an update audit that a removed variable row referred to, or a node visit that a removed shared revision referred to), goes to `retention_revisits`, and each run's first batches of a table take it from there. The position never waits for them.

**Turns and runs that continue.** A category's turn in a run ends after 30 seconds of database work, and the two tables of a category take turns batch by batch. A run that ends with a category at its turn makes the next run due at once, and each run reads the policies again and gives every category a turn, so a backlog in one category delays each other category by one turn at most. Otherwise the next run is due an hour after the last one ended. `sharedVariableHistory`, `completedJobs`, `resolvedIncidents`, the webhook categories, and `signalBroadcasts` keep their scans and get the same turns.

**The pause.** After a batch the Worker waits `RetentionBatchDelayMilliseconds`, or three times as long as the batch's database work took, whichever is longer. Retention then uses at most a quarter of one database session and slows down when the database does, which covers API load that the busy check does not see. At the defaults a batch reads at most 250 rows a second. To slow retention, raise `RetentionBatchDelayMilliseconds`.

**How to size it.** Retention keeps up when it removes, for each category, at least as many finished instances a day as the deployment finishes. On the [recorded machine](#retention-at-scale) a batch took 20–25 ms of database work, so the 1-second pause set the pace, and retention removed the history of about 200,000 purchase requests a day for workflow history, the slowest category, and more for the others. Divide 250 rows a second by the rows an instance of your workflows leaves in a table to estimate its rate: a purchase request has about 26 history rows, 12 variable rows, and 14 node visits. Each category gets a turn in each cycle, so several categories with a backlog share the time: while all four had one, workflow history cleared about 8,400 requests an hour. If retention falls behind, the position (`processedThrough`) stops approaching the cutoff; lower `RetentionBatchDelayMilliseconds` while the database has room, or raise it if retention competes with the load. A first policy on a large history leaves a backlog: divide the instances behind the cutoff by the daily rate to know how long it takes.

**What retention keeps.** Instances, user tasks and their role policies, tokens, gateway rows, current values with the variable rows that hold them, flow summaries, receipts, and the node visits that current values refer to stay whatever the policy. On the [capacity-planning](#capacity-planning) history database these were about 27 of its 49 GB.

**Free space.** Deleted rows become free space inside their tables once autovacuum has processed them; the files do not shrink, and new rows reuse the space. Autovacuum of `node_executions` reads all its indexes, so the first weeks of a new policy on a large database bring large autovacuum runs.

**The preview** counts what the next runs would meet under a proposed period: for the instance tables, the rows of the oldest finished instances after the position, in finish order; rows behind the position, which earlier runs left because they are protected, are not counted. Jobs and incidents are sampled oldest first. It answers within 3 seconds; a sample that reaches 10,000 rows, or a statement that runs out of that time or waits too long for a lock, ends it with the counts so far and `isLowerBound`. The table it stopped in keeps the rows it had counted, and a table it did not reach shows 0.

**Pruning instance-owned history permanently blocks that instance's reactivation.** Disabling retention later does not restore deleted data or remove the blocker. Job/incident cleanup alone does not create that history-pruned state. Preview policies first and read [retention guarantees](../Flowbit/README.md#history-and-audit-retention) before changing them.

Node-activity deletion additionally sets the instance's first `NodeActivityPrunedAt` in the same transaction as deletion and `UpdatedAt`. Protected or running-instance visits are retained and do not set that marker. The diagram labels remaining evidence as partial; retained rows are a skewed sample because references and open work protect some visits. Workflow-history retention may remove History-table rows while the separately retained diagram evidence remains visible.

Back up the PostgreSQL database coherently, including `flowbit` data, sequences, functions/triggers, and migration history, together with the matching application release and protected configuration recovery process. Exported workflow JSON is useful for definitions but does not include running instances, claims, variable history, idempotency ownership, timers, or jobs. Test restores into an isolated environment with Workers and external integrations disabled until you have assessed pending timers and possible repeated external effects.

Next: [API reference](api-guide.md) · [BPMN support](bpmn-support.md) · [Documentation home](index.md)
