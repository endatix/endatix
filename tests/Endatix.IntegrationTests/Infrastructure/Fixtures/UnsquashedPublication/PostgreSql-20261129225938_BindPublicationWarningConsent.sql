START TRANSACTION;
ALTER TABLE "FormPublications" ADD "AcknowledgedFindingProofsJson" text;

ALTER TABLE "FormPublications" ADD "CheckedConsentVersion" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261129225938_BindPublicationWarningConsent', '10.0.15');

COMMIT;
