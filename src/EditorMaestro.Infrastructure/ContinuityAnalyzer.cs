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
    string? ReferenceDocumentType,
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
    string? ReferenceDocumentType,
    string? ReferenceDocumentName,
    string? ReferenceLocator,
    string? EvidenceExcerpt,
    string Suggestion);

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
    string DocumentType,
    int? StoryChapterId,
    string DocumentName,
    int Position,
    string Locator,
    string Text,
    IReadOnlySet<string> Terms);

public sealed class ContinuityAnalyzer(OllamaLocalAiClient localAiClient)
{
    private const int ParagraphsPerChunk = 3;
    private const int MaxChunkCharacters = 1_200;
    private const int MaxEvidenceItems = 5;
    private const int MaxEvidenceCharacters = 240;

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
            var chapterId = chunk[0].ChapterId;
            var evidence = FindRelevantEvidence(chunk, evidenceSegments, chapterId);
            var previousContext = chunkIndex == 0
                ? Array.Empty<DraftParagraph>()
                : chunks[chunkIndex - 1].TakeLast(2).ToArray();
            var prompt = BuildPrompt(chunk, previousContext, evidence);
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
        int chapterId,
        string chapterTitle,
        int paragraphNumber,
        string paragraphText,
        IReadOnlyList<string> previousParagraphs,
        ContinuityReferenceCorpus corpus,
        CancellationToken cancellationToken = default)
    {
        var draft = new DraftParagraph(chapterTitle, chapterId, paragraphNumber, paragraphText);
        var evidence = FindRelevantEvidence(new[] { draft }, corpus.Segments, chapterId);
        var prompt = BuildLivePrompt(draft, previousParagraphs, evidence);
        var response = await localAiClient.ChatAsync(prompt, cancellationToken);
        return ParseLiveResult(response, evidence);
    }

    public ContinuityReferenceCorpus PrepareReferenceCorpus(
        IReadOnlyList<ReferenceDocument> referenceDocuments)
    {
        var segments = referenceDocuments
            .SelectMany(document => document.Segments
                .Where(segment => !string.IsNullOrWhiteSpace(segment.Text))
                .Select(segment => new ContinuityReferenceSegment(document.Id, document.DocumentType,
                    document.StoryChapterId, document.OriginalFileName,
                    segment.Position, segment.Locator, segment.Text, GetTerms(segment.Text))))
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

                if (current.Count >= ParagraphsPerChunk
                    || currentCharacters + text.Length > MaxChunkCharacters
                    || (current.Count > 0 && current[0].ChapterId != paragraph.ChapterId))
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
        IReadOnlyList<ContinuityReferenceSegment> segments,
        int chapterId)
    {
        var selected = new List<EvidenceExcerpt>();
        var used = new HashSet<(int DocumentId, string Locator)>();
        var eligibleSegments = segments.Where(segment =>
            segment.DocumentType == "Canon"
            || (segment.DocumentType == "ChapterPlan" && segment.StoryChapterId == chapterId)).ToList();
        var combinedTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var paragraph in chunk)
        {
            combinedTerms.UnionWith(GetTerms(paragraph.Text));
        }

        foreach (var paragraph in chunk)
        {
            var terms = GetTerms(paragraph.Text);
            if (terms.Count == 0)
            {
                continue;
            }

            var candidates = eligibleSegments
                .Where(segment => segment.DocumentType == "Canon")
                .Select(segment => new
                {
                    Segment = segment,
                    Matches = terms.Count(segment.Terms.Contains)
                })
                .Where(candidate => candidate.Matches > 0)
                .OrderByDescending(candidate => (double)candidate.Matches / Math.Sqrt(terms.Count))
                .ThenByDescending(candidate => candidate.Matches)
                .FirstOrDefault();

            if (candidates is not null)
            {
                AddEvidence(candidates.Segment, terms);
            }
        }

        var plans = eligibleSegments.Where(segment => segment.DocumentType == "ChapterPlan").ToList();
        var rankedPlans = plans
            .Select(segment => new { Segment = segment, Matches = combinedTerms.Count(segment.Terms.Contains) })
            .OrderByDescending(candidate => candidate.Matches)
            .ThenBy(candidate => candidate.Segment.Position)
            .ToList();
        var matchingPlans = rankedPlans.Where(candidate => candidate.Matches > 0).Take(2).ToList();
        var selectedPlans = matchingPlans.Count > 0
            ? matchingPlans
            : rankedPlans.Take(2).ToList();

        foreach (var plan in selectedPlans)
        {
            AddEvidence(plan.Segment, combinedTerms);
        }

        if (selected.Count < MaxEvidenceItems && combinedTerms.Count > 0)
        {
            foreach (var candidate in eligibleSegments
                .Select(segment => new { Segment = segment, Matches = combinedTerms.Count(segment.Terms.Contains) })
                .Where(candidate => candidate.Matches > 0)
                .OrderByDescending(candidate => candidate.Matches)
                .ThenByDescending(candidate => candidate.Segment.Position))
            {
                AddEvidence(candidate.Segment, combinedTerms);
                if (selected.Count >= MaxEvidenceItems)
                {
                    break;
                }
            }
        }

        return selected;

        void AddEvidence(ContinuityReferenceSegment segment, IReadOnlySet<string> terms)
        {
            if (selected.Count >= MaxEvidenceItems
                || !used.Add((segment.DocumentId, segment.Locator)))
            {
                return;
            }

            selected.Add(new EvidenceExcerpt(
                $"E{selected.Count + 1}", segment,
                TrimToRelevantWindow(segment.Text, terms)));
        }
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
        IReadOnlyList<DraftParagraph> previousContext,
        IReadOnlyList<EvidenceExcerpt> evidence)
    {
        var draft = string.Join("\n", paragraphs.Select((paragraph, index) =>
            $"D{index + 1} | {paragraph.ChapterTitle} | párrafo {paragraph.ParagraphNumber}: {paragraph.Text}"));
        var previous = previousContext.Count == 0
            ? "No hay párrafos anteriores en este bloque."
            : string.Join("\n", previousContext.Select(paragraph =>
                $"{paragraph.ChapterTitle} | párrafo {paragraph.ParagraphNumber}: {TrimContext(paragraph.Text, 300)}"));
        var sources = evidence.Count == 0
            ? "No se recuperaron fragmentos de los tomos para este bloque. No inventes evidencias ni contradicciones con los tomos."
            : string.Join("\n", evidence.Select(item =>
                $"{item.Id} | {DocumentTypeLabel(item.Segment.DocumentType)} · {item.Segment.DocumentName} | {item.Segment.Locator}: {item.Text}"));

        return "/no_think\n" +
            "Eres un revisor de continuidad narrativa. Analiza en español el fragmento actual, los párrafos inmediatamente anteriores y los extractos disponibles de tomos y planes del capítulo. " +
            "Comprueba el orden cronológico de los hechos, cambios de tiempo, ubicación y estado de personajes, contradicciones con el canon y cumplimiento del plan asociado al capítulo. " +
            "Marca solo problemas que merezcan revisión humana: contradicción directa con el canon, desviación clara del plan, dato importante del canon que parece nuevo o no respaldado, o incoherencia interna clara. " +
            "No marques como problema cada escena, diálogo, acción o descripción nueva: la historia puede avanzar más allá de los tomos. " +
            "Una ausencia en los extractos no demuestra que algo sea falso. Nunca inventes citas, nombres de tomo, párrafos ni hechos. " +
            "Para un problema de canon, cita el identificador E y una frase literal de ese extracto; si no hay evidencia literal, deja evidenceId y evidenceQuote en null y usa la categoría 'Dato de canon por confirmar'. " +
            "El campo paragraph debe ser el número D del bloque (1, 2, ...), no el número de párrafo impreso. La cita del borrador debe ser literal. " +
            "Responde únicamente con JSON válido, sin Markdown ni texto adicional, en este formato: " +
            "{\"findings\":[{\"paragraph\":1,\"category\":\"Contradicción posible|Desviación del plan|Dato de canon por confirmar|Continuidad cronológica\",\"severity\":\"Alta|Media|Baja\",\"draftQuote\":\"cita literal\",\"explanation\":\"motivo breve\",\"evidenceId\":\"E1 o null\",\"evidenceQuote\":\"cita literal de la fuente o null\",\"suggestion\":\"qué revisar\"}]}\n\n" +
            "CONTEXTO ANTERIOR EN ORDEN:\n" + previous + "\n\nBORRADOR ACTUAL:\n" + draft
            + "\n\nEXTRACTOS DE TOMOS Y PLANES:\n" + sources;
    }

    private static string BuildLivePrompt(
        DraftParagraph paragraph,
        IReadOnlyList<string> previousParagraphs,
        IReadOnlyList<EvidenceExcerpt> evidence)
    {
        var sources = evidence.Count == 0
            ? "No se recuperaron extractos relevantes de los tomos."
            : string.Join("\n", evidence.Select(item =>
                $"{item.Id} | {DocumentTypeLabel(item.Segment.DocumentType)} · {item.Segment.DocumentName} | {item.Segment.Locator}: {item.Text}"));

        var previous = previousParagraphs.Count == 0
            ? "No hay párrafos anteriores disponibles."
            : string.Join("\n", previousParagraphs.Select((text, index) => $"Anterior {index + 1}: {TrimContext(text, 240)}"));

        return "/no_think\n" +
            "Revisa el párrafo actual en el orden cronológico del borrador, los anteriores, el canon de los tomos y el plan de este capítulo. " +
            "Clasifica como 'compatible' si no detectas contradicción ni desviación clara del plan; no exijas que las acciones o diálogos nuevos ya aparezcan en los tomos. " +
            "Usa 'por_confirmar' con cautela, solo para un dato importante que el lector entendería como un hecho del canon y cuya veracidad no se puede comprobar; la falta de una coincidencia literal o de respaldo en los extractos no basta por sí sola para marcarlo. " +
            "Clasifica como 'contradiccion' solo si contradice claramente una cita literal de un tomo, como 'desviacion_plan' si contradice claramente un punto del plan, y como 'cronologia' si el orden temporal no encaja. " +
            "'Por confirmar' significa que no se encontró respaldo, no que el texto esté mal. No marques en rojo datos creativos nuevos ni el avance normal de la historia. No inventes citas ni hechos. Para contradicción o desviación, referencia E y copia evidencia literal; para los demás casos evidenceId y evidenceQuote son null. " +
            "Incluye una suggestion breve, específica y útil para el autor: explica qué dato, orden temporal o punto del plan debería aclarar o ajustar. Cuando la evidencia lo permita, indica una dirección narrativa o una frase de ejemplo apoyada en ella; nunca decidas el argumento por el autor ni inventes datos. En compatible, sugiere cómo puede seguir avanzando sin contradecir lo establecido. " +
            "Responde solo JSON válido, sin Markdown: {\"status\":\"compatible|por_confirmar|contradiccion|desviacion_plan|cronologia\",\"explanation\":\"motivo breve\",\"evidenceId\":\"E1 o null\",\"evidenceQuote\":\"cita literal o null\",\"suggestion\":\"orientación concreta para revisar o continuar\"}.\n\n" +
            $"CAPÍTULO: {paragraph.ChapterTitle}\nPÁRRAFOS ANTERIORES:\n{previous}\n\nPÁRRAFO ACTUAL:\n{paragraph.Text}\n\nTOMOS Y PLAN DE CAPÍTULO:\n{sources}";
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
                "No se pudo interpretar la respuesta del modelo; vuelve a revisar el párrafo.", null, null, null, null,
                "Revisa manualmente el párrafo con el plan del capítulo y los tomos; el auditor no pudo generar una orientación confiable.");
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
                "desviacion_plan" or "desviación_plan" => "Desviación del plan",
                "cronologia" => "Continuidad cronológica",
                _ => "Por confirmar"
            };
            var sourceId = GetString(root, "evidenceId");
            var source = evidence.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, sourceId, StringComparison.OrdinalIgnoreCase));
            var quote = GetString(root, "evidenceQuote");

            if ((status is "Contradicción posible" or "Desviación del plan")
                && (source is null || string.IsNullOrWhiteSpace(quote)
                    || !source.Text.Contains(quote, StringComparison.OrdinalIgnoreCase)))
            {
                status = "Por confirmar";
                source = null;
                quote = string.Empty;
            }

            var explanation = GetString(root, "explanation");
            var suggestion = GetString(root, "suggestion");
            if (string.IsNullOrWhiteSpace(suggestion))
            {
                suggestion = status == "Compatible"
                    ? "Puedes continuar la escena y mantener presentes los hechos ya establecidos."
                    : "Comprueba el punto señalado con el plan y la cita de referencia antes de cambiar el texto.";
            }

            return new LiveContinuityResult(
                status,
                explanation,
                source?.Segment.DocumentType,
                source?.Segment.DocumentName,
                source?.Segment.Locator,
                source is null ? null : quote,
                suggestion);
        }
        catch (JsonException)
        {
            return new LiveContinuityResult("Por confirmar",
                "La respuesta no llegó en el formato esperado; vuelve a revisar el párrafo.", null, null, null, null,
                "Vuelve a ejecutar la revisión o comprueba manualmente este párrafo contra el plan y los tomos.");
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
                    if (category is "Contradicción posible" or "Desviación del plan")
                    {
                        continue;
                    }

                    source = null;
                    evidenceQuote = string.Empty;
                }

                if ((category is "Contradicción posible" or "Desviación del plan") && source is null)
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
                    source?.Segment.DocumentType,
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
        if (value.Contains("plan", StringComparison.OrdinalIgnoreCase)
            || value.Contains("desvi", StringComparison.OrdinalIgnoreCase))
        {
            return "Desviación del plan";
        }

        if (value.Contains("cronolog", StringComparison.OrdinalIgnoreCase))
        {
            return "Continuidad cronológica";
        }

        if (value.Contains("contradic", StringComparison.OrdinalIgnoreCase))
        {
            return "Contradicción posible";
        }

        if (value.Contains("coher", StringComparison.OrdinalIgnoreCase))
        {
            return "Continuidad cronológica";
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

    private static string DocumentTypeLabel(string documentType)
    {
        return documentType == "ChapterPlan" ? "Plan del capítulo" : "Tomo de canon";
    }

    private static string TrimContext(string text, int maxLength)
    {
        return text.Length <= maxLength ? text : "…" + text[^maxLength..];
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
