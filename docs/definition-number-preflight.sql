-- Read-only on the intermediate schema. Run with a consistent snapshot after writers drain.
-- One row per durable claim in conflict; a null ReceiptId means the definition stores the number.
WITH claims AS (
    SELECT "TenantId", "FormId", "Id" AS "DefinitionId", "Number", CAST(NULL AS bigint) AS "ReceiptId"
    FROM "FormDefinitions" WHERE "Number" IS NOT NULL
    UNION ALL
    SELECT "TenantId", "FormId", "DefinitionId", "DefinitionNumber", "Id"
    FROM "FormPublications" WHERE "DefinitionNumber" IS NOT NULL
)
SELECT c."TenantId", c."FormId", c."DefinitionId", c."Number", c."ReceiptId"
FROM claims c
LEFT JOIN "Forms" f ON f."Id"=c."FormId" AND f."TenantId"=c."TenantId"
LEFT JOIN "FormDefinitions" d ON d."Id"=c."DefinitionId" AND d."FormId"=c."FormId" AND d."TenantId"=c."TenantId"
WHERE f."Id" IS NULL OR d."Id" IS NULL OR EXISTS (
    SELECT 1 FROM claims other
    WHERE other."FormId"=c."FormId" AND (
        (other."Number"=c."Number" AND other."DefinitionId"<>c."DefinitionId") OR
        (other."DefinitionId"=c."DefinitionId" AND other."Number"<>c."Number"))
)
ORDER BY c."TenantId" ASC, c."FormId" ASC, c."Number" ASC, c."DefinitionId" ASC, c."ReceiptId" ASC;

-- Conservative inventory, not proof a label was displayed. Include all candidate history,
-- not just the current pointer: a different definition could previously have been active.
SELECT f."TenantId", f."Id" AS "FormId", late."Id" AS "UnnumberedId", f."ActiveDefinitionId",
       hidden."Id" AS "DeletedDefinitionId", hidden."Number" AS "ReservedNumber",
       p."Id" AS "ReceiptId", p."DefinitionNumber" AS "ReceiptedNumber"
FROM "Forms" f
JOIN "FormDefinitions" late ON late."FormId"=f."Id" AND late."TenantId"=f."TenantId"
JOIN "FormDefinitions" hidden ON hidden."FormId"=f."Id" AND hidden."TenantId"=f."TenantId"
LEFT JOIN "FormPublications" p ON p."DefinitionId"=late."Id" AND p."FormId"=f."Id"
    AND p."TenantId"=f."TenantId" AND p."DefinitionNumber" IS NOT NULL
WHERE CAST(f."IsDeleted" AS integer)=0 AND late."Number" IS NULL AND CAST(late."IsDeleted" AS integer)=0
  AND hidden."Number" IS NOT NULL AND CAST(hidden."IsDeleted" AS integer)=1
  AND (late."Id"=f."ActiveDefinitionId" OR CAST(late."IsDraft" AS integer)=0 OR p."Id" IS NOT NULL OR EXISTS (
      SELECT 1 FROM "Submissions" s WHERE s."FormDefinitionId"=late."Id" AND s."FormId"=f."Id" AND s."TenantId"=f."TenantId"))
ORDER BY f."TenantId" ASC, f."Id" ASC, late."Id" ASC, hidden."Number" ASC, p."Id" ASC;
