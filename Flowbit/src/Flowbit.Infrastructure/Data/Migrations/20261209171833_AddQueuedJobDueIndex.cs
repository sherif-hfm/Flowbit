using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flowbit.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Builds <c>IX_workflow_jobs_queued_due</c>, an index on the due time of queued and retrying
    /// jobs (PERF-01). The Worker's wake-up and the queue statistics look for the earliest or the
    /// due queued jobs, and the only index on the due time led with the queue class and priority,
    /// so with 150,000 future timer jobs each poll read every job: 66 and 80 ms, against under
    /// 0.1 ms with this index.
    /// </summary>
    /// <remarks>
    /// Built with <c>CREATE INDEX CONCURRENTLY</c> outside a transaction, so jobs keep being written
    /// while it builds; a build that stopped partway leaves an invalid index, which is dropped
    /// before building again.
    /// </remarks>
    public partial class AddQueuedJobDueIndex : Migration
    {
        private const string IndexName = "IX_workflow_jobs_queued_due";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ReadsAtScaleIndexes.DropIfInvalid(IndexName), suppressTransaction: true);
            migrationBuilder.Sql(
                """
                CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_workflow_jobs_queued_due"
                ON flowbit.workflow_jobs ("DueAt", "Id")
                WHERE "Status" IN ('queued', 'retry');
                """,
                suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS flowbit.\"{IndexName}\";",
                suppressTransaction: true);
        }
    }
}
