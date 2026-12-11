using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flowbit.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Adds <c>flowbit.lower_text_array(text[])</c>, an array with each element in lowercase, for
    /// the inbox's index on the roles of open pool tasks (PERF-01). The inbox compares roles
    /// without case, as <c>lower()</c> of each stored role against the roles the API lowercases;
    /// an index can serve that comparison only through an immutable function of the column.
    /// </summary>
    /// <remarks>
    /// It is <c>IMMUTABLE</c> like <c>lower()</c> itself, and <c>PARALLEL SAFE</c>. It keeps the
    /// order and the null elements of its argument, and returns an empty array for an empty or
    /// null one. Built-ins are named with <c>pg_catalog</c> so that no <c>search_path</c> can change
    /// what an index on it holds.
    /// </remarks>
    public partial class AddLowerTextArrayFunction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION flowbit.lower_text_array(roles text[])
                RETURNS text[]
                LANGUAGE sql
                IMMUTABLE
                PARALLEL SAFE
                AS $function$
                    SELECT COALESCE(
                        pg_catalog.array_agg(pg_catalog.lower(item.element) ORDER BY item.position),
                        '{}'::text[])
                    FROM pg_catalog.unnest(roles) WITH ORDINALITY AS item(element, position)
                $function$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS flowbit.lower_text_array(text[]);");
        }
    }
}
