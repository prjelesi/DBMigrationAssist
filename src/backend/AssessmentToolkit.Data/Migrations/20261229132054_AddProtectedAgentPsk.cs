using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AssessmentToolkit.Data.Migrations
{
    [DbContext(typeof(AssessmentDbContext))]
    [Migration("20261229132054_AddProtectedAgentPsk")]
    public partial class AddProtectedAgentPsk : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PskProtected",
                schema: "assessment",
                table: "agent",
                type: "text",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PskProtected",
                schema: "assessment",
                table: "agent");
        }
    }
}
