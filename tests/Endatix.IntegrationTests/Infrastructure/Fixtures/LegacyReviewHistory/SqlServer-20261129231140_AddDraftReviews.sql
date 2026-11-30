BEGIN TRANSACTION;
ALTER TABLE [TenantSettings] ADD [DraftReviewMode] nvarchar(max) NULL;

CREATE TABLE [DraftReviews] (
    [Id] uniqueidentifier NOT NULL,
    [TenantId] bigint NOT NULL,
    [FormId] bigint NOT NULL,
    [UserId] bigint NOT NULL,
    [OperationKey] uniqueidentifier NOT NULL,
    [Request] nvarchar(max) NOT NULL,
    [Edit] nvarchar(max) NOT NULL,
    [CommitKey] uniqueidentifier NOT NULL,
    [Binding] varchar(43) NOT NULL,
    [ExpiresAt] datetimeoffset NOT NULL,
    [Receipt] nvarchar(max) NULL,
    [RedeemedAssertionId] uniqueidentifier NULL,
    CONSTRAINT [PK_DraftReviews] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_DraftReviews_Forms_FormId] FOREIGN KEY ([FormId]) REFERENCES [Forms] ([Id]) ON DELETE CASCADE
);

CREATE UNIQUE INDEX [IX_DraftReviews_CommitKey] ON [DraftReviews] ([CommitKey]);

CREATE INDEX [IX_DraftReviews_FormId] ON [DraftReviews] ([FormId]);

CREATE UNIQUE INDEX [IX_DraftReviews_RedeemedAssertionId] ON [DraftReviews] ([RedeemedAssertionId]) WHERE [RedeemedAssertionId] IS NOT NULL;

CREATE UNIQUE INDEX [IX_DraftReviews_TenantId_FormId_UserId_OperationKey] ON [DraftReviews] ([TenantId], [FormId], [UserId], [OperationKey]);

INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
VALUES (N'20261129231140_AddDraftReviews', N'10.0.15');

COMMIT;
GO
