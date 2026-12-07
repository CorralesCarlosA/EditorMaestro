using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using System.IO;
using Path = System.IO.Path;
using EditorMaestro.Core;
using EditorMaestro.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace EditorMaestro.Desktop;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly DbContextOptions<EditorMaestroDbContext> _databaseOptions;
    private readonly OllamaLocalAiClient _localAiClient;
    private readonly ContinuityAnalyzer _continuityAnalyzer;
    private readonly DispatcherTimer _auditorDebounceTimer;
    private ContinuityReferenceCorpus? _auditorCorpus;
    private readonly ReferenceFileExtractor _referenceFileExtractor = new();
    private StoryProject? _currentProject;
    private StoryChapter? _currentChapter;
    private bool _isLoadingDraft;
    private bool _suppressProjectSelectionChange;
    private bool _suppressChapterSelectionChange;
    private bool _isSaving;
    private bool _referencePaneVisible = true;
    private bool _auditorEnabled;
    private bool _liveAuditInProgress;
    private bool _liveAuditPending;
    private bool _isApplyingAuditFormatting;
    private int _draftChangeVersion;
    private CancellationTokenSource? _liveAuditCancellation;

    public MainWindow(DbContextOptions<EditorMaestroDbContext> databaseOptions, OllamaLocalAiClient localAiClient)
    {
        InitializeComponent();
        _databaseOptions = databaseOptions;
        _localAiClient = localAiClient;
        _continuityAnalyzer = new ContinuityAnalyzer(localAiClient);
        _auditorDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _auditorDebounceTimer.Tick += AuditorDebounceTimer_Tick;
        Closed += (_, _) =>
        {
            _auditorDebounceTimer.Stop();
            _liveAuditCancellation?.Cancel();
            _localAiClient.Dispose();
        };
        Loaded += async (_, _) => await LoadProjectsAsync();
    }

    private async void TestLocalAiButton_Click(object sender, RoutedEventArgs e)
    {
        TestLocalAiButton.IsEnabled = false;
        TestLocalAiButton.Content = "Conectando…";
        try
        {
            var response = await _localAiClient.ChatAsync(
                "Responde exactamente con estas palabras: IA local lista.");
            MessageBox.Show(
                $"El modelo local respondió correctamente:\n\n{response}\n\n"
                + "Esta comprobación usó solo una frase de prueba; no envió el manuscrito.",
                "IA local conectada",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"No se pudo conectar con el motor local.\n\n{exception.Message}",
                "IA local no disponible",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            TestLocalAiButton.Content = "Probar IA local";
            TestLocalAiButton.IsEnabled = true;
        }
    }

    private async Task LoadProjectsAsync(int? projectIdToSelect = null)
    {
        await using var database = new EditorMaestroDbContext(_databaseOptions);
        var projects = await database.Projects
            .AsNoTracking()
            .OrderByDescending(project => project.UpdatedAtUtc)
            .ThenBy(project => project.Name)
            .ToListAsync();

        ProjectsList.ItemsSource = projects;

        if (projects.Count == 0)
        {
            _currentProject = null;
            _currentChapter = null;
            CurrentProjectName.Text = "Crea o selecciona un libro";
            _isLoadingDraft = true;
            ClearDraftText();
            _isLoadingDraft = false;
            DraftTextBox.IsEnabled = false;
            SaveButton.IsEnabled = false;
            PreviewBookButton.IsEnabled = false;
            CreateChapterButton.IsEnabled = false;
            RenameChapterButton.IsEnabled = false;
            ChapterTitleBox.IsEnabled = false;
            ChaptersList.ItemsSource = null;
            ImportReferenceButton.IsEnabled = false;
            ReimportReferenceButton.IsEnabled = false;
            DeleteReferenceButton.IsEnabled = false;
            ReferenceDocumentsList.ItemsSource = null;
            ReferencePreviewBox.Clear();
            ReanalyzeContinuityButton.IsEnabled = false;
            FullBookReviewButton.IsEnabled = false;
            StatusText.Text = "Aún no hay proyectos guardados.";
            ReferenceStatusText.Text = "Selecciona un proyecto para añadir tomos.";
            return;
        }

        ProjectsList.SelectedValue = projectIdToSelect ?? projects[0].Id;
    }

    private async void CreateProject_Click(object sender, RoutedEventArgs e)
    {
        var name = ProjectNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("Escribe un nombre para el proyecto.", "Falta el nombre",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var now = DateTime.UtcNow;
            var project = new StoryProject
            {
                Name = name,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Chapters = new List<StoryChapter>
                {
                    new() { Title = "Capítulo 1", Position = 1, DraftText = string.Empty, UpdatedAtUtc = now }
                }
            };

            await using (var database = new EditorMaestroDbContext(_databaseOptions))
            {
                database.Projects.Add(project);
                await database.SaveChangesAsync();
            }

            ProjectNameBox.Clear();
            await LoadProjectsAsync(project.Id);
            StatusText.Text = "Libro creado. Puedes añadir capítulos y escribir.";
        }
        catch (Exception exception)
        {
            ShowDatabaseError(exception);
        }
    }

    private async void ProjectsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProjectSelectionChange)
        {
            return;
        }

        if (ProjectsList.SelectedItem is not StoryProject selectedProject)
        {
            return;
        }

        if (_auditorEnabled)
        {
            StopAuditor();
        }

        try
        {
            await using var database = new EditorMaestroDbContext(_databaseOptions);
            _currentProject = await database.Projects
                .AsNoTracking()
                .SingleOrDefaultAsync(project => project.Id == selectedProject.Id);

            if (_currentProject is null)
            {
                return;
            }

            CurrentProjectName.Text = _currentProject.Name;
            _currentChapter = null;
            ChapterTitleBox.IsEnabled = true;
            CreateChapterButton.IsEnabled = true;
            ClearDraftText();
            DraftTextBox.IsEnabled = false;
            SaveButton.IsEnabled = false;
            StatusText.Text = "Libro abierto. Selecciona un capítulo.";
            ImportReferenceButton.IsEnabled = true;
            await LoadReferenceDocumentsAsync(_currentProject.Id);
            await LoadChaptersAsync(_currentProject.Id);
        }
        catch (Exception exception)
        {
            ShowDatabaseError(exception);
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var currentProject = _currentProject;
        var currentChapter = _currentChapter;
        if (currentProject is null || currentChapter is null || _isSaving)
        {
            return;
        }

        _isSaving = true;
        SaveButton.IsEnabled = false;
        SaveProgress.Visibility = Visibility.Visible;
        StatusText.Text = "Guardando…";

        try
        {
            await using var database = new EditorMaestroDbContext(_databaseOptions);
            var chapter = await database.Chapters
                .SingleOrDefaultAsync(item => item.Id == currentChapter.Id
                    && item.ProjectId == currentProject.Id);

            if (chapter is null)
            {
                StatusText.Text = "No se encontró el capítulo para guardar.";
                return;
            }

            chapter.DraftText = ReadDraftText();
            chapter.UpdatedAtUtc = DateTime.UtcNow;
            var project = await database.Projects.SingleAsync(item => item.Id == currentProject.Id);
            project.UpdatedAtUtc = DateTime.UtcNow;
            await database.SaveChangesAsync();

            _suppressProjectSelectionChange = true;
            try
            {
                await LoadProjectsAsync(project.Id);
            }
            finally
            {
                _suppressProjectSelectionChange = false;
            }

            _currentProject = project;
            _currentChapter = chapter;
            StatusText.Text = $"Guardado correctamente · {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception exception)
        {
            StatusText.Text = "No se pudo guardar.";
            ShowDatabaseError(exception);
        }
        finally
        {
            _isSaving = false;
            SaveProgress.Visibility = Visibility.Collapsed;
            SaveButton.IsEnabled = _currentProject is not null;
        }
    }

    private void DraftTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isLoadingDraft && !_isApplyingAuditFormatting && !_isSaving && _currentChapter is not null)
        {
            StatusText.Text = "Cambios sin guardar.";
            _draftChangeVersion++;
            if (_auditorEnabled)
            {
                if (DraftTextBox.CaretPosition.Paragraph is { } editedParagraph)
                {
                    ClearAuditFormatting(editedParagraph);
                }
                StatusText.Text = "Auditor encendido · esperando una pausa para revisar…";
                _auditorDebounceTimer.Stop();
                _auditorDebounceTimer.Start();
            }
        }
    }

    private void AuditorDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _auditorDebounceTimer.Stop();
        _ = RunLiveAuditAsync();
    }

    private async void AuditorToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_auditorEnabled)
        {
            StopAuditor();
            return;
        }

        if (_currentProject is null || _currentChapter is null)
        {
            return;
        }

        ReanalyzeContinuityButton.IsEnabled = false;
        ReanalyzeContinuityButton.Content = "Cargando tomos…";
        StatusText.Text = "Cargando el contenido de los tomos en memoria…";

        try
        {
            await using var database = new EditorMaestroDbContext(_databaseOptions);
            var documents = await database.ReferenceDocuments
                .AsNoTracking()
                .Where(document => document.ProjectId == _currentProject.Id)
                .Include(document => document.Segments)
                .ToListAsync();

            if (documents.Count == 0 || documents.All(document => document.Segments.Count == 0))
            {
                MessageBox.Show(this,
                    "No hay texto extraído de los tomos para cargar. Comprueba los archivos importados.",
                    "Sin texto de referencia", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _auditorCorpus = _continuityAnalyzer.PrepareReferenceCorpus(documents);
            _auditorEnabled = true;
            _liveAuditPending = false;
            ReanalyzeContinuityButton.Content = "Apagar auditor";
            ReferenceStatusText.Text = $"Auditor activo · {_auditorCorpus.SegmentCount} fragmentos de tomos cargados en memoria.";
            StatusText.Text = "Auditor encendido · revisará el párrafo cuando hagas una pausa.";
            UpdateContinuityButtonState();
            ScheduleLiveAudit();
        }
        catch (Exception exception)
        {
            ReanalyzeContinuityButton.Content = "Encender auditor";
            MessageBox.Show(this,
                $"No se pudieron cargar los tomos para el auditor.\n\n{exception.Message}",
                "Error al encender el auditor", MessageBoxButton.OK, MessageBoxImage.Error);
            UpdateContinuityButtonState();
        }
        finally
        {
            if (!_auditorEnabled)
            {
                ReanalyzeContinuityButton.Content = "Encender auditor";
                UpdateContinuityButtonState();
            }
        }
    }

    private async Task RunLiveAuditAsync()
    {
        if (!_auditorEnabled || _currentChapter is null || _auditorCorpus is null)
        {
            return;
        }

        if (_liveAuditInProgress)
        {
            _liveAuditPending = true;
            return;
        }

        var paragraph = DraftTextBox.CaretPosition.Paragraph;
        if (paragraph is null)
        {
            return;
        }

        var paragraphText = ReadParagraphText(paragraph);
        if (paragraphText.Length < 12)
        {
            StatusText.Text = "Auditor encendido · continúa escribiendo en este párrafo.";
            return;
        }

        var chapter = _currentChapter;
        var chapterId = chapter.Id;
        var paragraphIndex = DraftTextBox.Document.Blocks.OfType<Paragraph>()
            .TakeWhile(item => !ReferenceEquals(item, paragraph)).Count() + 1;
        var changeVersion = _draftChangeVersion;
        var cancellation = new CancellationTokenSource();
        _liveAuditCancellation = cancellation;
        _liveAuditInProgress = true;
        _liveAuditPending = false;

        try
        {
            StatusText.Text = "Auditor local revisando el párrafo…";
            var result = await _continuityAnalyzer.AnalyzeLiveParagraphAsync(
                chapter.Title, paragraphIndex, paragraphText, _auditorCorpus, cancellation.Token);

            if (!_auditorEnabled || changeVersion != _draftChangeVersion
                || _currentChapter?.Id != chapterId
                || !ReferenceEquals(paragraph, DraftTextBox.CaretPosition.Paragraph)
                || !string.Equals(paragraphText, ReadParagraphText(paragraph), StringComparison.Ordinal))
            {
                _liveAuditPending = _auditorEnabled;
                return;
            }

            ApplyAuditFormatting(paragraph, result.Status);
            var source = string.IsNullOrWhiteSpace(result.ReferenceDocumentName)
                ? string.Empty
                : $" · {result.ReferenceDocumentName}, {result.ReferenceLocator}";
            StatusText.Text = $"Auditor: {result.Status}{source} · {result.Explanation}";
            if (!string.IsNullOrWhiteSpace(result.ReferenceDocumentName))
            {
                ReferenceStatusText.Text = $"Referencia del párrafo: {result.ReferenceDocumentName} · {result.ReferenceLocator}";
            }
            else
            {
                ReferenceStatusText.Text = result.Status == "Compatible"
                    ? "El párrafo no presenta una contradicción detectada en los extractos recuperados."
                    : $"Por revisar: {result.Explanation}";
            }
        }
        catch (OperationCanceledException)
        {
            // Turning off the auditor cancels an in-flight request.
        }
        catch (Exception exception)
        {
            if (_auditorEnabled)
            {
                StatusText.Text = $"El auditor no pudo revisar este párrafo: {exception.Message}";
            }
        }
        finally
        {
            cancellation.Dispose();
            if (ReferenceEquals(_liveAuditCancellation, cancellation))
            {
                _liveAuditCancellation = null;
            }

            _liveAuditInProgress = false;
            if (_auditorEnabled && _liveAuditPending)
            {
                _liveAuditPending = false;
                _auditorDebounceTimer.Stop();
                _auditorDebounceTimer.Start();
            }
        }
    }

    private void DraftTextBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_auditorEnabled && !_isLoadingDraft && !_isApplyingAuditFormatting)
        {
            ScheduleLiveAudit();
        }
    }

    private void ScheduleLiveAudit()
    {
        if (!_auditorEnabled)
        {
            return;
        }

        _auditorDebounceTimer.Stop();
        _auditorDebounceTimer.Start();
    }

    private void StopAuditor()
    {
        _auditorEnabled = false;
        _auditorDebounceTimer.Stop();
        _liveAuditPending = false;
        _liveAuditCancellation?.Cancel();
        _auditorCorpus = null;
        ClearAuditFormatting();
        ReanalyzeContinuityButton.Content = "Encender auditor";
        StatusText.Text = "Auditor apagado.";
        if (_currentProject is not null)
        {
            ReferenceStatusText.Text = "Auditor apagado · los tomos siguen guardados en el libro.";
        }

        UpdateContinuityButtonState();
    }

    private void ApplyAuditFormatting(Paragraph paragraph, string status)
    {
        _isApplyingAuditFormatting = true;
        try
        {
            var range = new TextRange(paragraph.ContentStart, paragraph.ContentEnd);
            var color = status == "Compatible"
                ? Color.FromRgb(35, 118, 65)
                : Color.FromRgb(183, 48, 48);
            range.ApplyPropertyValue(TextElement.ForegroundProperty, new SolidColorBrush(color));
            range.ApplyPropertyValue(Inline.TextDecorationsProperty, TextDecorations.Underline);
        }
        finally
        {
            _isApplyingAuditFormatting = false;
        }
    }

    private void ClearAuditFormatting()
    {
        if (DraftTextBox.Document is null)
        {
            return;
        }

        _isApplyingAuditFormatting = true;
        try
        {
            var range = new TextRange(DraftTextBox.Document.ContentStart, DraftTextBox.Document.ContentEnd);
            range.ApplyPropertyValue(TextElement.ForegroundProperty, Brushes.Black);
            range.ApplyPropertyValue(Inline.TextDecorationsProperty, null);
        }
        finally
        {
            _isApplyingAuditFormatting = false;
        }
    }

    private void ClearAuditFormatting(Paragraph paragraph)
    {
        _isApplyingAuditFormatting = true;
        try
        {
            var range = new TextRange(paragraph.ContentStart, paragraph.ContentEnd);
            range.ApplyPropertyValue(TextElement.ForegroundProperty, Brushes.Black);
            range.ApplyPropertyValue(Inline.TextDecorationsProperty, null);
        }
        finally
        {
            _isApplyingAuditFormatting = false;
        }
    }

    private static string ReadParagraphText(Paragraph paragraph)
    {
        return new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text.TrimEnd('\r', '\n').Trim();
    }

    private string ReadDraftText()
    {
        var text = new TextRange(DraftTextBox.Document.ContentStart, DraftTextBox.Document.ContentEnd).Text;
        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            text = text[..^2];
        }
        else if (text.EndsWith('\n'))
        {
            text = text[..^1];
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private void SetDraftText(string text)
    {
        var document = new FlowDocument
        {
            PageWidth = 440,
            PageHeight = 728,
            ColumnWidth = 440,
            IsColumnWidthFlexible = false,
            PagePadding = new Thickness(0),
            FontFamily = new FontFamily("Georgia"),
            FontSize = 14.67,
            TextAlignment = TextAlignment.Justify
        };

        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            document.Blocks.Add(new Paragraph(new Run(line)) { Margin = new Thickness(0) });
        }

        if (document.Blocks.Count == 0)
        {
            document.Blocks.Add(new Paragraph());
        }

        DraftTextBox.Document = document;
    }

    private void ClearDraftText()
    {
        SetDraftText(string.Empty);
    }

    private async void ReanalyzeContinuityButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject is null || _isSaving)
        {
            return;
        }

        var project = _currentProject;
        var currentChapterId = _currentChapter?.Id;
        var currentDraft = ReadDraftText();
        FullBookReviewButton.IsEnabled = false;
        FullBookReviewButton.Content = "Analizando…";
        SaveProgress.Visibility = Visibility.Visible;

        try
        {
            await using var database = new EditorMaestroDbContext(_databaseOptions);
            var chapters = await database.Chapters
                .AsNoTracking()
                .Where(chapter => chapter.ProjectId == project.Id)
                .OrderBy(chapter => chapter.Position)
                .ToListAsync();

            if (currentChapterId is not null)
            {
                var currentChapter = chapters.FirstOrDefault(chapter => chapter.Id == currentChapterId);
                if (currentChapter is not null)
                {
                    currentChapter.DraftText = currentDraft;
                }
            }

            var referenceDocuments = await database.ReferenceDocuments
                .AsNoTracking()
                .Where(document => document.ProjectId == project.Id)
                .Include(document => document.Segments)
                .ToListAsync();

            if (referenceDocuments.Count == 0)
            {
                MessageBox.Show(this,
                    "Importa al menos un tomo antes de revisar la continuidad.",
                    "Faltan tomos de referencia", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (chapters.All(chapter => string.IsNullOrWhiteSpace(chapter.DraftText)))
            {
                MessageBox.Show(this,
                    "Escribe algo en un capítulo antes de iniciar el reanálisis.",
                    "El borrador está vacío", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            StatusText.Text = "Preparando los tomos y capítulos…";
            var progress = new Progress<string>(message => StatusText.Text = message);
            var result = await _continuityAnalyzer.AnalyzeAsync(
                chapters, referenceDocuments, progress);

            new ContinuityReviewWindow(project.Name, result) { Owner = this }.ShowDialog();
            StatusText.Text = result.Findings.Count == 0
                ? "Reanálisis completo · no surgieron alertas para revisar."
                : $"Reanálisis completo · {result.Findings.Count} hallazgo(s) para revisar.";
        }
        catch (Exception exception)
        {
            StatusText.Text = "No se pudo completar el reanálisis.";
            MessageBox.Show(this,
                $"No se pudo analizar el libro con la IA local.\n\n{exception.Message}",
                "Error en el reanálisis", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SaveProgress.Visibility = Visibility.Collapsed;
            FullBookReviewButton.Content = "Revisar libro completo";
            UpdateContinuityButtonState();
        }
    }

    private async Task LoadChaptersAsync(int projectId, int? chapterIdToSelect = null)
    {
        await using var database = new EditorMaestroDbContext(_databaseOptions);
        var chapters = await database.Chapters
            .AsNoTracking()
            .Where(chapter => chapter.ProjectId == projectId)
            .OrderBy(chapter => chapter.Position)
            .ToListAsync();

        ChaptersList.ItemsSource = chapters;
        PreviewBookButton.IsEnabled = chapters.Count > 0;
        if (chapters.Count == 0)
        {
            _currentChapter = null;
            ClearDraftText();
            DraftTextBox.IsEnabled = false;
            SaveButton.IsEnabled = false;
            UpdateContinuityButtonState();
            CurrentProjectName.Text = _currentProject?.Name ?? "";
            StatusText.Text = "Añade el primer capítulo a este libro.";
            return;
        }

        ChaptersList.SelectedItem = chapters.FirstOrDefault(chapter => chapter.Id == chapterIdToSelect)
            ?? chapters[0];
        UpdateContinuityButtonState();
    }

    private async void ChaptersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressChapterSelectionChange)
        {
            return;
        }

        if (_currentProject is null || ChaptersList.SelectedItem is not StoryChapter selectedChapter)
        {
            RenameChapterButton.IsEnabled = false;
            return;
        }

        RenameChapterButton.IsEnabled = true;

        try
        {
            await using var database = new EditorMaestroDbContext(_databaseOptions);
            _currentChapter = await database.Chapters
                .AsNoTracking()
                .SingleOrDefaultAsync(chapter => chapter.Id == selectedChapter.Id
                    && chapter.ProjectId == _currentProject.Id);

            if (_currentChapter is null)
            {
                return;
            }

            _isLoadingDraft = true;
            SetDraftText(_currentChapter.DraftText);
            _isLoadingDraft = false;
            DraftTextBox.IsEnabled = true;
            SaveButton.IsEnabled = true;
            CurrentProjectName.Text = $"{_currentProject.Name} · {_currentChapter.Title}";
            StatusText.Text = "Capítulo abierto.";
            if (_auditorEnabled)
            {
                ScheduleLiveAudit();
            }
        }
        catch (Exception exception)
        {
            _isLoadingDraft = false;
            ShowDatabaseError(exception);
        }
    }

    private async void CreateChapterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject is null)
        {
            return;
        }

        try
        {
            var title = ChapterTitleBox.Text.Trim();
            await using var database = new EditorMaestroDbContext(_databaseOptions);
            var position = await database.Chapters
                .Where(chapter => chapter.ProjectId == _currentProject.Id)
                .Select(chapter => (int?)chapter.Position)
                .MaxAsync() ?? 0;
            position++;

            var chapter = new StoryChapter
            {
                ProjectId = _currentProject.Id,
                Title = string.IsNullOrWhiteSpace(title) ? $"Capítulo {position}" : title,
                Position = position,
                DraftText = string.Empty,
                UpdatedAtUtc = DateTime.UtcNow
            };
            database.Chapters.Add(chapter);
            await database.SaveChangesAsync();
            ChapterTitleBox.Clear();
            await LoadChaptersAsync(_currentProject.Id, chapter.Id);
            StatusText.Text = "Capítulo creado.";
        }
        catch (Exception exception)
        {
            ShowDatabaseError(exception);
        }
    }

    private async void RenameChapterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject is null || _currentChapter is null)
        {
            return;
        }

        var dialog = new RenameChapterDialog(_currentChapter.Title) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var chapterId = _currentChapter.Id;
            await using (var database = new EditorMaestroDbContext(_databaseOptions))
            {
                var chapter = await database.Chapters
                    .SingleOrDefaultAsync(item => item.Id == chapterId
                        && item.ProjectId == _currentProject.Id);
                if (chapter is null)
                {
                    throw new InvalidOperationException("No se encontró el capítulo seleccionado.");
                }

                chapter.Title = dialog.NewTitle;
                chapter.UpdatedAtUtc = DateTime.UtcNow;
                await database.SaveChangesAsync();
            }

            var chapterItems = ChaptersList.Items.Cast<StoryChapter>().ToList();
            var selectedItem = chapterItems.Single(item => item.Id == chapterId);
            selectedItem.Title = dialog.NewTitle;

            _suppressChapterSelectionChange = true;
            try
            {
                ChaptersList.ItemsSource = null;
                ChaptersList.ItemsSource = chapterItems;
                ChaptersList.SelectedItem = selectedItem;
            }
            finally
            {
                _suppressChapterSelectionChange = false;
            }

            _currentChapter.Title = dialog.NewTitle;
            CurrentProjectName.Text = $"{_currentProject.Name} · {_currentChapter.Title}";
            StatusText.Text = "Nombre del capítulo actualizado.";
        }
        catch (Exception exception)
        {
            ShowDatabaseError(exception);
        }
    }

    private async void PreviewBookButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject is null)
        {
            return;
        }

        try
        {
            await using var database = new EditorMaestroDbContext(_databaseOptions);
            var chapters = await database.Chapters
                .AsNoTracking()
                .Where(chapter => chapter.ProjectId == _currentProject.Id)
                .OrderBy(chapter => chapter.Position)
                .ToListAsync();

            if (_currentChapter is not null)
            {
                var currentChapter = chapters.FirstOrDefault(chapter => chapter.Id == _currentChapter.Id);
                if (currentChapter is not null)
                {
                    currentChapter.DraftText = ReadDraftText();
                }
            }

            var preview = new BookPreviewWindow(_currentProject.Name, chapters) { Owner = this };
            preview.ShowDialog();
        }
        catch (Exception exception)
        {
            ShowDatabaseError(exception);
        }
    }

    private void ToggleReferencePaneButton_Click(object sender, RoutedEventArgs e)
    {
        _referencePaneVisible = !_referencePaneVisible;
        ReferencePane.Visibility = _referencePaneVisible ? Visibility.Visible : Visibility.Collapsed;
        ReferencePaneColumn.Width = _referencePaneVisible ? new GridLength(340) : new GridLength(0);
        ToggleReferencePaneButton.Content = _referencePaneVisible ? "Ocultar tomos" : "Mostrar tomos";
    }

    private async void ImportReferenceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Selecciona tomos de referencia",
            Filter = "Documentos PDF y Word (*.pdf;*.docx)|*.pdf;*.docx",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        if (_auditorEnabled)
        {
            StopAuditor();
        }

        ImportReferenceButton.IsEnabled = false;
        try
        {
            var storageRoot = GetReferenceStorageRoot();
            var projectFolder = Path.Combine(storageRoot, _currentProject.Id.ToString());
            Directory.CreateDirectory(projectFolder);
            var importedCount = 0;

            foreach (var sourcePath in dialog.FileNames)
            {
                ReferenceStatusText.Text = $"Leyendo {Path.GetFileName(sourcePath)}...";
                var extraction = await Task.Run(() => _referenceFileExtractor.Extract(sourcePath));
                var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
                var storedFileName = $"{Guid.NewGuid():N}{extension}";
                var storedPath = Path.Combine(projectFolder, storedFileName);
                await Task.Run(() => File.Copy(sourcePath, storedPath));

                try
                {
                    var referenceDocument = new ReferenceDocument
                    {
                        ProjectId = _currentProject.Id,
                        OriginalFileName = Path.GetFileName(sourcePath),
                        StoredRelativePath = Path.GetRelativePath(storageRoot, storedPath),
                        Format = extension.TrimStart('.').ToUpperInvariant(),
                        ImportedAtUtc = DateTime.UtcNow,
                        ExtractionWarning = extraction.Warning,
                        Segments = extraction.Segments
                            .Select(segment => new ReferenceTextSegment
                            {
                                Position = segment.Position,
                                Locator = segment.Locator,
                                Text = segment.Text
                            })
                            .ToList()
                    };

                    await using var database = new EditorMaestroDbContext(_databaseOptions);
                    database.ReferenceDocuments.Add(referenceDocument);
                    await database.SaveChangesAsync();
                    importedCount++;
                }
                catch
                {
                    File.Delete(storedPath);
                    throw;
                }
            }

            await LoadReferenceDocumentsAsync(_currentProject.Id);
            ReferenceStatusText.Text = $"Se importaron {importedCount} documento(s).";
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"No se pudo importar el documento.\n\n{exception.Message}",
                "Error al importar",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            ImportReferenceButton.IsEnabled = _currentProject is not null;
        }
    }

    private async Task LoadReferenceDocumentsAsync(int projectId, int? selectedDocumentId = null)
    {
        await using var database = new EditorMaestroDbContext(_databaseOptions);
        var documents = await database.ReferenceDocuments
            .AsNoTracking()
            .Where(document => document.ProjectId == projectId)
            .OrderByDescending(document => document.ImportedAtUtc)
            .ToListAsync();

        ReferenceDocumentsList.ItemsSource = documents;
        if (documents.Count == 0)
        {
            ReimportReferenceButton.IsEnabled = false;
            DeleteReferenceButton.IsEnabled = false;
            ReferencePreviewBox.Clear();
            ReferenceStatusText.Text = "Aún no hay tomos importados.";
            UpdateContinuityButtonState();
            return;
        }

        ReferenceDocumentsList.SelectedItem = documents.FirstOrDefault(document => document.Id == selectedDocumentId)
            ?? documents[0];
        UpdateContinuityButtonState();
    }

    private void UpdateContinuityButtonState()
    {
        var canAnalyze = _currentProject is not null
            && ChaptersList.Items.Count > 0
            && ReferenceDocumentsList.Items.Count > 0;
        ReanalyzeContinuityButton.IsEnabled = _auditorEnabled || canAnalyze;
        FullBookReviewButton.IsEnabled = canAnalyze && !_auditorEnabled;
    }

    private async void ReferenceDocumentsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceDocumentsList.SelectedItem is not ReferenceDocument selectedDocument)
        {
            ReimportReferenceButton.IsEnabled = false;
            DeleteReferenceButton.IsEnabled = false;
            ReferencePreviewBox.Clear();
            return;
        }

        ReimportReferenceButton.IsEnabled = _currentProject is not null;
        DeleteReferenceButton.IsEnabled = _currentProject is not null;

        try
        {
            await using var database = new EditorMaestroDbContext(_databaseOptions);
            var document = await database.ReferenceDocuments
                .AsNoTracking()
                .Include(item => item.Segments)
                .SingleOrDefaultAsync(item => item.Id == selectedDocument.Id);

            if (document is null)
            {
                return;
            }

            var segments = document.Segments.OrderBy(segment => segment.Position).ToList();
            ReferencePreviewBox.Text = string.Join(
                $"{Environment.NewLine}{Environment.NewLine}",
                segments.Take(30).Select(segment => $"[{segment.Locator}]{Environment.NewLine}{segment.Text}"));

            var extractedCount = segments.Count(segment => !string.IsNullOrWhiteSpace(segment.Text));
            ReferenceStatusText.Text = document.ExtractionWarning
                ?? $"Texto extraído: {extractedCount} fragmento(s). Se muestra un máximo de 30 para la vista previa.";
        }
        catch (Exception exception)
        {
            ShowDatabaseError(exception);
        }
    }

    private async void ReimportReferenceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject is null || ReferenceDocumentsList.SelectedItem is not ReferenceDocument selectedDocument)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = $"Selecciona la versión actual de {selectedDocument.OriginalFileName}",
            Filter = "Documentos PDF y Word (*.pdf;*.docx)|*.pdf;*.docx",
            Multiselect = false,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        if (_auditorEnabled)
        {
            StopAuditor();
        }

        ReimportReferenceButton.IsEnabled = false;
        var newStoredPath = string.Empty;
        var databaseUpdated = false;
        try
        {
            ReferenceStatusText.Text = $"Actualizando {Path.GetFileName(dialog.FileName)}...";
            var extraction = await Task.Run(() => _referenceFileExtractor.Extract(dialog.FileName));
            var storageRoot = GetReferenceStorageRoot();
            var projectFolder = Path.Combine(storageRoot, _currentProject.Id.ToString());
            Directory.CreateDirectory(projectFolder);
            var extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();
            newStoredPath = Path.Combine(projectFolder, $"{Guid.NewGuid():N}{extension}");
            await Task.Run(() => File.Copy(dialog.FileName, newStoredPath));

            string? oldStoredPath = null;
            await using (var database = new EditorMaestroDbContext(_databaseOptions))
            {
                var document = await database.ReferenceDocuments
                    .Include(item => item.Segments)
                    .SingleOrDefaultAsync(item => item.Id == selectedDocument.Id
                        && item.ProjectId == _currentProject.Id);

                if (document is null)
                {
                    throw new InvalidOperationException("El tomo seleccionado ya no existe en este proyecto.");
                }

                oldStoredPath = Path.Combine(storageRoot, document.StoredRelativePath);
                database.ReferenceTextSegments.RemoveRange(document.Segments);
                document.OriginalFileName = Path.GetFileName(dialog.FileName);
                document.StoredRelativePath = Path.GetRelativePath(storageRoot, newStoredPath);
                document.Format = extension.TrimStart('.').ToUpperInvariant();
                document.ImportedAtUtc = DateTime.UtcNow;
                document.ExtractionWarning = extraction.Warning;
                document.Segments = extraction.Segments.Select(segment => new ReferenceTextSegment
                {
                    Position = segment.Position,
                    Locator = segment.Locator,
                    Text = segment.Text
                }).ToList();

                await database.SaveChangesAsync();
                databaseUpdated = true;
            }

            if (!string.IsNullOrWhiteSpace(oldStoredPath) && File.Exists(oldStoredPath)
                && !string.Equals(Path.GetFullPath(oldStoredPath), Path.GetFullPath(newStoredPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(oldStoredPath);
            }

            await LoadReferenceDocumentsAsync(_currentProject.Id, selectedDocument.Id);
            ReferenceStatusText.Text = extraction.Warning ?? "Tomo reimportado y actualizado correctamente.";
        }
        catch (Exception exception)
        {
            if (!databaseUpdated && !string.IsNullOrWhiteSpace(newStoredPath) && File.Exists(newStoredPath))
            {
                File.Delete(newStoredPath);
            }

            MessageBox.Show(
                $"No se pudo reimportar el tomo.\n\n{exception.Message}",
                "Error al reimportar",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            ReferenceStatusText.Text = "No se pudo actualizar el tomo.";
        }
        finally
        {
            ReimportReferenceButton.IsEnabled = ReferenceDocumentsList.SelectedItem is ReferenceDocument
                && _currentProject is not null;
        }
    }

    private async void DeleteReferenceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject is null || ReferenceDocumentsList.SelectedItem is not ReferenceDocument selectedDocument)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            $"¿Eliminar “{selectedDocument.OriginalFileName}” de este proyecto?\n\n"
            + "Se quitarán el tomo importado y su texto extraído de la aplicación. "
            + "El archivo original de tu computadora no se eliminará.",
            "Confirmar eliminación del tomo",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        if (_auditorEnabled)
        {
            StopAuditor();
        }

        DeleteReferenceButton.IsEnabled = false;
        ReimportReferenceButton.IsEnabled = false;
        var storageRoot = GetReferenceStorageRoot();
        string? managedFilePath = null;
        try
        {
            await using (var database = new EditorMaestroDbContext(_databaseOptions))
            {
                var document = await database.ReferenceDocuments
                    .SingleOrDefaultAsync(item => item.Id == selectedDocument.Id
                        && item.ProjectId == _currentProject.Id);

                if (document is null)
                {
                    throw new InvalidOperationException("El tomo ya no existe en este proyecto.");
                }

                managedFilePath = GetManagedReferenceFilePath(storageRoot, document.StoredRelativePath);
                database.ReferenceDocuments.Remove(document);
                await database.SaveChangesAsync();
            }

            if (managedFilePath is not null && File.Exists(managedFilePath))
            {
                try
                {
                    File.Delete(managedFilePath);
                }
                catch (IOException)
                {
                    // The database entry is already removed; leaving an orphaned managed copy is safer than restoring it.
                }
                catch (UnauthorizedAccessException)
                {
                    // The database entry is already removed; leaving an orphaned managed copy is safer than restoring it.
                }
            }

            await LoadReferenceDocumentsAsync(_currentProject.Id);
            ReferenceStatusText.Text = $"Se eliminó “{selectedDocument.OriginalFileName}” del proyecto.";
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"No se pudo eliminar el tomo.\n\n{exception.Message}",
                "Error al eliminar",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            DeleteReferenceButton.IsEnabled = ReferenceDocumentsList.SelectedItem is ReferenceDocument;
            ReimportReferenceButton.IsEnabled = ReferenceDocumentsList.SelectedItem is ReferenceDocument;
        }
    }

    private static string? GetManagedReferenceFilePath(string storageRoot, string storedRelativePath)
    {
        var normalizedRoot = Path.GetFullPath(storageRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(normalizedRoot, storedRelativePath));

        return candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
            ? candidate
            : null;
    }

    private static string GetReferenceStorageRoot()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Editor Maestro",
            "Biblioteca");
    }

    private static void ShowDatabaseError(Exception exception)
    {
        MessageBox.Show(
            $"No se pudo completar la operación.\n\n{exception.Message}",
            "Error de base de datos",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }
}
