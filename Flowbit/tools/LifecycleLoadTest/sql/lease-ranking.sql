-- How long the Worker's ranking statement for queued jobs takes with :n due jobs of one queue class
-- spread over :keys instances (PERF-01 phase 4). The jobs are generated in a transaction that is
-- rolled back, so the database keeps nothing; the table keeps the dead rows until its next vacuum.
-- Run it on a database that holds instances, such as one a load run has used, with no Worker running.
--
--   -v n=30000        due jobs to generate
--   -v keys=100000    instances to spread them over (fewer instances are used if the database has fewer)
--   -v head=0         due jobs of one instance placed ahead of all others; more of them than the
--                     frontier holds (64) makes the statement rank every due job
--   -v class=control  the queue class: control or activity
--
-- PowerShell: Get-Content ./Flowbit/tools/LifecycleLoadTest/sql/lease-ranking.sql | docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load -v n=30000 -v keys=100000 -v head=0 -v class=control
-- Bash:       docker exec -i flowbit-load-pg psql -U flowbit -d flowbit_load -v n=30000 -v keys=100000 -v head=0 -v class=control < Flowbit/tools/LifecycleLoadTest/sql/lease-ranking.sql
--
-- The statement below is WorkflowJobRepository.QueuedCandidatesSql with its parameters numbered:
-- $1 queue class, $2 share jobs allowed, $3 per-instance cap enforced, $4 jobs allowed for each
-- instance, $5 frontier size, $6 candidates asked for. A test keeps the two texts equal.
\pset footer off
\pset format unaligned
\pset tuples_only on
-- The API's and the Worker's sessions run with JIT off.
SET jit = off;
BEGIN;
SET LOCAL flowbit.lifecycle_events = 'off';
WITH ids AS (SELECT (array_agg("Id" ORDER BY "Id"))[1 : :keys ] AS a FROM flowbit.workflow_instances),
owners AS
(
    SELECT g, i."Id", i."WorkflowDefinitionId", i."WorkflowKey"
    FROM generate_series(1, :n + :head) AS g
    CROSS JOIN ids
    INNER JOIN flowbit.workflow_instances AS i
            ON i."Id" = CASE WHEN g <= :head OR array_length(ids.a, 1) = 1 THEN ids.a[1]
                             ELSE ids.a[2 + (g % (array_length(ids.a, 1) - 1))] END
)
INSERT INTO flowbit.workflow_jobs
    ("InstanceId", "WorkflowDefinitionId", "WorkflowKey", "ActivationId", "NodeId", "NodeName", "NodeType", "Kind",
     "QueueClass", "Phase", "Status", "Priority", "AttemptCount", "MaxAttempts", "FailureHandling", "RetryDelays",
     "DueAt", "LeaseGeneration", "CreatedAt", "UpdatedAt", "AutomaticActivationCount", "PublicationFenceRefreshRequested")
SELECT o."Id", o."WorkflowDefinitionId", o."WorkflowKey", gen_random_uuid(), 1, 'generated', 'serviceTask', 'asyncBefore',
       :'class', 'before', 'queued', 0, 0, 4, 'boundaryFirst', ARRAY[interval '10 seconds'],
       CASE WHEN o.g <= :head THEN clock_timestamp() - interval '2 hours' + o.g * interval '1 millisecond'
            ELSE clock_timestamp() - (random() * 60) * interval '1 second' END,
       0, clock_timestamp(), clock_timestamp(), 0, false
FROM owners AS o;
SELECT 'due jobs of the class: ' || count(*) || ', instances: ' || count(DISTINCT "InstanceId")
FROM flowbit.workflow_jobs
WHERE "QueueClass" = :'class' AND "Status" IN ('queued', 'retry') AND "DueAt" <= clock_timestamp();

