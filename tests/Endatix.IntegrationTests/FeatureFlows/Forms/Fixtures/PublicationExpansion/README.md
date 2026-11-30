# Publication expansion compatibility fixture

The regular test hydrates a normalized synthetic capture at the `AddFormPublications` schema, applies the production migrations in place, and reads and publishes through the current API. It runs without an earlier binary, Git history, or a network fetch.

The two captures represent a hidden version 2, with and without a hidden version 9. Each has an unnumbered active definition that the expansion writer returned as public v3, the completed unchanged receipt for that selection, and an in-progress response already bound to it.

## Normalization

Format 1 maps the form and tenant to a fresh synthetic test form and tenant. Definitions use slots ranked by `(CreatedAt, Id)`; the form pointer, receipt and submission store those slots rather than source database IDs. Receipt, submission and submitter IDs each use `1` in their own table. The only user alias is `creator`, remapped to the seeded creator and used in both the receipt and submitter relationship. The form starts at the epoch, definition timestamps use their slot rank, and deletion timestamps follow their definition when one was present. The receipt's request, commit and completion become seconds 10, 11 and 12 after the epoch; the submitter and response use seconds 19 and 20. The epoch is 2020-01-01 UTC. JSON values are canonicalized. Tokens, profile snapshots, and unrelated operational rows are excluded.

Each capture has a SHA-256 sidecar. The test verifies the digest, hydrates the relationships through the expansion schema, and re-reads the normalized database records for exact equality before applying migrations.

## Regeneration and two-writer acceptance

Use a reviewed published expansion writer that supports the `AddFormPublications` schema. Package the publish output as a flat gzip tar archive containing `Endatix.WebHost.dll`, its runtime configuration and dependencies. Use an independently recorded archive SHA-256.

Set `ENDATIX_EXPANSION_WRITER_ARCHIVE` to the archive path and `ENDATIX_EXPANSION_WRITER_SHA256` to its digest. The test verifies the archive before starting it on loopback. This lane drives the earlier API to create the v3 receipt and response, compares its normalized records to the committed capture, and publishes v4 or v10 with the earlier writer. It then stops that writer, upgrades the same database, and verifies the current writer publishes the next number without reassigning the historical receipts or the response.

To regenerate, also set `ENDATIX_EXPANSION_CAPTURE_DIRECTORY` to a disposable output directory. Run `A_hidden_second_version_reserves_its_number_across_reads_and_publication` once for each provider, using separate output directories. Compare the two providers' JSON byte-for-byte, review the normalized changes, and update the fixtures and digest sidecars. Run the same test with the artifact and **without** the capture-directory setting to check reproducibility, and with **neither** artifact setting to check the always-on hydration path.

```sh
ENDATIX_TEST_DB_PROVIDER=PostgreSql ENDATIX_TEST_RUN_ID=publication-capture-pg \
  dotnet test --project tests/Endatix.IntegrationTests \
  --filter 'FullyQualifiedName~A_hidden_second_version_reserves_its_number_across_reads_and_publication'
```

Use `SqlServer` and a separate run ID for SQL Server. Each `.sha256` sidecar contains only the lowercase SHA-256 of its JSON file, followed by a newline.
