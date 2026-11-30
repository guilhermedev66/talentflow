using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentFlow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPipelineM5 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CurrentStageId",
                table: "Applications",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<int>(
                name: "ReopenCount",
                table: "Applications",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StageEnteredAt",
                table: "Applications",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<Guid>(
                name: "StageId",
                table: "ApplicationEvents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ApplicationNotes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AuthorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Visibility = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApplicationNotes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ApplicationNotes_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ApplicationNotes_AspNetUsers_AuthorUserId",
                        column: x => x.AuthorUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ApplicationNotes_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "JobStages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Order = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    VisibleToCandidate = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobStages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_JobStages_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JobStages_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ApplicationMovements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromStageId = table.Column<Guid>(type: "uuid", nullable: true),
                    ToStageId = table.Column<Guid>(type: "uuid", nullable: true),
                    FromStatus = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ToStatus = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApplicationMovements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ApplicationMovements_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ApplicationMovements_AspNetUsers_ByUserId",
                        column: x => x.ByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ApplicationMovements_JobStages_FromStageId",
                        column: x => x.FromStageId,
                        principalTable: "JobStages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ApplicationMovements_JobStages_ToStageId",
                        column: x => x.ToStageId,
                        principalTable: "JobStages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ApplicationMovements_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Evaluations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    StageId = table.Column<Guid>(type: "uuid", nullable: false),
                    EvaluatorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Recommendation = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CriteriaScoresJson = table.Column<string>(type: "jsonb", nullable: false),
                    Comment = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Evaluations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Evaluations_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Evaluations_AspNetUsers_EvaluatorUserId",
                        column: x => x.EvaluatorUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Evaluations_JobStages_StageId",
                        column: x => x.StageId,
                        principalTable: "JobStages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Evaluations_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Applications_CurrentStageId",
                table: "Applications",
                column: "CurrentStageId");

            migrationBuilder.CreateIndex(
                name: "IX_Applications_JobId_CurrentStageId",
                table: "Applications",
                columns: new[] { "JobId", "CurrentStageId" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationEvents_StageId",
                table: "ApplicationEvents",
                column: "StageId");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationMovements_ApplicationId_At",
                table: "ApplicationMovements",
                columns: new[] { "ApplicationId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationMovements_ByUserId",
                table: "ApplicationMovements",
                column: "ByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationMovements_FromStageId",
                table: "ApplicationMovements",
                column: "FromStageId");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationMovements_OrganizationId",
                table: "ApplicationMovements",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationMovements_ToStageId",
                table: "ApplicationMovements",
                column: "ToStageId");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationNotes_ApplicationId_CreatedAt",
                table: "ApplicationNotes",
                columns: new[] { "ApplicationId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationNotes_AuthorUserId",
                table: "ApplicationNotes",
                column: "AuthorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationNotes_OrganizationId",
                table: "ApplicationNotes",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "IX_Evaluations_ApplicationId_StageId_EvaluatorUserId",
                table: "Evaluations",
                columns: new[] { "ApplicationId", "StageId", "EvaluatorUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Evaluations_EvaluatorUserId",
                table: "Evaluations",
                column: "EvaluatorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Evaluations_OrganizationId",
                table: "Evaluations",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "IX_Evaluations_StageId",
                table: "Evaluations",
                column: "StageId");

            migrationBuilder.CreateIndex(
                name: "IX_JobStages_JobId_Order",
                table: "JobStages",
                columns: new[] { "JobId", "Order" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_JobStages_OneHired",
                table: "JobStages",
                column: "JobId",
                unique: true,
                filter: "\"Kind\" = 'Hired'");

            migrationBuilder.CreateIndex(
                name: "IX_JobStages_OrganizationId",
                table: "JobStages",
                column: "OrganizationId");

            // Backfill: every existing job gets the default 7-stage pipeline and every existing application starts at its Application stage.
            migrationBuilder.Sql("""
                INSERT INTO "JobStages" ("Id","JobId","OrganizationId","Name","Order","Kind","VisibleToCandidate")
                SELECT gen_random_uuid(), j."Id", j."OrganizationId", t."StageName", t."Ord", t."StageKind", t."Vis"
                FROM "Jobs" j
                CROSS JOIN (VALUES
                    ('Application', 1, 'Application', TRUE),
                    ('Resume Screening', 2, 'ResumeScreening', FALSE),
                    ('Assessment', 3, 'Assessment', TRUE),
                    ('HR Interview', 4, 'Interview', TRUE),
                    ('Technical Interview', 5, 'Interview', TRUE),
                    ('Offer', 6, 'Offer', TRUE),
                    ('Hired', 7, 'Hired', TRUE)) AS t("StageName","Ord","StageKind","Vis");
                """);
            migrationBuilder.Sql("""
                UPDATE "Applications" a SET "CurrentStageId" = s."Id", "StageEnteredAt" = a."AppliedAt"
                FROM "JobStages" s WHERE s."JobId" = a."JobId" AND s."Kind" = 'Application';
                """);
            // Stage names are unique per job, case-insensitively.
            migrationBuilder.Sql("""CREATE UNIQUE INDEX "IX_JobStages_JobId_LowerName" ON "JobStages" ("JobId", lower("Name"));""");

            migrationBuilder.AddForeignKey(
                name: "FK_ApplicationEvents_JobStages_StageId",
                table: "ApplicationEvents",
                column: "StageId",
                principalTable: "JobStages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Applications_JobStages_CurrentStageId",
                table: "Applications",
                column: "CurrentStageId",
                principalTable: "JobStages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ApplicationEvents_JobStages_StageId",
                table: "ApplicationEvents");

            migrationBuilder.DropForeignKey(
                name: "FK_Applications_JobStages_CurrentStageId",
                table: "Applications");

            migrationBuilder.DropTable(
                name: "ApplicationMovements");

            migrationBuilder.DropTable(
                name: "ApplicationNotes");

            migrationBuilder.DropTable(
                name: "Evaluations");

            migrationBuilder.DropTable(
                name: "JobStages");

            migrationBuilder.DropIndex(
                name: "IX_Applications_CurrentStageId",
                table: "Applications");

            migrationBuilder.DropIndex(
                name: "IX_Applications_JobId_CurrentStageId",
                table: "Applications");

            migrationBuilder.DropIndex(
                name: "IX_ApplicationEvents_StageId",
                table: "ApplicationEvents");

            migrationBuilder.DropColumn(
                name: "CurrentStageId",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "ReopenCount",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "StageEnteredAt",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "StageId",
                table: "ApplicationEvents");
        }
    }
}
