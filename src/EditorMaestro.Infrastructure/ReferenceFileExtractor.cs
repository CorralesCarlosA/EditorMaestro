using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace EditorMaestro.Infrastructure;

public sealed record ExtractedTextSegment(int Position, string Locator, string Text);

public sealed record DocumentExtractionResult(
    IReadOnlyList<ExtractedTextSegment> Segments,
    string? Warning);

public sealed class ReferenceFileExtractor
{
    public DocumentExtractionResult Extract(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".pdf" => ExtractPdf(filePath),
            ".docx" => ExtractDocx(filePath),
            _ => throw new NotSupportedException("Solo se admiten archivos PDF y DOCX.")
        };
    }

    private static DocumentExtractionResult ExtractPdf(string filePath)
    {
        using var document = PdfDocument.Open(filePath);
        var segments = document.GetPages()
            .Select(page => new ExtractedTextSegment(
                page.Number,
                $"Página {page.Number}",
                ContentOrderTextExtractor.GetText(page).Trim()))
            .ToList();

        var warning = segments.All(segment => string.IsNullOrWhiteSpace(segment.Text))
            ? "No se pudo extraer texto. El PDF puede ser un escaneo y necesitar OCR."
            : null;

        return new DocumentExtractionResult(segments, warning);
    }

    private static DocumentExtractionResult ExtractDocx(string filePath)
    {
        using var document = WordprocessingDocument.Open(filePath, false);
        var body = document.MainDocumentPart?.Document?.Body
            ?? throw new InvalidDataException("El DOCX no contiene un cuerpo de documento legible.");

        var paragraphs = body.Descendants<Paragraph>().ToList();
        var segments = paragraphs
            .Select((paragraph, index) => new ExtractedTextSegment(
                index + 1,
                $"Párrafo {index + 1}",
                paragraph.InnerText?.Trim() ?? string.Empty))
            .Where(segment => !string.IsNullOrWhiteSpace(segment.Text))
            .ToList();

        var warning = segments.Count == 0
            ? "No se encontró texto legible en el DOCX."
            : null;

        return new DocumentExtractionResult(segments, warning);
    }
}
