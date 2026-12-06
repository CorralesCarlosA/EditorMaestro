namespace EditorMaestro.Core;

/// <summary>
/// A preserved PDF or DOCX source attached to a writing project.
/// </summary>
public sealed class ReferenceDocument
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public StoryProject Project { get; set; } = null!;
    public string OriginalFileName { get; set; } = string.Empty;
    public string StoredRelativePath { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public DateTime ImportedAtUtc { get; set; } = DateTime.UtcNow;
    public string? ExtractionWarning { get; set; }
    public ICollection<ReferenceTextSegment> Segments { get; set; } = new List<ReferenceTextSegment>();
}
