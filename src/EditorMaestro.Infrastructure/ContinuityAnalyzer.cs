using System.Text.Json;
using System.Text.RegularExpressions;
using EditorMaestro.Core;

namespace EditorMaestro.Infrastructure;

public sealed record ContinuityFinding(
    string ChapterTitle,
    int ParagraphNumber,
    string Category,
    string Severity,
    string DraftExcerpt,
    string Explanation,
    string? ReferenceDocumentName,
    string? ReferenceLocator,
    string? EvidenceExcerpt,
    string Suggestion);

public sealed record ContinuityAnalysisResult(
    IReadOnlyList<ContinuityFinding> Findings,
    int ParagraphsReviewed,
    int ChunksReviewed);

public sealed record LiveContinuityResult(
    string Status,
    string Explanation,
    string? ReferenceDocumentName,
    string? ReferenceLocator,
    string? EvidenceExcerpt);

public sealed class ContinuityReferenceCorpus
{
    internal ContinuityReferenceCorpus(IReadOnlyList<ContinuityReferenceSegment> segments)
    {
        Segments = segments;
    }

    internal IReadOnlyList<ContinuityReferenceSegment> Segments { get; }
    public int SegmentCount => Segments.Count;
}

internal sealed record ContinuityReferenceSegment(
    int DocumentId,
    string DocumentName,
    string Locator,
    string Text,
    IReadOnlySet<string> Terms);

public sealed class ContinuityAnalyzer(OllamaLocalAiClient localAiClient)
{
    private const int ParagraphsPerChunk = 3;
    private const int MaxChunkCharacters = 1_800;
    private const int MaxEvidenceItems = 4;
    private const int MaxEvidenceCharacters = 400;

