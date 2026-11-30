IF NOT EXISTS (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129204616_IndexUnfinishedPublicationDispatch')
    EXEC(N'CREATE INDEX [IX_FormPublications_Dispatch] ON [FormPublications] ([Id])
        INCLUDE ([CompletedAt],[IsDeleted],[TenantId],[FormId],[Status]) WHERE [CompletedAt] IS NULL;');
IF NOT EXISTS (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129211534_CoordinatePublicationStages')
    EXEC(N'ALTER TABLE [FormPublications] ADD [FailureIntent] nvarchar(16) NULL, [StageClaimUntil] datetime2 NULL;');
IF NOT EXISTS (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129230026_BindPublicationWarningConsent')
    EXEC(N'ALTER TABLE [FormPublications] ADD [AcknowledgedFindingProofsJson] nvarchar(max) NULL, [CheckedConsentVersion] int NULL;');
