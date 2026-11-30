IF OBJECT_ID(N'__EFMigrationsHistory', N'U') IS NULL
BEGIN
    IF OBJECT_ID(N'FormPublications', N'U') IS NOT NULL
        THROW 51000, 'FormPublications exists without EF migration history.', 1;
END
ELSE
BEGIN
    DECLARE @dispatch bit=0, @coordination bit=0, @consent bit=0, @consolidated bit=0;
    SELECT @dispatch=1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129204616_IndexUnfinishedPublicationDispatch';
    SELECT @coordination=1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129211534_CoordinatePublicationStages';
    SELECT @consent=1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129230026_BindPublicationWarningConsent';
    SELECT @consolidated=1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129230026_ExtendPublicationProcessing';
    DECLARE @created bit=0, @checked bit=0, @finalized bit=0;
    SELECT @created=1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261128141604_AddFormPublications';
    SELECT @checked=1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261128205848_CheckOnlyFormPublications';
    SELECT @finalized=1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261128221916_FinalizeDefinitionNumbers';
    IF (@coordination=1 AND @dispatch=0) OR (@consent=1 AND @coordination=0)
        THROW 51000, 'The historical publication processing migration IDs are not a supported prefix.', 1;
    IF (@checked=1 AND @created=0) OR (@finalized=1 AND @checked=0) OR ((@dispatch=1 OR @consolidated=1) AND @finalized=0)
        THROW 51000, 'Publication processing history is missing a retained predecessor.', 1;

    DECLARE @table int=OBJECT_ID(N'FormPublications', N'U');
    IF (@table IS NULL AND @created=1) OR (@table IS NOT NULL AND @created=0)
        THROW 51000, 'FormPublications does not match its creation migration.', 1;
    IF @table IS NOT NULL
    BEGIN
        DECLARE @idx int=(SELECT index_id FROM sys.indexes WHERE object_id=@table AND name='IX_FormPublications_Dispatch');
        IF (@idx IS NULL AND (@dispatch=1 OR @consolidated=1)) OR
           (@idx IS NOT NULL AND @dispatch=0 AND @consolidated=0) OR
           (@idx IS NOT NULL AND NOT EXISTS (
               SELECT 1 FROM sys.indexes i WHERE i.object_id=@table AND i.index_id=@idx AND i.type=2
                 AND i.is_unique=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.has_filter=1
                 AND i.filter_definition='([CompletedAt] IS NULL)'
                 AND (SELECT COUNT(*) FROM sys.index_columns ic WHERE ic.object_id=@table AND ic.index_id=@idx)=6
                 AND (SELECT COUNT(*) FROM sys.index_columns ic JOIN sys.columns c
                     ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                     WHERE ic.object_id=@table AND ic.index_id=@idx AND
                       ((ic.key_ordinal=1 AND ic.is_descending_key=0 AND c.name='Id') OR
                        (ic.is_included_column=1 AND c.name IN ('CompletedAt','IsDeleted','TenantId','FormId','Status'))))=6))
            THROW 51000, 'IX_FormPublications_Dispatch does not match its recorded migration.', 1;

        IF EXISTS (
            SELECT 1 FROM (VALUES
                ('FailureIntent','nvarchar',32,0,@coordination),
                ('StageClaimUntil','datetime2',8,7,@coordination),
                ('AcknowledgedFindingProofsJson','nvarchar',-1,0,@consent),
                ('CheckedConsentVersion','int',4,0,@consent)) expected(name,datatype,bytes,scale,recorded)
            LEFT JOIN sys.columns c ON c.object_id=@table AND c.name=expected.name
            WHERE (c.column_id IS NULL AND (expected.recorded=1 OR @consolidated=1)) OR
                (c.column_id IS NOT NULL AND (expected.recorded=0 AND @consolidated=0 OR
                    c.user_type_id<>TYPE_ID(expected.datatype) OR c.max_length<>expected.bytes OR c.scale<>expected.scale OR
                    c.is_nullable=0 OR c.is_computed=1 OR c.is_sparse=1 OR c.is_identity=1 OR c.default_object_id<>0 OR
                    (expected.datatype='nvarchar' AND c.collation_name<>CONVERT(sysname,DATABASEPROPERTYEX(DB_NAME(),'Collation'))))))
            THROW 51000, 'Publication stage or warning columns do not match their recorded migrations.', 1;
    END;
END;
