using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flowbit.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Builds <c>IX_gateway_executions_InstanceId</c>, an index on every gateway execution of an
    /// instance (PERF-01). Routing and instance detail read all of an instance's executions, and
    /// the cascade from <c>workflow_instances</c> finds them by instance, but the only indexes that
    /// started with <c>InstanceId</c> held active rows, so each of those reads scanned the table.
    /// </summary>
    /// <remarks>
    /// The build reads the whole table, so it runs outside a transaction with
    /// <c>CREATE INDEX CONCURRENTLY</c>, which lets reads and writes continue: on 2 million rows it
    /// took 3.7 seconds while purchase requests ran, and no session waited on a lock. A concurrent
    /// build that stopped partway leaves an invalid index, which this drops before building again,
    /// so a run that stops partway is finished by applying the migration again.
    /// </remarks>
    public partial class AddGatewayExecutionInstanceIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $invalid$
                BEGIN
                    IF EXISTS (
                        SELECT 1
                        FROM pg_index AS i
                        JOIN pg_class AS c ON c.oid = i.indexrelid
                        JOIN pg_namespace AS n ON n.oid = c.relnamespace
                        WHERE n.nspname = 'flowbit'
                          AND c.relname = 'IX_gateway_executions_InstanceId'
                          AND NOT i.indisvalid) THEN
                        DROP INDEX flowbit."IX_gateway_executions_InstanceId";
                    END IF;
                END
                $invalid$;
                """,
                suppressTransaction: true);

            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY IF NOT EXISTS \"IX_gateway_executions_InstanceId\" "
                + "ON flowbit.\"gateway_executions\" (\"InstanceId\");",
                suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS flowbit.\"IX_gateway_executions_InstanceId\";",
                suppressTransaction: true);
        }
    }
}
