DO $verify$
DECLARE
    dispatch boolean;
    coordination boolean;
    consent boolean;
    consolidated boolean;
    created boolean;
    checked boolean;
    finalized boolean;
    publications regclass := to_regclass('"FormPublications"');
    dispatch_index regclass := to_regclass('"IX_FormPublications_Dispatch"');
BEGIN
    IF to_regclass('"__EFMigrationsHistory"') IS NULL THEN
        IF publications IS NOT NULL THEN RAISE EXCEPTION 'FormPublications exists without EF migration history.'; END IF;
        RETURN;
    END IF;
    SELECT EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129204603_IndexUnfinishedPublicationDispatch'),
           EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129211510_CoordinatePublicationStages'),
           EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129225938_BindPublicationWarningConsent'),
           EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129225938_ExtendPublicationProcessing'),
           EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261128141612_AddFormPublications'),
           EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261128205843_CheckOnlyFormPublications'),
           EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261128221914_FinalizeDefinitionNumbers')
      INTO dispatch, coordination, consent, consolidated, created, checked, finalized;
    IF (coordination AND NOT dispatch) OR (consent AND NOT coordination) THEN
        RAISE EXCEPTION 'The historical publication processing migration IDs are not a supported prefix.';
    END IF;
    IF (checked AND NOT created) OR (finalized AND NOT checked) OR ((dispatch OR consolidated) AND NOT finalized) THEN
        RAISE EXCEPTION 'Publication processing history is missing a retained predecessor.';
    END IF;
    IF (publications IS NOT NULL) <> created THEN
        RAISE EXCEPTION 'FormPublications does not match its creation migration.';
    END IF;
    IF publications IS NULL THEN
        RETURN;
    END IF;
    IF (dispatch OR consolidated) <> (dispatch_index IS NOT NULL) OR
       (dispatch_index IS NOT NULL AND NOT EXISTS (
           SELECT FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid JOIN pg_am am ON am.oid=c.relam
           WHERE i.indexrelid=dispatch_index AND i.indrelid=publications AND am.amname='btree'
             AND i.indisvalid AND i.indisready AND NOT i.indisunique AND i.indnkeyatts=1 AND i.indnatts=1
             AND i.indoption[0]=0 AND pg_get_indexdef(i.indexrelid,1,false)='"Id"'
             AND pg_get_expr(i.indpred,i.indrelid)='("CompletedAt" IS NULL)')) THEN
        RAISE EXCEPTION 'IX_FormPublications_Dispatch does not match its recorded migration.';
    END IF;
    IF EXISTS (
        SELECT FROM (VALUES
            ('FailureIntent','character varying(16)',coordination OR consolidated),
            ('StageClaimUntil','timestamp with time zone',coordination OR consolidated),
            ('AcknowledgedFindingProofsJson','text',consent OR consolidated),
            ('CheckedConsentVersion','integer',consent OR consolidated)) expected(name, datatype, required)
        LEFT JOIN pg_attribute a ON a.attrelid=publications AND a.attname=expected.name AND NOT a.attisdropped
        LEFT JOIN pg_type t ON t.oid=a.atttypid
        WHERE expected.required <> (a.attnum IS NOT NULL) OR
              (a.attnum IS NOT NULL AND (format_type(a.atttypid,a.atttypmod)<>expected.datatype OR a.attnotnull OR
                  a.atthasdef OR a.attidentity<>'' OR a.attgenerated<>'' OR a.attcollation<>t.typcollation))) THEN
        RAISE EXCEPTION 'Publication stage or warning columns do not match their recorded migrations.';
    END IF;
END $verify$;
