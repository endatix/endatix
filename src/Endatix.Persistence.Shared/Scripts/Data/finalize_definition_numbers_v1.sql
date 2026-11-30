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