    private static readonly Regex TokenPattern = new("[\\p{L}\\p{Nd}]{3,}", RegexOptions.Compiled);
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "que", "los", "las", "una", "uno", "unos", "unas", "por", "para", "con", "sin", "del", "al",
        "sus", "sobre", "entre", "desde", "hasta", "como", "pero", "porque", "cuando", "donde", "quien",
        "quienes", "este", "esta", "estos", "estas", "ese", "esa", "esos", "esas", "ellos", "ellas", "ella",
        "ello", "ellos", "usted", "ustedes", "habia", "habian", "fue", "eran", "ser", "estar", "estaba",
        "estaban", "tiene", "tenia", "tienen", "hacia", "hizo", "dijo", "todo", "toda", "todos", "todas",
        "muy", "mas", "menos", "tambien", "entonces", "despues", "antes", "aqui", "alli", "aquel", "aquella",
        "mientras", "aunque", "cada", "algo", "nada", "cual", "cuales", "esto", "eso", "esa", "ese"
    };

    public async Task<ContinuityAnalysisResult> AnalyzeAsync(
        IReadOnlyList<StoryChapter> chapters,
        IReadOnlyList<ReferenceDocument> referenceDocuments,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var paragraphs = chapters
            .OrderBy(chapter => chapter.Position)
            .SelectMany(chapter => SplitParagraphs(chapter))
            .ToList();

        if (paragraphs.Count == 0)
        {
            return new ContinuityAnalysisResult(Array.Empty<ContinuityFinding>(), 0, 0);
        }

        var evidenceSegments = PrepareReferenceCorpus(referenceDocuments).Segments;

        var chunks = BuildChunks(paragraphs);
        var findings = new List<ContinuityFinding>();

        for (var chunkIndex = 0; chunkIndex < chunks.Count; chunkIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Analizando bloque {chunkIndex + 1} de {chunks.Count}…");

            var chunk = chunks[chunkIndex];
            var evidence = FindRelevantEvidence(chunk, evidenceSegments);
            var prompt = BuildPrompt(chunk, evidence);
            var response = await localAiClient.ChatAsync(prompt, cancellationToken);
            findings.AddRange(ParseFindings(response, chunk, evidence));
        }

        return new ContinuityAnalysisResult(
            findings
                .DistinctBy(finding => (finding.ChapterTitle, finding.ParagraphNumber,
                    finding.Category, finding.DraftExcerpt))
                .ToList(),
            paragraphs.Select(paragraph => (paragraph.ChapterTitle, paragraph.ParagraphNumber)).Distinct().Count(),
            chunks.Count);
    }

    public async Task<LiveContinuityResult> AnalyzeLiveParagraphAsync(
        string chapterTitle,
        int paragraphNumber,
        string paragraphText,
        ContinuityReferenceCorpus corpus,
        CancellationToken cancellationToken = default)
    {
        var draft = new DraftParagraph(chapterTitle, 0, paragraphNumber, paragraphText);
        var evidence = FindRelevantEvidence(new[] { draft }, corpus.Segments);
        var prompt = BuildLivePrompt(draft, evidence);
        var response = await localAiClient.ChatAsync(prompt, cancellationToken);
        return ParseLiveResult(response, evidence);
    }

    public ContinuityReferenceCorpus PrepareReferenceCorpus(
        IReadOnlyList<ReferenceDocument> referenceDocuments)
    {
        var segments = referenceDocuments
            .SelectMany(document => document.Segments
                .Where(segment => !string.IsNullOrWhiteSpace(segment.Text))
                .Select(segment => new ContinuityReferenceSegment(document.Id, document.OriginalFileName,
                    segment.Locator, segment.Text, GetTerms(segment.Text))))
            .ToList();
        return new ContinuityReferenceCorpus(segments);
    }

    private static IReadOnlyList<DraftParagraph> SplitParagraphs(StoryChapter chapter)
    {
        var lines = chapter.DraftText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var result = new List<DraftParagraph>();
        var paragraphNumber = 0;
        foreach (var line in lines)
        {
            var text = line.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            paragraphNumber++;
            result.Add(new DraftParagraph(chapter.Title, chapter.Id, paragraphNumber, text));
        }

        return result;
    }

    private static IReadOnlyList<IReadOnlyList<DraftParagraph>> BuildChunks(
        IReadOnlyList<DraftParagraph> paragraphs)
    {
        var chunks = new List<IReadOnlyList<DraftParagraph>>();
        var current = new List<DraftParagraph>();
        var currentCharacters = 0;

        foreach (var paragraph in paragraphs)
        {
            var remaining = paragraph.Text;
            while (remaining.Length > 0)
            {
                var available = Math.Max(500, MaxChunkCharacters - currentCharacters);
                var take = Math.Min(remaining.Length, available);
                if (take < remaining.Length)
                {
                    var boundary = remaining.LastIndexOf(' ', take - 1, take);
                    if (boundary > take / 2)
                    {
                        take = boundary;
                    }
                }

                var text = remaining[..take].Trim();
                if (text.Length == 0)
                {
                    break;
                }

                if (current.Count >= ParagraphsPerChunk || currentCharacters + text.Length > MaxChunkCharacters)
                {
                    chunks.Add(current);
                    current = new List<DraftParagraph>();
                    currentCharacters = 0;
                }

                current.Add(paragraph with { Text = text });
                currentCharacters += text.Length;
                remaining = remaining[take..].TrimStart();

                if (current.Count >= ParagraphsPerChunk || currentCharacters >= MaxChunkCharacters)
                {
                    chunks.Add(current);
                    current = new List<DraftParagraph>();
                    currentCharacters = 0;
                }
            }
        }

        if (current.Count > 0)
        {
            chunks.Add(current);
        }

        return chunks;
    }

    private static IReadOnlyList<EvidenceExcerpt> FindRelevantEvidence(
        IReadOnlyList<DraftParagraph> chunk,
        IReadOnlyList<ContinuityReferenceSegment> segments)
    {
        var selected = new List<EvidenceExcerpt>();
        var used = new HashSet<(int DocumentId, string Locator)>();

        foreach (var paragraph in chunk)
        {
            var terms = GetTerms(paragraph.Text);
            if (terms.Count == 0)
            {
                continue;
            }

            var candidates = segments
                .Select(segment => new
                {
                    Segment = segment,
                    Matches = terms.Count(segment.Terms.Contains)
                })
                .Where(candidate => candidate.Matches > 0)
                .OrderByDescending(candidate => (double)candidate.Matches / Math.Sqrt(terms.Count))
                .ThenByDescending(candidate => candidate.Matches)
                .Take(3);

            foreach (var candidate in candidates)
            {
                var key = (candidate.Segment.DocumentId, candidate.Segment.Locator);
                if (used.Add(key))
                {
                    selected.Add(new EvidenceExcerpt(
                        $"E{selected.Count + 1}", candidate.Segment,
                        TrimToRelevantWindow(candidate.Segment.Text, terms)));
                }

                if (selected.Count >= MaxEvidenceItems)
                {
                    return selected;
                }
            }
        }

        return selected;
    }

    private static HashSet<string> GetTerms(string text)
    {
        return TokenPattern.Matches(text)
            .Select(match => match.Value.ToLowerInvariant())
            .Where(term => !StopWords.Contains(term))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string TrimToRelevantWindow(string text, IReadOnlySet<string> terms)
    {
        if (text.Length <= MaxEvidenceCharacters)
        {
            return text;
        }

        var firstMatch = TokenPattern.Matches(text)
            .FirstOrDefault(match => terms.Contains(match.Value));
        var start = firstMatch is null ? 0 : Math.Max(0, firstMatch.Index - 180);
        if (start + MaxEvidenceCharacters > text.Length)
        {
            start = text.Length - MaxEvidenceCharacters;
        }

        var excerpt = text.Substring(start, MaxEvidenceCharacters).Trim();
        return (start > 0 ? "…" : string.Empty) + excerpt
            + (start + MaxEvidenceCharacters < text.Length ? "…" : string.Empty);
    }

    private static string BuildPrompt(
        IReadOnlyList<DraftParagraph> paragraphs,
        IReadOnlyList<EvidenceExcerpt> evidence)
    {
        var draft = string.Join("\n", paragraphs.Select((paragraph, index) =>
            $"D{index + 1} | {paragraph.ChapterTitle} | párrafo {paragraph.ParagraphNumber}: {paragraph.Text}"));
        var sources = evidence.Count == 0
            ? "No se recuperaron fragmentos de los tomos para este bloque. No inventes evidencias ni contradicciones con los tomos."
            : string.Join("\n", evidence.Select(item =>
                $"{item.Id} | {item.Segment.DocumentName} | {item.Segment.Locator}: {item.Text}"));

        return "/no_think\n" +
            "Eres un revisor de continuidad narrativa. Analiza en español el fragmento de borrador y, si existen, los extractos de los tomos. " +
            "Marca solo problemas que merezcan revisión humana: contradicción directa con un extracto, dato importante del canon que parece nuevo o no respaldado, o incoherencia interna clara entre estos párrafos. " +
            "No marques como problema cada escena, diálogo, acción o descripción nueva: la historia puede avanzar más allá de los tomos. " +
            "Una ausencia en los extractos no demuestra que algo sea falso. Nunca inventes citas, nombres de tomo, párrafos ni hechos. " +
            "Para un problema de canon, cita el identificador E y una frase literal de ese extracto; si no hay evidencia literal, deja evidenceId y evidenceQuote en null y usa la categoría 'Dato de canon por confirmar'. " +
            "El campo paragraph debe ser el número D del bloque (1, 2, ...), no el número de párrafo impreso. La cita del borrador debe ser literal. " +
            "Responde únicamente con JSON válido, sin Markdown ni texto adicional, en este formato: " +
            "{\"findings\":[{\"paragraph\":1,\"category\":\"Contradicción posible|Dato de canon por confirmar|Coherencia interna\",\"severity\":\"Alta|Media|Baja\",\"draftQuote\":\"cita literal\",\"explanation\":\"motivo breve\",\"evidenceId\":\"E1 o null\",\"evidenceQuote\":\"cita literal del tomo o null\",\"suggestion\":\"qué revisar\"}]}\n\n" +
            "BORRADOR:\n" + draft + "\n\nEXTRACTOS DE LOS TOMOS:\n" + sources;
    }

    private static string BuildLivePrompt(DraftParagraph paragraph, IReadOnlyList<EvidenceExcerpt> evidence)
    {
        var sources = evidence.Count == 0
            ? "No se recuperaron extractos relevantes de los tomos."
            : string.Join("\n", evidence.Select(item =>
                $"{item.Id} | {item.Segment.DocumentName} | {item.Segment.Locator}: {item.Text}"));

        return "/no_think\n" +
            "Revisa este párrafo del borrador contra los extractos disponibles de los tomos. " +
            "Clasifica como 'compatible' si no contradice el canon conocido; no exijas que las acciones o diálogos nuevos ya aparezcan en los tomos. " +
            "Clasifica como 'por_confirmar' si introduce un dato importante sobre personajes, lugares, relaciones o reglas del mundo que no puedes verificar en los extractos. " +
            "Clasifica como 'contradiccion' solo si contradice claramente una cita literal de un tomo. " +
            "'Por confirmar' significa que no se encontró respaldo, no que el texto esté mal. No inventes citas. Si hay contradicción, referencia E y copia evidencia literal; para los demás casos evidenceId y evidenceQuote son null. " +
            "Responde solo JSON válido, sin Markdown: {\"status\":\"compatible|por_confirmar|contradiccion\",\"explanation\":\"motivo breve\",\"evidenceId\":\"E1 o null\",\"evidenceQuote\":\"cita literal o null\"}.\n\n" +
            $"CAPÍTULO: {paragraph.ChapterTitle}\nPÁRRAFO: {paragraph.Text}\n\nEXTRACTOS:\n{sources}";
    }

    private static LiveContinuityResult ParseLiveResult(
        string response,
        IReadOnlyList<EvidenceExcerpt> evidence)
    {
        var jsonStart = response.IndexOf('{');
        var jsonEnd = response.LastIndexOf('}');
        if (jsonStart < 0 || jsonEnd <= jsonStart)
        {
            return new LiveContinuityResult("Por confirmar",
                "No se pudo interpretar la respuesta del modelo; vuelve a revisar el párrafo.", null, null, null);
        }

        try
        {
            using var json = JsonDocument.Parse(response[jsonStart..(jsonEnd + 1)]);
            var root = json.RootElement;
            var rawStatus = GetString(root, "status");
            var status = rawStatus.ToLowerInvariant() switch
            {
                "compatible" => "Compatible",
                "contradiccion" or "contradicción" => "Contradicción posible",
                _ => "Por confirmar"
            };
            var sourceId = GetString(root, "evidenceId");
            var source = evidence.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, sourceId, StringComparison.OrdinalIgnoreCase));
            var quote = GetString(root, "evidenceQuote");

            if (status == "Contradicción posible"
                && (source is null || string.IsNullOrWhiteSpace(quote)
                    || !source.Text.Contains(quote, StringComparison.OrdinalIgnoreCase)))
            {
                status = "Por confirmar";
                source = null;
                quote = string.Empty;
            }

            return new LiveContinuityResult(
                status,
                GetString(root, "explanation"),
                source?.Segment.DocumentName,
                source?.Segment.Locator,
                source is null ? null : quote);
        }
        catch (JsonException)
        {
            return new LiveContinuityResult("Por confirmar",
                "La respuesta no llegó en el formato esperado; vuelve a revisar el párrafo.", null, null, null);
        }
    }

    private static IReadOnlyList<ContinuityFinding> ParseFindings(
        string response,
        IReadOnlyList<DraftParagraph> paragraphs,
        IReadOnlyList<EvidenceExcerpt> evidence)
    {
        var jsonStart = response.IndexOf('{');
        var jsonEnd = response.LastIndexOf('}');
        if (jsonStart < 0 || jsonEnd <= jsonStart)
        {
            return Array.Empty<ContinuityFinding>();
        }

        try
        {
            using var json = JsonDocument.Parse(response[jsonStart..(jsonEnd + 1)]);
            if (!json.RootElement.TryGetProperty("findings", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<ContinuityFinding>();
            }

            var findings = new List<ContinuityFinding>();
            foreach (var item in items.EnumerateArray())
            {
                var draftIndex = GetInt(item, "paragraph") - 1;
                if (draftIndex < 0 || draftIndex >= paragraphs.Count)
                {
                    continue;
                }

                var paragraph = paragraphs[draftIndex];
                var quote = GetString(item, "draftQuote");
                if (string.IsNullOrWhiteSpace(quote)
                    || !paragraph.Text.Contains(quote, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var category = NormalizeCategory(GetString(item, "category"));
                var evidenceId = GetString(item, "evidenceId");
                var source = evidence.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, evidenceId, StringComparison.OrdinalIgnoreCase));
                var evidenceQuote = GetString(item, "evidenceQuote");

                if (source is not null && (string.IsNullOrWhiteSpace(evidenceQuote)
                    || !source.Text.Contains(evidenceQuote, StringComparison.OrdinalIgnoreCase)))
                {
                    if (category == "Contradicción posible")
                    {
                        continue;
                    }

                    source = null;
                    evidenceQuote = string.Empty;
                }

                if (category == "Contradicción posible" && source is null)
                {
                    continue;
                }

                findings.Add(new ContinuityFinding(
                    paragraph.ChapterTitle,
                    paragraph.ParagraphNumber,
                    category,
                    NormalizeSeverity(GetString(item, "severity")),
                    quote,
                    GetString(item, "explanation"),
                    source?.Segment.DocumentName,
                    source?.Segment.Locator,
                    source is null ? null : evidenceQuote,
                    GetString(item, "suggestion")));
            }

            return findings;
        }
        catch (JsonException)
        {
            return Array.Empty<ContinuityFinding>();
        }
    }

    private static string NormalizeCategory(string value)
    {
        if (value.Contains("contradic", StringComparison.OrdinalIgnoreCase))
        {
            return "Contradicción posible";
        }

        if (value.Contains("coher", StringComparison.OrdinalIgnoreCase))
        {
            return "Coherencia interna";
        }

        return "Dato de canon por confirmar";
    }

    private static string NormalizeSeverity(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "alta" => "Alta",
            "baja" => "Baja",
            _ => "Media"
        };
    }

    private static string GetString(JsonElement item, string propertyName)
    {
        return item.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.String
            ? property.GetString()?.Trim() ?? string.Empty
            : string.Empty;
    }

    private static int GetInt(JsonElement item, string propertyName)
    {
        return item.TryGetProperty(propertyName, out var property)
            && property.TryGetInt32(out var value) ? value : 0;
    }

    private sealed record DraftParagraph(string ChapterTitle, int ChapterId, int ParagraphNumber, string Text);
    private sealed record EvidenceExcerpt(string Id, ContinuityReferenceSegment Segment, string Text);
}
