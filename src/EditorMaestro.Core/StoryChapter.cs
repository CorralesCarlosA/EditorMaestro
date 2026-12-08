namespace EditorMaestro.Core;

/// <summary>A chapter draft belonging to a book project.</summary>
public sealed class StoryChapter
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public StoryProject Project { get; set; } = null!;
    public string Title { get; set; } = string.Empty;
    public int Position { get; set; }
    public string DraftText { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public ICollection<ReferenceDocument> ContinuityPlans { get; set; } = new List<ReferenceDocument>();
}
