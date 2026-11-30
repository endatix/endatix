BEGIN TRANSACTION;
ALTER TABLE [FormPublications] ADD [AcknowledgedFindingProofsJson] nvarchar(max) NULL;

ALTER TABLE [FormPublications] ADD [CheckedConsentVersion] int NULL;

INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
VALUES (N'20261129230026_BindPublicationWarningConsent', N'10.0.15');

COMMIT;
GO
