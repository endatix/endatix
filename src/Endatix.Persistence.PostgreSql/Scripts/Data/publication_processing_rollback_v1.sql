DO $rollback$ BEGIN
    IF EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId" IN
        ('20261129204603_IndexUnfinishedPublicationDispatch','20261129211510_CoordinatePublicationStages','20261129225938_BindPublicationWarningConsent')) THEN
        RAISE EXCEPTION 'Cannot downgrade publication processing adopted from historical migrations.';
    END IF;
    IF EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129225938_ExtendPublicationProcessing') THEN
        LOCK TABLE "FormPublications" IN ACCESS EXCLUSIVE MODE;
        IF EXISTS (SELECT FROM "FormPublications" WHERE "FailureIntent" IS NOT NULL OR "StageClaimUntil" IS NOT NULL
              OR "AcknowledgedFindingProofsJson" IS NOT NULL OR "CheckedConsentVersion" IS NOT NULL) THEN
            RAISE EXCEPTION 'Cannot remove publication attempt or warning evidence.';
        END IF;
    END IF;
END $rollback$;
