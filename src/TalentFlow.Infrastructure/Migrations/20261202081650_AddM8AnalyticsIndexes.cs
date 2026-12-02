using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentFlow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddM8AnalyticsIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ApplicationMovements_OrganizationId",
                table: "ApplicationMovements");

            migrationBuilder.CreateIndex(
                name: "IX_Interviews_Organization_Created_Status",
                table: "Interviews",
                columns: new[] { "OrganizationId", "CreatedAt", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Applications_Organization_AppliedAt",
                table: "Applications",
                columns: new[] { "OrganizationId", "AppliedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationMovements_Organization_Job_At",
                table: "ApplicationMovements",
                columns: new[] { "OrganizationId", "JobId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationMovements_Organization_ToStatus_At",
                table: "ApplicationMovements",
                columns: new[] { "OrganizationId", "ToStatus", "At" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Interviews_Organization_Created_Status",
                table: "Interviews");

            migrationBuilder.DropIndex(
                name: "IX_Applications_Organization_AppliedAt",
                table: "Applications");

            migrationBuilder.DropIndex(
                name: "IX_ApplicationMovements_Organization_Job_At",
                table: "ApplicationMovements");

            migrationBuilder.DropIndex(
                name: "IX_ApplicationMovements_Organization_ToStatus_At",
                table: "ApplicationMovements");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationMovements_OrganizationId",
                table: "ApplicationMovements",
                column: "OrganizationId");
        }
    }
}
