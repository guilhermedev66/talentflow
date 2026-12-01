using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentFlow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FixJobStageUniqueIndexesM5 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_JobStages_OneApplication",
                table: "JobStages",
                column: "JobId",
                unique: true,
                filter: "\"Kind\" = 'Application'");

            migrationBuilder.CreateIndex(
                name: "IX_JobStages_OneOffer",
                table: "JobStages",
                column: "JobId",
                unique: true,
                filter: "\"Kind\" = 'Offer'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_JobStages_OneApplication",
                table: "JobStages");

            migrationBuilder.DropIndex(
                name: "IX_JobStages_OneOffer",
                table: "JobStages");
        }
    }
}
