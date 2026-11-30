START TRANSACTION;
ALTER TABLE "TenantSettings" ADD "DraftReviewMode" text;

CREATE TABLE "DraftReviews" (
    "Id" uuid NOT NULL,
    "TenantId" bigint NOT NULL,
    "FormId" bigint NOT NULL,
    "UserId" bigint NOT NULL,
    "OperationKey" uuid NOT NULL,
    "Request" text NOT NULL,
    "Edit" text NOT NULL,
    "CommitKey" uuid NOT NULL,
    "Binding" character varying(43) NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "Receipt" text,
    "RedeemedAssertionId" uuid,
    CONSTRAINT "PK_DraftReviews" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_DraftReviews_Forms_FormId" FOREIGN KEY ("FormId") REFERENCES "Forms" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_DraftReviews_CommitKey" ON "DraftReviews" ("CommitKey");

CREATE INDEX "IX_DraftReviews_FormId" ON "DraftReviews" ("FormId");

CREATE UNIQUE INDEX "IX_DraftReviews_RedeemedAssertionId" ON "DraftReviews" ("RedeemedAssertionId");

CREATE UNIQUE INDEX "IX_DraftReviews_TenantId_FormId_UserId_OperationKey" ON "DraftReviews" ("TenantId", "FormId", "UserId", "OperationKey");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261129231134_AddDraftReviews', '10.0.15');

COMMIT;
