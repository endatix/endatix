START TRANSACTION;
CREATE INDEX "IX_FormPublications_Dispatch" ON "FormPublications" ("Id") WHERE "CompletedAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261129204603_IndexUnfinishedPublicationDispatch', '10.0.15');

COMMIT;
