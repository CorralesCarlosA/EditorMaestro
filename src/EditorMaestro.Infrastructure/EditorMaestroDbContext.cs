using EditorMaestro.Core;
using Microsoft.EntityFrameworkCore;

namespace EditorMaestro.Infrastructure;

public sealed class EditorMaestroDbContext(
    DbContextOptions<EditorMaestroDbContext> options) : DbContext(options)
{
    public DbSet<StoryProject> Projects => Set<StoryProject>();
    public DbSet<StoryChapter> Chapters => Set<StoryChapter>();
    public DbSet<ReferenceDocument> ReferenceDocuments => Set<ReferenceDocument>();
    public DbSet<ReferenceTextSegment> ReferenceTextSegments => Set<ReferenceTextSegment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var project = modelBuilder.Entity<StoryProject>();

        project.ToTable("Projects");
        project.HasKey(item => item.Id);
        project.Property(item => item.Name).HasMaxLength(200).IsRequired();
        project.Property(item => item.DraftText).HasColumnType("nvarchar(max)").IsRequired();
        project.Property(item => item.CreatedAtUtc).HasColumnType("datetime2").IsRequired();
        project.Property(item => item.UpdatedAtUtc).HasColumnType("datetime2").IsRequired();
        project.HasMany(item => item.Chapters)
            .WithOne(item => item.Project)
            .HasForeignKey(item => item.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);

        var chapter = modelBuilder.Entity<StoryChapter>();
        chapter.ToTable("StoryChapters");
        chapter.HasKey(item => item.Id);
        chapter.Property(item => item.Title).HasMaxLength(200).IsRequired();
        chapter.Property(item => item.DraftText).HasColumnType("nvarchar(max)").IsRequired();
        chapter.Property(item => item.UpdatedAtUtc).HasColumnType("datetime2").IsRequired();
        chapter.HasIndex(item => new { item.ProjectId, item.Position }).IsUnique();
        chapter.HasMany(item => item.ContinuityPlans)
            .WithOne(item => item.StoryChapter)
            .HasForeignKey(item => item.StoryChapterId)
            .OnDelete(DeleteBehavior.NoAction);

        var document = modelBuilder.Entity<ReferenceDocument>();
        document.ToTable("ReferenceDocuments");
        document.HasKey(item => item.Id);
        document.Property(item => item.OriginalFileName).HasMaxLength(260).IsRequired();
        document.Property(item => item.StoredRelativePath).HasMaxLength(1000).IsRequired();
        document.Property(item => item.Format).HasMaxLength(10).IsRequired();
        document.Property(item => item.DocumentType).HasMaxLength(20).IsRequired();
        document.Property(item => item.ImportedAtUtc).HasColumnType("datetime2").IsRequired();
        document.Property(item => item.ExtractionWarning).HasColumnType("nvarchar(max)");
        document.HasOne(item => item.Project)
            .WithMany(item => item.ReferenceDocuments)
            .HasForeignKey(item => item.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);
        document.HasIndex(item => item.StoryChapterId);

        var segment = modelBuilder.Entity<ReferenceTextSegment>();
        segment.ToTable("ReferenceTextSegments");
        segment.HasKey(item => item.Id);
        segment.Property(item => item.Locator).HasMaxLength(100).IsRequired();
        segment.Property(item => item.Text).HasColumnType("nvarchar(max)").IsRequired();
        segment.HasOne(item => item.ReferenceDocument)
            .WithMany(item => item.Segments)
            .HasForeignKey(item => item.ReferenceDocumentId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
