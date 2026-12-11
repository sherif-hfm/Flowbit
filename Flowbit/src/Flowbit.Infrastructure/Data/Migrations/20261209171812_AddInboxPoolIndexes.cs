using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flowbit.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Builds the two indexes through which the inbox selects open pool tasks (PERF-01):
    /// <c>IX_user_tasks_open_pool_roles</c>, a GIN index on the lowercased roles of active,
    /// unassigned tasks, and <c>IX_user_tasks_open_pool_no_roles</c>, on active, unassigned tasks
    /// without roles, which every actor may see.
    /// </summary>
    /// <remarks>
    /// The inbox once read every active task and only then applied the assignee and the roles, so
    /// every inbox cost all open work. It now selects its candidates first: the actor's own tasks
    /// through the existing lowercase assignee and owner indexes, and pool tasks through these. Both
    /// are partial, so they hold only open pool work. Each is built with
    /// <c>CREATE INDEX CONCURRENTLY</c> outside a transaction, so reads and writes continue; a build
    /// that stopped partway leaves an invalid index, which is dropped before building again, so a
    /// stopped run is finished by applying the migration again.
    /// </remarks>
    public partial class AddInboxPoolIndexes : Migration
    {
        private static readonly string[] IndexNames =
        [
            "IX_user_tasks_open_pool_roles",
            "IX_user_tasks_open_pool_no_roles"
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var name in IndexNames)
            {
                migrationBuilder.Sql(ReadsAtScaleIndexes.DropIfInvalid(name), suppressTransaction: true);
            }

            migrationBuilder.Sql(
                """
                CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_user_tasks_open_pool_roles"
                ON flowbit.user_tasks USING gin (flowbit.lower_text_array("Roles"))
                WHERE "Status" = 'active' AND "Assignee" IS NULL;
                """,
                suppressTransaction: true);
            migrationBuilder.Sql(
                """
                CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_user_tasks_open_pool_no_roles"
                ON flowbit.user_tasks ("UpdatedAt" DESC, "Id" DESC)
                WHERE "Status" = 'active' AND "Assignee" IS NULL AND cardinality("Roles") = 0;
                """,
                suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var name in IndexNames)
            {
                migrationBuilder.Sql(
                    $"DROP INDEX CONCURRENTLY IF EXISTS flowbit.\"{name}\";",
                    suppressTransaction: true);
            }
        }
    }
}
