using Endatix.Framework.Scripts;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class FinalizeDefinitionNumbers : Migration
    {
        private static readonly string[] _formNumberColumns = ["FormId", "Number"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "LegacyDraftUpgrades", "Forms", "FormDefinitions", "Submissions", "FormDrafts", "FormDraftOperations", "FormPublications" IN SHARE ROW EXCLUSIVE MODE;
                DO $cutover$ BEGIN
                    IF EXISTS (SELECT 1 FROM "LegacyDraftUpgrades") THEN RAISE EXCEPTION 'Finish the intermediate draft adoption before upgrading.'; END IF;
                    IF EXISTS (SELECT 1 FROM "FormPublications" p WHERE p."CompletedAt" IS NULL
                        AND COALESCE(to_jsonb(p)->>'Mode', 'publish')='publish')
                    THEN RAISE EXCEPTION 'Finish running publications before upgrading.'; END IF;
                    IF EXISTS (
                        SELECT 1 FROM "FormPublications" p
                        LEFT JOIN "Forms" f ON f."Id"=p."FormId" AND f."TenantId"=p."TenantId"
                        LEFT JOIN "FormDefinitions" d ON d."Id"=p."DefinitionId" AND d."FormId"=p."FormId" AND d."TenantId"=p."TenantId"
                        WHERE p."DefinitionNumber" IS NOT NULL AND (f."Id" IS NULL OR d."Id" IS NULL OR d."Number"<>p."DefinitionNumber")
                    ) OR EXISTS (
                        SELECT 1 FROM "FormDefinitions" d WHERE d."Number" IS NOT NULL AND NOT EXISTS (
                            SELECT 1 FROM "Forms" f WHERE f."Id"=d."FormId" AND f."TenantId"=d."TenantId")
                    ) THEN RAISE EXCEPTION 'Publication history has no matching tenant/form/definition owner or disagrees with its stored number.'; END IF;
                    IF EXISTS (SELECT 1 FROM "FormPublications" WHERE "DefinitionNumber" IS NOT NULL GROUP BY "DefinitionId" HAVING MIN("DefinitionNumber") <> MAX("DefinitionNumber")) THEN RAISE EXCEPTION 'Conflicting version numbers for one definition.'; END IF;
                    IF EXISTS (
                        SELECT 1 FROM "FormPublications" p JOIN "FormDefinitions" d
                            ON d."FormId"=p."FormId" AND d."Number"=p."DefinitionNumber"
                        WHERE d."Id"<>p."DefinitionId"
                    ) OR EXISTS (
                        SELECT 1 FROM "FormPublications" WHERE "DefinitionNumber" IS NOT NULL
                        GROUP BY "FormId", "DefinitionNumber" HAVING MIN("DefinitionId")<>MAX("DefinitionId")
                    ) THEN RAISE EXCEPTION 'A published number is claimed by different definition IDs. Reconcile the receipt and stored history before upgrading.'; END IF;
                END $cutover$;
                """);

            migrationBuilder.Sql(migrationBuilder.ReadEmbeddedSqlScript("Data/finalize_definition_numbers_v1.sql", GetType().Assembly));

            // Only the live promotions need a Reporting notification. The EF finisher
            // records each form revision and outbox event atomically with its dequeue.
            migrationBuilder.Sql("""
                INSERT INTO "LegacyDraftUpgrades" ("FormId", "DefinitionId")
                SELECT f."Id", d."Id" FROM "Forms" f JOIN "FormDefinitions" d
                    ON d."Id"=f."ActiveDefinitionId" AND d."FormId"=f."Id" AND d."TenantId"=f."TenantId"
                WHERE CAST(f."IsDeleted" AS integer)=0 AND CAST(d."IsDeleted" AS integer)=0 AND CAST(d."IsDraft" AS integer)=1;
                UPDATE "FormDefinitions" SET "IsDraft" = false
                WHERE "Number" IS NOT NULL AND CAST("IsDeleted" AS integer)=0 AND CAST("IsDraft" AS integer)=1;
                """);

            // An adoption snapshot has no source ID. Only retire a duplicate when its exact
            // document remains both on the tape and at the current head. Divergent rows
            // stay addressable for recovery; neither the head nor its journal is rewritten.
            migrationBuilder.Sql("""
                UPDATE "FormDefinitions" SET "IsDeleted" = true, "DeletedAt" = CURRENT_TIMESTAMP
                WHERE "Number" IS NULL AND CAST("IsDraft" AS integer)=1 AND CAST("IsDeleted" AS integer)=0
                    AND NOT EXISTS (SELECT 1 FROM "Forms" f WHERE f."ActiveDefinitionId"="FormDefinitions"."Id")
                    AND NOT EXISTS (SELECT 1 FROM "Submissions" s WHERE s."FormDefinitionId"="FormDefinitions"."Id")
                    AND EXISTS (SELECT 1 FROM "FormDrafts" h JOIN "FormDraftOperations" o
                        ON o."TenantId"=h."TenantId" AND o."FormId"=h."FormId" AND o."Reason"='adopt'
                        WHERE h."TenantId"="FormDefinitions"."TenantId" AND h."FormId"="FormDefinitions"."FormId"
                            AND convert_to(CAST(h."JsonData" AS text), 'UTF8') = convert_to(CAST("FormDefinitions"."JsonData" AS text), 'UTF8') AND convert_to(CAST(o."Payload" AS text), 'UTF8') = convert_to(CAST("FormDefinitions"."JsonData" AS text), 'UTF8'));
                """);

            migrationBuilder.CreateIndex(
                name: "IX_FormDefinitions_FormId_Number",
                table: "FormDefinitions",
                columns: _formNumberColumns,
                unique: true,
                filter: "\"Number\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FormDefinitions_FormId_Number",
                table: "FormDefinitions");
        }
    }
}
