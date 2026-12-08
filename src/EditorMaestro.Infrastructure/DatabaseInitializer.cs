using Microsoft.EntityFrameworkCore;

namespace EditorMaestro.Infrastructure;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(EditorMaestroDbContext database)
    {
        await database.Database.EnsureCreatedAsync();

        // The Projects table was created in an earlier step with EnsureCreated.
        // Add the new import tables conditionally so existing project data is preserved.
        await database.Database.ExecuteSqlRawAsync(
            """
            IF OBJECT_ID(N'dbo.ReferenceDocuments', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.ReferenceDocuments
                (
                    Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ReferenceDocuments PRIMARY KEY,
                    ProjectId int NOT NULL,
                    OriginalFileName nvarchar(260) NOT NULL,
                    StoredRelativePath nvarchar(1000) NOT NULL,
                    Format nvarchar(10) NOT NULL,
                    ImportedAtUtc datetime2 NOT NULL,
                    ExtractionWarning nvarchar(max) NULL,
                    CONSTRAINT FK_ReferenceDocuments_Projects_ProjectId
                        FOREIGN KEY (ProjectId) REFERENCES dbo.Projects(Id) ON DELETE CASCADE
                );
                CREATE INDEX IX_ReferenceDocuments_ProjectId
                    ON dbo.ReferenceDocuments(ProjectId);
            END;

            IF OBJECT_ID(N'dbo.ReferenceTextSegments', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.ReferenceTextSegments
                (
                    Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ReferenceTextSegments PRIMARY KEY,
                    ReferenceDocumentId int NOT NULL,
                    Position int NOT NULL,
                    Locator nvarchar(100) NOT NULL,
                    Text nvarchar(max) NOT NULL,
                    CONSTRAINT FK_ReferenceTextSegments_ReferenceDocuments_ReferenceDocumentId
                        FOREIGN KEY (ReferenceDocumentId)
                        REFERENCES dbo.ReferenceDocuments(Id) ON DELETE CASCADE
                );
                CREATE INDEX IX_ReferenceTextSegments_ReferenceDocumentId
                    ON dbo.ReferenceTextSegments(ReferenceDocumentId);
            END;

            IF OBJECT_ID(N'dbo.StoryChapters', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.StoryChapters
                (
                    Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_StoryChapters PRIMARY KEY,
                    ProjectId int NOT NULL,
                    Title nvarchar(200) NOT NULL,
                    Position int NOT NULL,
                    DraftText nvarchar(max) NOT NULL,
                    UpdatedAtUtc datetime2 NOT NULL,
                    CONSTRAINT FK_StoryChapters_Projects_ProjectId
                        FOREIGN KEY (ProjectId) REFERENCES dbo.Projects(Id) ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IX_StoryChapters_ProjectId_Position
                    ON dbo.StoryChapters(ProjectId, Position);
            END;

            IF COL_LENGTH(N'dbo.ReferenceDocuments', N'DocumentType') IS NULL
            BEGIN
                ALTER TABLE dbo.ReferenceDocuments
                    ADD DocumentType nvarchar(20) NOT NULL
                        CONSTRAINT DF_ReferenceDocuments_DocumentType DEFAULT N'Canon';
            END;

            IF COL_LENGTH(N'dbo.ReferenceDocuments', N'StoryChapterId') IS NULL
            BEGIN
                ALTER TABLE dbo.ReferenceDocuments ADD StoryChapterId int NULL;
            END;

            IF NOT EXISTS
            (
                SELECT 1 FROM sys.foreign_keys
                WHERE name = N'FK_ReferenceDocuments_StoryChapters_StoryChapterId'
            )
            BEGIN
                ALTER TABLE dbo.ReferenceDocuments
                    ADD CONSTRAINT FK_ReferenceDocuments_StoryChapters_StoryChapterId
                        FOREIGN KEY (StoryChapterId) REFERENCES dbo.StoryChapters(Id) ON DELETE NO ACTION;
            END;

            IF NOT EXISTS
            (
                SELECT 1 FROM sys.indexes
                WHERE name = N'IX_ReferenceDocuments_StoryChapterId'
                    AND object_id = OBJECT_ID(N'dbo.ReferenceDocuments')
            )
            BEGIN
                CREATE INDEX IX_ReferenceDocuments_StoryChapterId
                    ON dbo.ReferenceDocuments(StoryChapterId);
            END;

            INSERT INTO dbo.StoryChapters(ProjectId, Title, Position, DraftText, UpdatedAtUtc)
            SELECT project.Id, N'Capítulo 1', 1, project.DraftText, project.UpdatedAtUtc
            FROM dbo.Projects AS project
            WHERE NOT EXISTS
            (
                SELECT 1 FROM dbo.StoryChapters AS chapter WHERE chapter.ProjectId = project.Id
            );
            """);
    }
}
