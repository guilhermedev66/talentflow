using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentFlow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddApplicationsM4 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ScanAttempts",
                table: "ResumeFiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ScanStatus",
                table: "ResumeFiles",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Pending");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ScannedAt",
                table: "ResumeFiles",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScannedSha256",
                table: "ResumeFiles",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Applications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CandidateUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    AppliedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    WithdrawnAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    WithdrawReason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    CoverLetter = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    JobTitleSnapshot = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    OrganizationNameSnapshot = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CoreSnapshot = table.Column<string>(type: "jsonb", nullable: false),
                    DetailsSnapshot = table.Column<string>(type: "jsonb", nullable: true),
                    ContactSnapshot = table.Column<string>(type: "jsonb", nullable: true),
                    ShareProfileDetails = table.Column<bool>(type: "boolean", nullable: false),
                    ShareContactInfo = table.Column<bool>(type: "boolean", nullable: false),
                    ConsentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsentVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ResumeFileId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResumeSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ResumeContentType = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    ResumeSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    RetainUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    IdempotencyBodyHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Applications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Applications_AspNetUsers_CandidateUserId",
                        column: x => x.CandidateUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Applications_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Applications_ResumeFiles_ResumeFileId",
                        column: x => x.ResumeFileId,
                        principalTable: "ResumeFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ApplicationEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ByUserId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApplicationEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ApplicationEvents_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationEvents_ApplicationId_At",
                table: "ApplicationEvents",
                columns: new[] { "ApplicationId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationEvents_OrganizationId",
                table: "ApplicationEvents",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "IX_Applications_CandidateUserId_AppliedAt",
                table: "Applications",
                columns: new[] { "CandidateUserId", "AppliedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Applications_Idempotency",
                table: "Applications",
                columns: new[] { "CandidateUserId", "JobId", "IdempotencyKey" },
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Applications_JobId_CandidateUserId",
                table: "Applications",
                columns: new[] { "JobId", "CandidateUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Applications_OrganizationId_JobId_AppliedAt",
                table: "Applications",
                columns: new[] { "OrganizationId", "JobId", "AppliedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Applications_ResumeFileId",
                table: "Applications",
                column: "ResumeFileId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ApplicationEvents");

            migrationBuilder.DropTable(
                name: "Applications");

            migrationBuilder.DropColumn(
                name: "ScanAttempts",
                table: "ResumeFiles");

            migrationBuilder.DropColumn(
                name: "ScanStatus",
                table: "ResumeFiles");

            migrationBuilder.DropColumn(
                name: "ScannedAt",
                table: "ResumeFiles");

            migrationBuilder.DropColumn(
                name: "ScannedSha256",
                table: "ResumeFiles");
        }
    }
}
