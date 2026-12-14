using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class AddFormPublishSchema : Migration
    {
        private static readonly string[] _formTenantKey = ["TenantId", "Id"];
        private static readonly string[] _tenantFormKey = ["TenantId", "FormId"];
        private static readonly string[] _formNumber = ["FormId", "Number"];
        private static readonly string[] _snapshotKey = ["FormId", "Version"];
        private static readonly string[] _snapshotInclude = ["TenantId"];
        private static readonly string[] _checkObservation = ["TenantId", "FormId", "DraftVersion", "BaselineToken", "CheckAttempt"];
        private static readonly string[] _dispatchInclude = ["CompletedAt", "IsDeleted", "TenantId", "FormId", "Status"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Forms_TenantId",
                table: "Forms");

            migrationBuilder.AddColumn<string>(
                name: "ContentHash",
                table: "FormDefinitions",
                type: "char(64)",
                unicode: false,
                fixedLength: true,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "CreatedBy",
                table: "FormDefinitions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "Number",
                table: "FormDefinitions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PublishedFromDraftVersion",
                table: "FormDefinitions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PublishedJson",
                table: "FormDefinitions",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RestoredFromNumber",
                table: "FormDefinitions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "FormDefinitions",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_Forms_Tenant",
                table: "Forms",
                columns: _formTenantKey);

            migrationBuilder.CreateTable(
                name: "FormDrafts",
                columns: table => new
                {
                    FormId = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    JsonData = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ContentHash = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FormDrafts", x => x.FormId);
                    table.UniqueConstraint("AK_FormDrafts_Tenant", x => new { x.TenantId, x.FormId });
                    table.ForeignKey(
                        name: "FK_FormDrafts_Form",
                        columns: x => new { x.TenantId, x.FormId },
                        principalTable: "Forms",
                        principalColumns: _formTenantKey,
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "FormPublications",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    FormId = table.Column<long>(type: "bigint", nullable: false),
                    Mode = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false, defaultValue: "publish"),
                    CheckAttempt = table.Column<long>(type: "bigint", nullable: true),
                    BaselineToken = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    DraftVersion = table.Column<long>(type: "bigint", nullable: false),
                    JsonData = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ContentHash = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    AcknowledgedFindingProofsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CheckedConsentVersion = table.Column<int>(type: "int", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RequestedBy_Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    RequestedBy_UserId = table.Column<long>(type: "bigint", nullable: true),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    FindingsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    FailureReason = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Outcome = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DefinitionId = table.Column<long>(type: "bigint", nullable: true),
                    DefinitionNumber = table.Column<long>(type: "bigint", nullable: true),
                    RequestedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CommittedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    FailureIntent = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    StageClaimUntil = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DeletedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FormPublications", x => x.Id);
                    table.CheckConstraint("CK_FormPublications_CheckStage", "\"Mode\" <> 'check' OR \"Status\" IN ('queued','checking','checked','refused','failed')");
                    table.ForeignKey(
                        name: "FK_FormPublications_Forms_FormId",
                        column: x => x.FormId,
                        principalTable: "Forms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_FormPublications_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "LegacyDraftUpgrades",
                columns: table => new
                {
                    FormId = table.Column<long>(type: "bigint", nullable: false),
                    DefinitionId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LegacyDraftUpgrades", x => new { x.FormId, x.DefinitionId });
                });

            migrationBuilder.CreateTable(
                name: "FormDraftOperations",
                columns: table => new
                {
                    FormId = table.Column<long>(type: "bigint", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Payload = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ContentHash = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    Label = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Note = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    TargetVersion = table.Column<long>(type: "bigint", nullable: true),
                    Actor_Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Actor_UserId = table.Column<long>(type: "bigint", nullable: true),
                    Channel = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    EditorSessionId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FormDraftOperations", x => new { x.FormId, x.Version });
                    table.CheckConstraint("CK_FormDraftOperations_Payload_Json", "ISJSON([Payload], VALUE) = 1");
                    table.ForeignKey(
                        name: "FK_FormDraftOperations_FormDraft",
                        columns: x => new { x.TenantId, x.FormId },
                        principalTable: "FormDrafts",
                        principalColumns: _tenantFormKey,
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FormDefinitions_FormId_Number",
                table: "FormDefinitions",
                columns: _formNumber,
                unique: true,
                filter: "\"Number\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_FormDraftOperations_FormId_Version",
                table: "FormDraftOperations",
                columns: _snapshotKey,
                filter: "[Kind] = N'snapshot'")
                .Annotation("SqlServer:Include", _snapshotInclude);

            migrationBuilder.CreateIndex(
                name: "IX_FormDraftOperations_TenantId_FormId",
                table: "FormDraftOperations",
                columns: _tenantFormKey);

            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_CheckObservation",
                table: "FormPublications",
                columns: _checkObservation,
                filter: "\"Mode\" = 'check'");

            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_Dispatch",
                table: "FormPublications",
                column: "Id",
                filter: "[CompletedAt] IS NULL AND [IsDeleted] = 0")
                .Annotation("SqlServer:Include", _dispatchInclude);

            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_FormId",
                table: "FormPublications",
                column: "FormId");

            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_Unfinished",
                table: "FormPublications",
                columns: _tenantFormKey,
                unique: true,
                filter: "[CompletedAt] IS NULL AND [Mode] = 'publish' AND [IsDeleted] = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FormDraftOperations");

            migrationBuilder.DropTable(
                name: "FormPublications");

            migrationBuilder.DropTable(
                name: "LegacyDraftUpgrades");

            migrationBuilder.DropTable(
                name: "FormDrafts");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_Forms_Tenant",
                table: "Forms");

            migrationBuilder.DropIndex(
                name: "IX_FormDefinitions_FormId_Number",
                table: "FormDefinitions");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                table: "FormDefinitions");

            migrationBuilder.DropColumn(
                name: "CreatedBy",
                table: "FormDefinitions");

            migrationBuilder.DropColumn(
                name: "Number",
                table: "FormDefinitions");

            migrationBuilder.DropColumn(
                name: "PublishedFromDraftVersion",
                table: "FormDefinitions");

            migrationBuilder.DropColumn(
                name: "PublishedJson",
                table: "FormDefinitions");

            migrationBuilder.DropColumn(
                name: "RestoredFromNumber",
                table: "FormDefinitions");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "FormDefinitions");

            migrationBuilder.CreateIndex(
                name: "IX_Forms_TenantId",
                table: "Forms",
                column: "TenantId");
        }
    }
}
