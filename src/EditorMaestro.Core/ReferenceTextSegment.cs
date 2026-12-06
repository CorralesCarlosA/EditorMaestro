namespace EditorMaestro.Core;

/// <summary>
/// A piece of extracted source text with a page or paragraph locator.
/// </summary>
public sealed class ReferenceTextSegment
{
    public int Id { get; set; }
    public int ReferenceDocumentId { get; set; }
    public ReferenceDocument ReferenceDocument { get; set; } = null!;
    public int Position { get; set; }
    public string Locator { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}
