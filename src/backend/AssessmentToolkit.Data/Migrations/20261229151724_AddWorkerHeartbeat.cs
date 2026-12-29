using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AssessmentToolkit.Data.Migrations;

[DbContext(typeof(AssessmentDbContext))]
[Migration("20261229151724_AddWorkerHeartbeat")]
public sealed class AddWorkerHeartbeat : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "worker_heartbeat",
            schema: "core",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_worker_heartbeat", row => row.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "worker_heartbeat", schema: "core");
}
