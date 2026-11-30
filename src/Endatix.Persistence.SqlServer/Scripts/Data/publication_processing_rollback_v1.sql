IF EXISTS (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId] IN
    ('20261129204616_IndexUnfinishedPublicationDispatch','20261129211534_CoordinatePublicationStages','20261129230026_BindPublicationWarningConsent'))
    THROW 51000, 'Cannot downgrade publication processing adopted from historical migrations.', 1;
IF EXISTS (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129230026_ExtendPublicationProcessing')
    EXEC(N'IF EXISTS (SELECT 1 FROM [FormPublications] WITH (TABLOCKX,HOLDLOCK) WHERE [FailureIntent] IS NOT NULL
        OR [StageClaimUntil] IS NOT NULL OR [AcknowledgedFindingProofsJson] IS NOT NULL OR [CheckedConsentVersion] IS NOT NULL)
        THROW 51000, ''Cannot remove publication attempt or warning evidence.'', 1;');
