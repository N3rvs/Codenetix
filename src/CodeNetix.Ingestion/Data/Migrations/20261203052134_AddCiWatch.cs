using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CodeNetix.Ingestion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCiWatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ing_ci_failures",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    repository = table.Column<string>(type: "TEXT", nullable: false),
                    workflow_id = table.Column<long>(type: "INTEGER", nullable: false),
                    workflow = table.Column<string>(type: "TEXT", nullable: false),
                    workflow_run_id = table.Column<long>(type: "INTEGER", nullable: false),
                    run_number = table.Column<long>(type: "INTEGER", nullable: false),
                    branch = table.Column<string>(type: "TEXT", nullable: false),
                    head_sha = table.Column<string>(type: "TEXT", nullable: false),
                    @event = table.Column<string>(name: "event", type: "TEXT", nullable: false),
                    conclusion = table.Column<string>(type: "TEXT", nullable: false),
                    run_url = table.Column<string>(type: "TEXT", nullable: false),
                    failed_at = table.Column<long>(type: "INTEGER", nullable: false),
                    detected_at = table.Column<long>(type: "INTEGER", nullable: false),
                    outcome = table.Column<string>(type: "TEXT", nullable: false),
                    detail = table.Column<string>(type: "TEXT", nullable: true),
                    event_id = table.Column<Guid>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ing_ci_failures", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ing_ci_watched_repos",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    full_name = table.Column<string>(type: "TEXT", nullable: false),
                    owner = table.Column<string>(type: "TEXT", nullable: false),
                    repo = table.Column<string>(type: "TEXT", nullable: false),
                    watched_since = table.Column<long>(type: "INTEGER", nullable: false),
                    status = table.Column<string>(type: "TEXT", nullable: false),
                    branch = table.Column<string>(type: "TEXT", nullable: true),
                    message = table.Column<string>(type: "TEXT", nullable: true),
                    last_checked_at = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ing_ci_watched_repos", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_ing_ci_failures_detected_at",
                table: "ing_ci_failures",
                column: "detected_at");

            migrationBuilder.CreateIndex(
                name: "ux_ing_ci_failures_repo_run_id",
                table: "ing_ci_failures",
                columns: new[] { "repository", "workflow_run_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_ing_ci_watched_repos_full_name",
                table: "ing_ci_watched_repos",
                column: "full_name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ing_ci_failures");

            migrationBuilder.DropTable(
                name: "ing_ci_watched_repos");
        }
    }
}
