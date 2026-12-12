using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flowbit.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Retention that keeps up (PERF-01 phase 3). The four instance history categories scan
    /// finished instances in finish order from a saved position, one JSON document on the
    /// coordinator row, instead of by instance id from the lowest one in every scan.
    /// <c>retention_revisits</c> queues instances that a position passed and that still need a
    /// visit: they were locked when the scan reached them, or a deletion in another category
    /// released one of their rows.
    /// </summary>
    /// <remarks>
    /// Changes no column that a running host's prepared statement returns: retention names its
    /// columns. Stop every Worker before applying it: an older Worker beside a newer one would scan
    /// by id and never use the queue. Down drops both; an older Worker then starts its scans at the
    /// lowest id, as before.
    /// </remarks>
    public partial class AddRetentionScanPositions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ScanPositionsJson",
                schema: "flowbit",
                table: "retention_coordinator",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "retention_revisits",
                schema: "flowbit",
                columns: table => new
                {
                    TableName = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    InstanceId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_retention_revisits", x => new { x.TableName, x.InstanceId });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "retention_revisits",
                schema: "flowbit");

            migrationBuilder.DropColumn(
                name: "ScanPositionsJson",
                schema: "flowbit",
                table: "retention_coordinator");
        }
    }
}