PREPARE lease_ranking(text, boolean, boolean, int, int, int) AS
WITH RECURSIVE clock AS MATERIALIZED
(
    SELECT clock_timestamp() AS read_at
),
busy AS MATERIALIZED
(
    SELECT active."InstanceId"
    FROM flowbit.workflow_jobs AS active
    WHERE $3
      AND active."QueueClass" = 'activity'
      AND active."Status" IN ('running', 'resultReady')
      AND active."LeaseExpiresAt" > (SELECT read_at FROM clock)
      AND active."InstanceId" IS NOT NULL
    GROUP BY active."InstanceId"
    HAVING count(*) >= $4
),
priorities AS
(
    (
        SELECT j."Priority"
        FROM flowbit.workflow_jobs AS j
        WHERE j."QueueClass" = $1
          AND j."Status" IN ('queued', 'retry')
        ORDER BY j."Priority" DESC
        LIMIT 1
    )
    UNION ALL
    SELECT
    (
        SELECT j."Priority"
        FROM flowbit.workflow_jobs AS j
        WHERE j."QueueClass" = $1
          AND j."Status" IN ('queued', 'retry')
          AND j."Priority" < p."Priority"
        ORDER BY j."Priority" DESC
        LIMIT 1
    )
    FROM priorities AS p
    WHERE p."Priority" IS NOT NULL
),
frontier AS MATERIALIZED
(
    SELECT f."Id", f."InstanceId", f."WorkflowKey", f."Priority", f."DueAt"
    FROM priorities AS p
    CROSS JOIN LATERAL
    (
        SELECT j."Id", j."InstanceId", j."WorkflowKey", j."Priority", j."DueAt"
        FROM flowbit.workflow_jobs AS j
        WHERE j."QueueClass" = $1
          AND j."Status" IN ('queued', 'retry')
          AND j."Priority" = p."Priority"
          AND j."DueAt" <= (SELECT read_at FROM clock)
          AND j."AttemptCount" < j."MaxAttempts"
          AND ($2
               OR j."Kind" <> 'signalBroadcastDeliver'
               OR j."Phase" <> 'deliverShare')
          AND (j."InstanceId" IS NULL
               OR j."InstanceId" NOT IN (SELECT b."InstanceId" FROM busy AS b))
        ORDER BY j."DueAt", j."Id"
        LIMIT $5
    ) AS f
    WHERE p."Priority" IS NOT NULL
    ORDER BY f."Priority" DESC, f."DueAt", f."Id"
    LIMIT $5
),
ranked AS MATERIALIZED
(
    SELECT
        f."Id",
        f."Priority",
        f."DueAt",
        row_number() OVER
        (
            PARTITION BY
                (f."InstanceId" IS NULL),
                COALESCE(f."InstanceId"::text, f."WorkflowKey")
            ORDER BY f."Priority" DESC, f."DueAt", f."Id"
        ) AS fairness_rank
    FROM frontier AS f
),
verdict AS MATERIALIZED
(
    SELECT count(*) >= $5
           AND count(*) FILTER (WHERE fairness_rank = 1) < $6 AS rank_all
    FROM ranked
),
all_due AS MATERIALIZED
(
    SELECT
        j."Id",
        j."Priority",
        j."DueAt",
        row_number() OVER
        (
            PARTITION BY
                (j."InstanceId" IS NULL),
                COALESCE(j."InstanceId"::text, j."WorkflowKey")
            ORDER BY j."Priority" DESC, j."DueAt", j."Id"
        ) AS fairness_rank
    FROM flowbit.workflow_jobs AS j
    WHERE (SELECT rank_all FROM verdict)
      AND j."QueueClass" = $1
      AND j."Status" IN ('queued', 'retry')
      AND j."DueAt" <= (SELECT read_at FROM clock)
      AND j."AttemptCount" < j."MaxAttempts"
      AND ($2
           OR j."Kind" <> 'signalBroadcastDeliver'
           OR j."Phase" <> 'deliverShare')
      AND (j."InstanceId" IS NULL
           OR j."InstanceId" NOT IN (SELECT b."InstanceId" FROM busy AS b))
),
fair AS MATERIALIZED
(
    SELECT u."Id", u."Priority", u."DueAt"
    FROM
    (
        SELECT "Id", "Priority", "DueAt", fairness_rank
        FROM ranked
        WHERE NOT (SELECT rank_all FROM verdict)
        UNION ALL
        SELECT "Id", "Priority", "DueAt", fairness_rank
        FROM all_due
    ) AS u
    WHERE u.fairness_rank = 1
    ORDER BY u."Priority" DESC, u."DueAt", u."Id"
    LIMIT $6
)
SELECT
    j."Id",
    j."InstanceId",
    j."WorkflowKey",
    j."Status",
    j."AttemptCount",
    j."MaxAttempts",
    (j."Kind" = 'signalBroadcastDeliver' AND j."Phase" = 'deliverShare') AS is_signal_share
FROM fair AS f
INNER JOIN flowbit.workflow_jobs AS j ON j."Id" = f."Id"
ORDER BY f."Priority" DESC, f."DueAt", f."Id"
FOR UPDATE OF j SKIP LOCKED;

-- The Worker's statistics are those of a queue without a backlog, so the generated jobs are not
-- analyzed. Two runs first, then three timed ones, with a plan kept for every value, as a prepared
-- statement of the Worker may have. The Worker plans the statement without sorts it could avoid.
SET LOCAL plan_cache_mode = force_generic_plan;
SET LOCAL enable_sort = off;
\o /dev/null
EXECUTE lease_ranking(:'class', true, :'class' = 'activity', 4, 64, 8);
EXECUTE lease_ranking(:'class', true, :'class' = 'activity', 4, 64, 8);
\o
\timing on
\o /dev/null
EXECUTE lease_ranking(:'class', true, :'class' = 'activity', 4, 64, 8);
EXECUTE lease_ranking(:'class', true, :'class' = 'activity', 4, 64, 8);
EXECUTE lease_ranking(:'class', true, :'class' = 'activity', 4, 64, 8);
\o
\timing off
EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, TIMING OFF, SUMMARY OFF) EXECUTE lease_ranking(:'class', true, :'class' = 'activity', 4, 64, 8);
ROLLBACK;
