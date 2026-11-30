using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Modules.Delivery.Persistence.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class DeliveryHistory : Migration
    {
        private static readonly string[] _batchColumns = ["BatchKey", "CreatedAt"];
        private static readonly string[] _heldColumns = ["ProducerKind", "ProducerId"];
        private static readonly string[] _historyColumns = ["TenantId", "ProducerKind", "ProducerId", "CreatedAt"];
        private static readonly bool[] _historyDescending = [false, false, false, true];
        private static readonly string[] _planningKey = ["TenantId", "ProducerKind", "ProducerId", "TargetKind", "TargetId", "TriggerKey"];
        private static readonly string[] _attemptKey = ["DeliveryId", "AttemptNo"];
        private static readonly string[] _messageKey = ["TenantId", "EventKey"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "delivery");

            migrationBuilder.CreateTable(
                name: "DeliveryMessages",
                schema: "delivery",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    EventKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    EventType = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ContentType = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Content = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ContentBytes = table.Column<int>(type: "int", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeliveryMessages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DeliveryQuotas",
                schema: "delivery",
                columns: table => new
                {
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    QuotaKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    WindowStart = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Used = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeliveryQuotas", x => new { x.TenantId, x.QuotaKey, x.WindowStart });
                });

            migrationBuilder.CreateTable(
                name: "Deliveries",
                schema: "delivery",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    ProducerKind = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ProducerId = table.Column<long>(type: "bigint", nullable: false),
                    TargetKind = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    TargetId = table.Column<long>(type: "bigint", nullable: false),
                    TriggerKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    MessageId = table.Column<long>(type: "bigint", nullable: false),
                    Shape = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    BatchKey = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Run = table.Column<int>(type: "int", nullable: false),
                    CurrentJobId = table.Column<long>(type: "bigint", nullable: true),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastErrorCode = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    LastHttpStatus = table.Column<int>(type: "int", nullable: true),
                    FoldedCount = table.Column<int>(type: "int", nullable: true),
                    FirstEventAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Deliveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Deliveries_DeliveryMessages_MessageId",
                        column: x => x.MessageId,
                        principalSchema: "delivery",
                        principalTable: "DeliveryMessages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DeliveryAttempts",
                schema: "delivery",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    DeliveryId = table.Column<long>(type: "bigint", nullable: false),
                    Run = table.Column<int>(type: "int", nullable: false),
                    AttemptNo = table.Column<int>(type: "int", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DurationMs = table.Column<int>(type: "int", nullable: true),
                    Outcome = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    HttpStatus = table.Column<int>(type: "int", nullable: true),
                    RequestHeadersJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ResponseHeadersJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ResponseBody = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ErrorCode = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RequestId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    IsManualResend = table.Column<bool>(type: "bit", nullable: false),
                    TriggeredByUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeliveryAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeliveryAttempts_Deliveries_DeliveryId",
                        column: x => x.DeliveryId,
                        principalSchema: "delivery",
                        principalTable: "Deliveries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_BatchKey_CreatedAt",
                schema: "delivery",
                table: "Deliveries",
                columns: _batchColumns,
                filter: "\"Status\" IN ('pending','retrying') AND \"BatchKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_CompletedAt",
                schema: "delivery",
                table: "Deliveries",
                column: "CompletedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_ProducerKind_ProducerId",
                schema: "delivery",
                table: "Deliveries",
                columns: _heldColumns,
                filter: "\"Status\" = 'blocked'");

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_TenantId_ProducerKind_ProducerId_CreatedAt",
                schema: "delivery",
                table: "Deliveries",
                columns: _historyColumns,
                descending: _historyDescending);

            migrationBuilder.CreateIndex(
                name: "IX_Deliveries_TenantId_ProducerKind_ProducerId_TargetKind_TargetId_TriggerKey",
                schema: "delivery",
                table: "Deliveries",
                columns: _planningKey,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DeliveryAttempts_DeliveryId_AttemptNo",
                schema: "delivery",
                table: "DeliveryAttempts",
                columns: _attemptKey,
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DeliveryMessages_TenantId_EventKey",
                schema: "delivery",
                table: "DeliveryMessages",
                columns: _messageKey,
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeliveryAttempts",
                schema: "delivery");

            migrationBuilder.DropTable(
                name: "DeliveryQuotas",
                schema: "delivery");

            migrationBuilder.DropTable(
                name: "Deliveries",
                schema: "delivery");

            migrationBuilder.DropTable(
                name: "DeliveryMessages",
                schema: "delivery");
        }
    }
}
