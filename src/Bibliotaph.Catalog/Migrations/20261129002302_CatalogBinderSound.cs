using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bibliotaph.Catalog.Migrations;

/// <summary>
/// How a binder's audio item plays, and how loud. A Bibliotaph from before these columns that synced with one that
/// has them took the two fields for cleared and timed the clearing; that is forgotten here, so what another device
/// set comes in rather than being wiped.
/// </summary>
public partial class _20261129002302_CatalogBinderSound : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "play_as",
            table: "session_item",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "volume",
            table: "session_item",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.Sql("""
            UPDATE sync_state SET fields_json = json_remove(fields_json, '$.playAs', '$.volume')
            WHERE key LIKE 'bi:%' AND (fields_json LIKE '%"playAs"%' OR fields_json LIKE '%"volume"%');
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "play_as",
            table: "session_item");

        migrationBuilder.DropColumn(
            name: "volume",
            table: "session_item");
    }
}
