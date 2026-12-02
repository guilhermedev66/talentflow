using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TalentFlow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddM8MaintenanceStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DataRequests_OnePendingDeletionPerUser",
                table: "DataRequests");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PurgeLeaseUntil",
                table: "ResumeFiles",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PurgeStatus",
                table: "ResumeFiles",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Active");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TerminalAt",
                table: "Notifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("UPDATE \"Notifications\" SET \"TerminalAt\" = COALESCE(\"SentAt\", \"CreatedAt\") WHERE \"DeliveryStatus\" IN ('Sent', 'Dead')");

            migrationBuilder.AddColumn<int>(
                name: "AttemptCount",
                table: "DataRequests",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Checkpoint",
                table: "DataRequests",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ExecutionStartedAt",
                table: "DataRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastErrorCode",
                table: "DataRequests",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LockedUntil",
                table: "DataRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextAttemptAt",
                table: "DataRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                table: "DataRequests",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.CreateIndex(
                name: "IX_ResumeFiles_PurgeLease",
                table: "ResumeFiles",
                column: "PurgeLeaseUntil",
                filter: "\"PurgeStatus\" = 'PurgePending'");

            migrationBuilder.CreateIndex(
                name: "IX_RefreshTokens_CreatedAt",
                table: "RefreshTokens",
                column: "CreatedAt",
                filter: "\"CreatedByIp\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RefreshTokens_ExpiresAt",
                table: "RefreshTokens",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_NormalizedEmail",
                table: "OrganizationInvitations",
                column: "NormalizedEmail");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_TerminalRetention",
                table: "Notifications",
                column: "TerminalAt",
                filter: "\"TerminalAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_DataRequests_DeletionQueue",
                table: "DataRequests",
                column: "ScheduledFor",
                filter: "\"Type\" = 'Deletion' AND \"Status\" IN ('Pending', 'Executing')");

            migrationBuilder.CreateIndex(
                name: "IX_DataRequests_OnePendingDeletionPerUser",
                table: "DataRequests",
                column: "UserId",
                unique: true,
                filter: "\"Type\" = 'Deletion' AND \"Status\" IN ('Pending', 'Executing', 'Failed')");

            migrationBuilder.CreateIndex(
                name: "IX_AuditEvents_IpRetention",
                table: "AuditEvents",
                column: "At",
                filter: "\"Ip\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AuditEvents_Organization_At_Id",
                table: "AuditEvents",
                columns: new[] { "OrganizationId", "At", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_Applications_Retention",
                table: "Applications",
                columns: new[] { "RetainUntil", "Id" },
                filter: "\"RetainUntil\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ResumeFiles_PurgeLease",
                table: "ResumeFiles");

            migrationBuilder.DropIndex(
                name: "IX_RefreshTokens_CreatedAt",
                table: "RefreshTokens");

            migrationBuilder.DropIndex(
                name: "IX_RefreshTokens_ExpiresAt",
                table: "RefreshTokens");

            migrationBuilder.DropIndex(
                name: "IX_OrganizationInvitations_NormalizedEmail",
                table: "OrganizationInvitations");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_TerminalRetention",
                table: "Notifications");

            migrationBuilder.DropIndex(
                name: "IX_DataRequests_DeletionQueue",
                table: "DataRequests");

            migrationBuilder.DropIndex(
                name: "IX_DataRequests_OnePendingDeletionPerUser",
                table: "DataRequests");

            migrationBuilder.DropIndex(
                name: "IX_AuditEvents_IpRetention",
                table: "AuditEvents");

            migrationBuilder.DropIndex(
                name: "IX_AuditEvents_Organization_At_Id",
                table: "AuditEvents");

            migrationBuilder.DropIndex(
                name: "IX_Applications_Retention",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "PurgeLeaseUntil",
                table: "ResumeFiles");

            migrationBuilder.DropColumn(
                name: "PurgeStatus",
                table: "ResumeFiles");

            migrationBuilder.DropColumn(
                name: "TerminalAt",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "AttemptCount",
                table: "DataRequests");

            migrationBuilder.DropColumn(
                name: "Checkpoint",
                table: "DataRequests");

            migrationBuilder.DropColumn(
                name: "ExecutionStartedAt",
                table: "DataRequests");

            migrationBuilder.DropColumn(
                name: "LastErrorCode",
                table: "DataRequests");

            migrationBuilder.DropColumn(
                name: "LockedUntil",
                table: "DataRequests");

            migrationBuilder.DropColumn(
                name: "NextAttemptAt",
                table: "DataRequests");

            migrationBuilder.DropColumn(
                name: "xmin",
                table: "DataRequests");

            migrationBuilder.CreateIndex(
                name: "IX_DataRequests_OnePendingDeletionPerUser",
                table: "DataRequests",
                column: "UserId",
                unique: true,
                filter: "\"Type\" = 'Deletion' AND \"Status\" = 'Pending'");
        }
    }
}
