-- How far retention has got, read-only. For each instance history table: its scan position (the
-- finish time of the last finished instance the scan has dealt with), how many finished instances
-- lie at or before it, and how many instances wait in its revisit queue. Then the current run's
-- categories, with their status and the rows each has deleted so far.
--
-- PowerShell: Get-Content ./Flowbit/tools/LifecycleLoadTest/sql/retention-progress.sql | docker exec -i flowbit-load-pg psql -U flowbit -d <database>
-- Bash:       docker exec -i flowbit-load-pg psql -U flowbit -d <database> < Flowbit/tools/LifecycleLoadTest/sql/retention-progress.sql
WITH positions AS (
    SELECT p.key AS table_name,
           (p.value ->> 'finishedAt')::timestamptz AS finished_at,
           (p.value ->> 'instanceId')::bigint AS instance_id,
           (p.value ->> 'partialInstanceId')::bigint AS partial_instance_id
    FROM flowbit.retention_coordinator c,
         jsonb_each(COALESCE(c."ScanPositionsJson", '{}'::jsonb)) AS p
)
SELECT p.table_name, p.finished_at, p.partial_instance_id,
       (SELECT count(*) FROM flowbit.workflow_instances i
        WHERE i."FinishedAt" IS NOT NULL AND (i."FinishedAt", i."Id") <= (p.finished_at, p.instance_id)) AS instances_dealt_with,
       (SELECT count(*) FROM flowbit.retention_revisits r WHERE r."TableName" = p.table_name) AS queued
FROM positions p
ORDER BY p.table_name;

SELECT now() AS observed_at, c."CurrentRunJson" ->> 'status' AS run_status, c."NextScheduledAt",
       category ->> 'category' AS category, category ->> 'status' AS status,
       (category ->> 'deletedRows')::bigint AS deleted_rows, (category ->> 'protectedRows')::bigint AS protected_rows,
       (category ->> 'elapsedMilliseconds')::bigint AS work_ms
FROM flowbit.retention_coordinator c
LEFT JOIN LATERAL jsonb_array_elements(c."CurrentRunJson" -> 'categories') AS category ON TRUE
WHERE category ->> 'status' IS NULL OR category ->> 'status' <> 'keepForever';
