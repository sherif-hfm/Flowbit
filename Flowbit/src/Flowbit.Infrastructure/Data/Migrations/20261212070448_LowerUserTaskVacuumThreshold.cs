using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flowbit.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Autovacuums <c>user_tasks</c> once dead rows reach 1% of the table instead of PostgreSQL's
    /// default 20% (PERF-01). <c>IX_user_tasks_open_pool_roles</c> is a GIN index, whose scans cannot
    /// mark an entry dead, so an entry for a task that left its pool stays until a vacuum removes
    /// it, and every inbox of a role pool reads it. On 5 million tasks the default waited for about a
    /// million dead rows, while an empty pool's inbox grew from 0.09 to 45 ms.
    /// </summary>
    /// <remarks>
    /// Sets <c>autovacuum_vacuum_scale_factor</c> only when the table has no value of its own, so a
    /// value a deployment set itself stays; Down resets only the value Up set. It changes no column
    /// and takes a <c>SHARE UPDATE EXCLUSIVE</c> lock, which no transition waits for: hosts may keep
    /// running. The lock waits for a manual <c>VACUUM</c> of the table, or an autovacuum that
    /// prevents transaction ID wraparound, to finish; PostgreSQL cancels any other autovacuum of it.
    /// </remarks>
    public partial class LowerUserTaskVacuumThreshold : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $vacuum$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1
                        FROM pg_class AS c, unnest(c.reloptions) AS o(option)
                        WHERE c.oid = 'flowbit.user_tasks'::regclass
                          AND o.option LIKE 'autovacuum\_vacuum\_scale\_factor=%') THEN
                        ALTER TABLE flowbit.user_tasks SET (autovacuum_vacuum_scale_factor = 0.01);
                    END IF;
                END
                $vacuum$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $vacuum$
                BEGIN
                    IF EXISTS (
                        SELECT 1
                        FROM pg_class AS c, unnest(c.reloptions) AS o(option)
                        WHERE c.oid = 'flowbit.user_tasks'::regclass
                          AND o.option = 'autovacuum_vacuum_scale_factor=0.01') THEN
                        ALTER TABLE flowbit.user_tasks RESET (autovacuum_vacuum_scale_factor);
                    END IF;
                END
                $vacuum$;
                """);
        }
    }
}
