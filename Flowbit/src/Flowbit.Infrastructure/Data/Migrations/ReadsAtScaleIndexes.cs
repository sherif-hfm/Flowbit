namespace Flowbit.Infrastructure.Data.Migrations;

/// <summary>
/// SQL shared by the indexes of PERF-01 phase 2, which are built with <c>CREATE INDEX
/// CONCURRENTLY</c> outside a transaction, as <c>AddGatewayExecutionInstanceIndex</c> builds its own.
/// </summary>
internal static class ReadsAtScaleIndexes
{
    /// <summary>
    /// Drops the index when a concurrent build that stopped partway left it invalid, so that
    /// <c>CREATE INDEX CONCURRENTLY IF NOT EXISTS</c> builds it again rather than keeping it.
    /// </summary>
    public static string DropIfInvalid(string name) => $$"""
        DO $invalid$
        BEGIN
            IF EXISTS (
                SELECT 1
                FROM pg_index AS i
                JOIN pg_class AS c ON c.oid = i.indexrelid
                JOIN pg_namespace AS n ON n.oid = c.relnamespace
                WHERE n.nspname = 'flowbit'
                  AND c.relname = '{{name}}'
                  AND NOT i.indisvalid) THEN
                DROP INDEX flowbit."{{name}}";
            END IF;
        END
        $invalid$;
        """;
}
