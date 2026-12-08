using System.ComponentModel.DataAnnotations.Schema;

namespace EditorMaestro.Core;

/// <summary>
/// A preserved PDF or DOCX source attached to a writing project.
/// </summary>
public sealed class ReferenceDocument
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public StoryProject Project { get; set; } = null!;
    /// <summary>Canon for tomes, ChapterPlan for a chapter's continuity outline.</summary>
    public string DocumentType { get; set; } = "Canon";
    public int? StoryChapterId { get; set; }
    public StoryChapter? StoryChapter { get; set; }
    public string OriginalFileName { get; set; } = string.Empty;
    public string StoredRelativePath { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public DateTime ImportedAtUtc { get; set; } = DateTime.UtcNow;
    public string? ExtractionWarning { get; set; }
    public ICollection<ReferenceTextSegment> Segments { get; set; } = new List<ReferenceTextSegment>();

    [NotMapped]
    public string DisplayLabel => DocumentType == "ChapterPlan"
        ? $"Plan · {StoryChapter?.Title ?? "Capítulo"} · {OriginalFileName}"
        : $"Tomo · {OriginalFileName}";
}
