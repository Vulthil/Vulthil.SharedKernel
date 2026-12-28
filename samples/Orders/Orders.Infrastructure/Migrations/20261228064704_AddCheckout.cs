using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Orders.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261228064704_AddCheckout : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Checkout",
            table: "Orders",
            type: "character varying(20)",
            maxLength: 20,
            nullable: false,
            defaultValue: "None");

        migrationBuilder.AddColumn<uint>(
            name: "xmin",
            table: "Orders",
            type: "xid",
            rowVersion: true,
            nullable: false,
            defaultValue: 0u);

        migrationBuilder.CreateTable(
            name: "varig_events",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                EventName = table.Column<string>(type: "text", nullable: false),
                CorrelationKey = table.Column<string>(type: "text", nullable: false),
                Payload = table.Column<string>(type: "text", nullable: false),
                PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                NewestRunNumber = table.Column<long>(type: "bigint", nullable: true),
                TraceParent = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                TraceState = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_varig_events", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "varig_outbox",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                WorkflowId = table.Column<string>(type: "text", nullable: false),
                MessageName = table.Column<string>(type: "text", nullable: false),
                TraceParent = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                TraceState = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                Payload = table.Column<string>(type: "text", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                LastError = table.Column<string>(type: "text", nullable: true),
                LeaseId = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseOwner = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_varig_outbox", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "varig_workflow_runs",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                Number = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                WorkflowName = table.Column<string>(type: "text", nullable: false),
                WorkflowVersion = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                ParentWorkflowId = table.Column<string>(type: "text", nullable: true),
                TraceParent = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                TraceState = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                Input = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                WakeAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LeaseId = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseOwner = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CancelRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CancelReason = table.Column<string>(type: "text", nullable: true),
                Result = table.Column<string>(type: "text", nullable: true),
                ErrorType = table.Column<string>(type: "text", nullable: true),
                ErrorMessage = table.Column<string>(type: "text", nullable: true),
                ErrorStackTrace = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_varig_workflow_runs", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "varig_event_waits",
            columns: table => new
            {
                WorkflowId = table.Column<string>(type: "text", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                EventName = table.Column<string>(type: "text", nullable: false),
                CorrelationKey = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_varig_event_waits", x => new { x.WorkflowId, x.Name });
                table.ForeignKey(
                    name: "FK_varig_event_waits_varig_workflow_runs_WorkflowId",
                    column: x => x.WorkflowId,
                    principalTable: "varig_workflow_runs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "varig_journal_entries",
            columns: table => new
            {
                WorkflowId = table.Column<string>(type: "text", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Attempt = table.Column<int>(type: "integer", nullable: false),
                DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Result = table.Column<string>(type: "text", nullable: true),
                EventId = table.Column<Guid>(type: "uuid", nullable: true),
                ErrorType = table.Column<string>(type: "text", nullable: true),
                ErrorMessage = table.Column<string>(type: "text", nullable: true),
                ErrorStackTrace = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_varig_journal_entries", x => new { x.WorkflowId, x.Name });
                table.ForeignKey(
                    name: "FK_varig_journal_entries_varig_workflow_runs_WorkflowId",
                    column: x => x.WorkflowId,
                    principalTable: "varig_workflow_runs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_varig_event_waits_EventName_CorrelationKey",
            table: "varig_event_waits",
            columns: new[] { "EventName", "CorrelationKey" });

        migrationBuilder.CreateIndex(
            name: "IX_varig_events_EventName_CorrelationKey_PublishedAt",
            table: "varig_events",
            columns: new[] { "EventName", "CorrelationKey", "PublishedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_varig_events_PublishedAt",
            table: "varig_events",
            column: "PublishedAt");

        migrationBuilder.CreateIndex(
            name: "IX_varig_outbox_DueAt",
            table: "varig_outbox",
            column: "DueAt");

        migrationBuilder.CreateIndex(
            name: "IX_varig_workflow_runs_FinishedAt",
            table: "varig_workflow_runs",
            column: "FinishedAt");

        migrationBuilder.CreateIndex(
            name: "IX_varig_workflow_runs_Number",
            table: "varig_workflow_runs",
            column: "Number",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_varig_workflow_runs_ParentWorkflowId",
            table: "varig_workflow_runs",
            column: "ParentWorkflowId");

        migrationBuilder.CreateIndex(
            name: "IX_varig_workflow_runs_WakeAt",
            table: "varig_workflow_runs",
            column: "WakeAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "varig_event_waits");

        migrationBuilder.DropTable(
            name: "varig_events");

        migrationBuilder.DropTable(
            name: "varig_journal_entries");

        migrationBuilder.DropTable(
            name: "varig_outbox");

        migrationBuilder.DropTable(
            name: "varig_workflow_runs");

        migrationBuilder.DropColumn(
            name: "Checkout",
            table: "Orders");

        migrationBuilder.DropColumn(
            name: "xmin",
            table: "Orders");
    }
}
