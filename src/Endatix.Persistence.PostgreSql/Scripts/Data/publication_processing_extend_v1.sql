DO $extend$ BEGIN
    IF NOT EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129204603_IndexUnfinishedPublicationDispatch') THEN
        CREATE INDEX "IX_FormPublications_Dispatch" ON "FormPublications" ("Id") WHERE "CompletedAt" IS NULL;
    END IF;
    IF NOT EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129211510_CoordinatePublicationStages') THEN
        ALTER TABLE "FormPublications" ADD "FailureIntent" character varying(16), ADD "StageClaimUntil" timestamp with time zone;
    END IF;
    IF NOT EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129225938_BindPublicationWarningConsent') THEN
        ALTER TABLE "FormPublications" ADD "AcknowledgedFindingProofsJson" text, ADD "CheckedConsentVersion" integer;
    END IF;
END $extend$;
