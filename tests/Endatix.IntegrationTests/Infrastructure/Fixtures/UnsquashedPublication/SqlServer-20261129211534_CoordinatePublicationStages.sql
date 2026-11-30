BEGIN TRANSACTION;
ALTER TABLE [FormPublications] ADD [FailureIntent] nvarchar(16) NULL;

ALTER TABLE [FormPublications] ADD [StageClaimUntil] datetime2 NULL;

INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
VALUES (N'20261129211534_CoordinatePublicationStages', N'10.0.15');

COMMIT;
GO
