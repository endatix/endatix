BEGIN TRANSACTION;
CREATE INDEX [IX_FormPublications_Dispatch] ON [FormPublications] ([Id]) INCLUDE ([CompletedAt], [IsDeleted], [TenantId], [FormId], [Status]) WHERE "CompletedAt" IS NULL;

INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
VALUES (N'20261129204616_IndexUnfinishedPublicationDispatch', N'10.0.15');

COMMIT;
GO
