-- Where the time of a webhook delivery went, from the attempts that began in a window. It only reads.
-- For each subscription and overall:
--   lease_to_intent_ms   from the lease (AcquiredAt) to the send intent: the key query and the prepare-send transaction
--   http_ms              the HTTP time the Worker recorded (DurationMilliseconds)
--   intent_to_finalize_minus_http_ms
--                        from the send intent to the start of finalize, less the HTTP time: signing, connection, and
--                        waiting for a database connection
--   slot_use             the leased time of all attempts (AcquiredAt to CompletedAt), divided by the window and by the
--                        limit: each subscription's MaxConcurrency, and overall the Worker's sends (:sends, default 16)
-- CompletedAt is the start of the finalize transaction, so finalize's own time is in none of these columns, and
-- slot_use shows the slots emptier than they were. The mean time of the finalize statements is in top-statements.sql.
--
-- Give the window in the database's clock, as the load tool's backlog report prints it:
-- PowerShell: Get-Content ./Flowbit/tools/LifecycleLoadTest/sql/webhook-delivery-phases.sql | docker exec -i flowbit-load-pg psql -U flowbit -d <database> -v from=2026-11-28T10:00:00Z -v to=2026-11-28T10:05:00Z -v sends=16
-- Bash:       docker exec -i flowbit-load-pg psql -U flowbit -d <database> -v from=2026-11-28T10:00:00Z -v to=2026-11-28T10:05:00Z -v sends=16 < Flowbit/tools/LifecycleLoadTest/sql/webhook-delivery-phases.sql
\pset footer off
\pset format unaligned
\pset fieldsep ' | '
\if :{?sends}
\else
\set sends 16
\endif

WITH window_bounds AS (
    SELECT :'from'::timestamptz AS from_at, :'to'::timestamptz AS to_at
),
attempts AS (
    SELECT d."SubscriptionId",
           s."Name" AS subscription,
           s."MaxConcurrency" AS concurrency,
           extract(epoch FROM a."SendIntentAt" - a."AcquiredAt") * 1000 AS lease_to_intent_ms,
           a."DurationMilliseconds"::float8 AS http_ms,
           extract(epoch FROM a."CompletedAt" - a."SendIntentAt") * 1000 - coalesce(a."DurationMilliseconds", 0) AS intent_rest_ms,
           extract(epoch FROM least(a."CompletedAt", w.to_at) - greatest(a."AcquiredAt", w.from_at)) AS leased_seconds,
           a."Outcome"
    FROM flowbit.webhook_delivery_attempts a
    JOIN flowbit.webhook_deliveries d ON d."Id" = a."DeliveryId"
    JOIN flowbit.webhook_subscriptions s ON s."Id" = d."SubscriptionId"
    CROSS JOIN window_bounds w
    WHERE a."AcquiredAt" >= w.from_at AND a."AcquiredAt" < w.to_at AND a."CompletedAt" IS NOT NULL
),
grouped AS (
    SELECT coalesce(subscription, 'ALL') AS subscription,
           CASE WHEN subscription IS NULL THEN :sends ELSE max(concurrency) END AS slots,
           count(*) AS attempts,
           count(*) FILTER (WHERE "Outcome" = 'succeeded') AS succeeded,
           round(avg(lease_to_intent_ms)::numeric, 1) AS lease_to_intent_ms,
           round((percentile_cont(0.95) WITHIN GROUP (ORDER BY lease_to_intent_ms))::numeric, 1) AS lease_to_intent_p95,
           round(avg(http_ms)::numeric, 1) AS http_ms,
           round((percentile_cont(0.95) WITHIN GROUP (ORDER BY http_ms))::numeric, 1) AS http_p95,
           round(avg(intent_rest_ms)::numeric, 1) AS intent_to_finalize_minus_http_ms,
           round((percentile_cont(0.95) WITHIN GROUP (ORDER BY intent_rest_ms))::numeric, 1) AS intent_rest_p95,
           sum(leased_seconds) AS leased_seconds
    FROM attempts
    GROUP BY GROUPING SETS ((subscription), ())
)
SELECT g.subscription, g.attempts, g.succeeded,
       round((g.attempts / extract(epoch FROM w.to_at - w.from_at))::numeric, 2) AS per_second,
       g.lease_to_intent_ms, g.lease_to_intent_p95, g.http_ms, g.http_p95,
       g.intent_to_finalize_minus_http_ms, g.intent_rest_p95,
       g.slots,
       round((g.leased_seconds / extract(epoch FROM w.to_at - w.from_at) / g.slots)::numeric, 3) AS slot_use
FROM grouped g CROSS JOIN window_bounds w
ORDER BY g.subscription = 'ALL', g.subscription;
