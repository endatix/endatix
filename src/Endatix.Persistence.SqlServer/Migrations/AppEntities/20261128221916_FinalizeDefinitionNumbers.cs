using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class FinalizeDefinitionNumbers : Migration
    {
        private static readonly string[] _formNumberColumns = ["FormId", "Number"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DECLARE @locked bigint;
                SELECT @locked = COUNT_BIG(*) FROM LegacyDraftUpgrades WITH (TABLOCKX, HOLDLOCK);
                SELECT @locked = COUNT_BIG(*) FROM Forms WITH (TABLOCKX, HOLDLOCK);
                SELECT @locked = COUNT_BIG(*) FROM FormDefinitions WITH (TABLOCKX, HOLDLOCK);
                SELECT @locked = COUNT_BIG(*) FROM Submissions WITH (TABLOCKX, HOLDLOCK);
                SELECT @locked = COUNT_BIG(*) FROM FormDrafts WITH (TABLOCKX, HOLDLOCK);
                SELECT @locked = COUNT_BIG(*) FROM FormDraftOperations WITH (TABLOCKX, HOLDLOCK);
                SELECT @locked = COUNT_BIG(*) FROM FormPublications WITH (TABLOCKX, HOLDLOCK);
                IF EXISTS (SELECT 1 FROM "LegacyDraftUpgrades") THROW 51000, 'Finish the intermediate draft adoption before upgrading.', 1;
                DECLARE @inflight nvarchar(512) = N'IF EXISTS (SELECT 1 FROM FormPublications WHERE CompletedAt IS NULL'
                    + CASE WHEN COL_LENGTH('FormPublications', 'Mode') IS NULL THEN N'' ELSE N' AND Mode = ''publish''' END
                    + N') THROW 51000, ''Finish running publications before upgrading.'', 1;';
                EXEC sp_executesql @inflight;
                IF EXISTS (
                    SELECT 1 FROM "FormPublications" p
                    LEFT JOIN "Forms" f ON f."Id"=p."FormId" AND f."TenantId"=p."TenantId"
                    LEFT JOIN "FormDefinitions" d ON d."Id"=p."DefinitionId" AND d."FormId"=p."FormId" AND d."TenantId"=p."TenantId"
                    WHERE p."DefinitionNumber" IS NOT NULL AND (f."Id" IS NULL OR d."Id" IS NULL OR d."Number"<>p."DefinitionNumber")
                ) OR EXISTS (
                    SELECT 1 FROM "FormDefinitions" d WHERE d."Number" IS NOT NULL AND NOT EXISTS (
                        SELECT 1 FROM "Forms" f WHERE f."Id"=d."FormId" AND f."TenantId"=d."TenantId")
                ) THROW 51000, 'Publication history has no matching tenant/form/definition owner or disagrees with its stored number.', 1;
                IF EXISTS (SELECT 1 FROM "FormPublications" WHERE "DefinitionNumber" IS NOT NULL GROUP BY "DefinitionId" HAVING MIN("DefinitionNumber") <> MAX("DefinitionNumber")) THROW 51000, 'Conflicting version numbers for one definition.', 1;
                IF EXISTS (
                    SELECT 1 FROM "FormPublications" p JOIN "FormDefinitions" d
                        ON d."FormId"=p."FormId" AND d."Number"=p."DefinitionNumber"
                    WHERE d."Id"<>p."DefinitionId"
                ) OR EXISTS (
                    SELECT 1 FROM "FormPublications" WHERE "DefinitionNumber" IS NOT NULL
                    GROUP BY "FormId", "DefinitionNumber" HAVING MIN("DefinitionId")<>MAX("DefinitionId")
                ) THROW 51000, 'A published number is claimed by different definition IDs. Reconcile the receipt and stored history before upgrading.', 1;
                """);

            migrationBuilder.Sql("""
                WITH receipts AS (
                    SELECT "TenantId", "FormId", "DefinitionId", MIN("DefinitionNumber") AS n
                    FROM "FormPublications" WHERE "DefinitionNumber" IS NOT NULL GROUP BY "TenantId", "FormId", "DefinitionId"
                ), prefixes AS (
                    SELECT "TenantId", "FormId", MAX("Number") AS n FROM "FormDefinitions"
                    WHERE "PublishedFromDraftVersion" IS NULL AND CAST("IsDeleted" AS integer)=0 GROUP BY "TenantId", "FormId"
                ), occupied AS (
                    SELECT "TenantId", "FormId", "Number" AS n FROM "FormDefinitions" WHERE "Number" IS NOT NULL
                    UNION SELECT "TenantId", "FormId", n FROM receipts
                ), reserved AS (
                    SELECT o."TenantId", o."FormId", o.n - COALESCE(p.n, 0) - ROW_NUMBER() OVER (PARTITION BY o."TenantId", o."FormId" ORDER BY o.n) AS free_before
                    FROM occupied o LEFT JOIN prefixes p ON p."TenantId"=o."TenantId" AND p."FormId"=o."FormId" WHERE o.n > COALESCE(p.n,0)
                ), late AS (
                    SELECT d."Id", d."TenantId", d."FormId", COALESCE(p.n, 0) AS prefix,
                        ROW_NUMBER() OVER (PARTITION BY d."TenantId", d."FormId" ORDER BY d."CreatedAt", d."Id") AS position
                    FROM "FormDefinitions" d JOIN "Forms" f ON f."Id"=d."FormId" AND f."TenantId"=d."TenantId"
                    LEFT JOIN prefixes p ON p."TenantId"=d."TenantId" AND p."FormId"=d."FormId"
                    WHERE d."Number" IS NULL AND CAST(d."IsDeleted" AS integer)=0 AND CAST(f."IsDeleted" AS integer)=0
                      AND NOT EXISTS (SELECT 1 FROM receipts r WHERE r."TenantId"=d."TenantId" AND r."FormId"=d."FormId" AND r."DefinitionId"=d."Id")
                      AND (CAST(d."IsDraft" AS integer)=0 OR d."Id"=f."ActiveDefinitionId" OR EXISTS (
                        SELECT 1 FROM "Submissions" s WHERE s."FormDefinitionId"=d."Id" AND s."FormId"=f."Id" AND s."TenantId"=f."TenantId"))
                ), assigned AS (
                    SELECT l."TenantId", l."FormId", l."Id", l.prefix + l.position + (SELECT COUNT(*) FROM reserved r WHERE r."TenantId"=l."TenantId" AND r."FormId"=l."FormId" AND r.free_before < l.position) AS n FROM late l
                    UNION ALL SELECT "TenantId", "FormId", "DefinitionId", n FROM receipts
                )
                UPDATE "FormDefinitions" SET "Number"=assigned.n FROM assigned
                WHERE "FormDefinitions"."TenantId"=assigned."TenantId" AND "FormDefinitions"."FormId"=assigned."FormId"
                  AND "FormDefinitions"."Id"=assigned."Id" AND "FormDefinitions"."Number" IS NULL;
                """);

            // Only the live promotions need a Reporting notification. The EF finisher
            // records each form revision and outbox event atomically with its dequeue.
            migrationBuilder.Sql("""
                INSERT INTO "LegacyDraftUpgrades" ("FormId", "DefinitionId")
                SELECT f."Id", d."Id" FROM "Forms" f JOIN "FormDefinitions" d
                    ON d."Id"=f."ActiveDefinitionId" AND d."FormId"=f."Id" AND d."TenantId"=f."TenantId"
                WHERE CAST(f."IsDeleted" AS integer)=0 AND CAST(d."IsDeleted" AS integer)=0 AND CAST(d."IsDraft" AS integer)=1;
                UPDATE "FormDefinitions" SET "IsDraft" = 0
                WHERE "Number" IS NOT NULL AND CAST("IsDeleted" AS integer)=0 AND CAST("IsDraft" AS integer)=1;
                """);

            // An adoption snapshot has no source ID. Only retire a duplicate when its exact
            // document remains both on the tape and at the current head. Divergent rows
            // stay addressable for recovery; neither the head nor its journal is rewritten.
            migrationBuilder.Sql("""
                UPDATE "FormDefinitions" SET "IsDeleted" = 1, "DeletedAt" = SYSUTCDATETIME()
                WHERE "Number" IS NULL AND CAST("IsDraft" AS integer)=1 AND CAST("IsDeleted" AS integer)=0
                    AND NOT EXISTS (SELECT 1 FROM "Forms" f WHERE f."ActiveDefinitionId"="FormDefinitions"."Id")
                    AND NOT EXISTS (SELECT 1 FROM "Submissions" s WHERE s."FormDefinitionId"="FormDefinitions"."Id")
                    AND EXISTS (SELECT 1 FROM "FormDrafts" h JOIN "FormDraftOperations" o
                        ON o."TenantId"=h."TenantId" AND o."FormId"=h."FormId" AND o."Reason"='adopt'
                        WHERE h."TenantId"="FormDefinitions"."TenantId" AND h."FormId"="FormDefinitions"."FormId"
                            AND CONVERT(varbinary(max), CONVERT(nvarchar(max), h."JsonData")) = CONVERT(varbinary(max), CONVERT(nvarchar(max), "FormDefinitions"."JsonData")) AND CONVERT(varbinary(max), CONVERT(nvarchar(max), o."Payload")) = CONVERT(varbinary(max), CONVERT(nvarchar(max), "FormDefinitions"."JsonData")));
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
