START TRANSACTION;
ALTER TABLE "FormPublications" ADD "FailureIntent" character varying(16);

ALTER TABLE "FormPublications" ADD "StageClaimUntil" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261129211510_CoordinatePublicationStages', '10.0.15');

COMMIT;
