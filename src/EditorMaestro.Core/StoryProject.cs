namespace EditorMaestro.Core;

/// <summary>
/// A writing project and its current draft.
/// </summary>
public sealed class StoryProject
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string DraftText { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public ICollection<ReferenceDocument> ReferenceDocuments { get; set; } = new List<ReferenceDocument>();
    public ICollection<StoryChapter> Chapters { get; set; } = new List<StoryChapter>();
}
