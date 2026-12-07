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
    private readonly ReferenceFileExtractor _referenceFileExtractor = new();
    private StoryProject? _currentProject;
    private StoryChapter? _currentChapter;
    private bool _isLoadingDraft;
    private bool _suppressProjectSelectionChange;
    private bool _suppressChapterSelectionChange;
    private bool _isSaving;
    private bool _referencePaneVisible = true;

    public MainWindow(DbContextOptions<EditorMaestroDbContext> databaseOptions, OllamaLocalAiClient localAiClient)
    {
        InitializeComponent();
        _databaseOptions = databaseOptions;
        _localAiClient = localAiClient;
        Closed += (_, _) => _localAiClient.Dispose();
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
            DraftTextBox.Clear();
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
            DraftTextBox.Clear();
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

            chapter.DraftText = DraftTextBox.Text;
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
        if (!_isLoadingDraft && !_isSaving && _currentChapter is not null)
        {
            StatusText.Text = "Cambios sin guardar.";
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
            DraftTextBox.Clear();
            DraftTextBox.IsEnabled = false;
            SaveButton.IsEnabled = false;
            CurrentProjectName.Text = _currentProject?.Name ?? "";
            StatusText.Text = "Añade el primer capítulo a este libro.";
            return;
        }

        ChaptersList.SelectedItem = chapters.FirstOrDefault(chapter => chapter.Id == chapterIdToSelect)
            ?? chapters[0];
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
            DraftTextBox.Text = _currentChapter.DraftText;
            _isLoadingDraft = false;
            DraftTextBox.IsEnabled = true;
            SaveButton.IsEnabled = true;
            CurrentProjectName.Text = $"{_currentProject.Name} · {_currentChapter.Title}";
            StatusText.Text = "Capítulo abierto.";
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
                    currentChapter.DraftText = DraftTextBox.Text;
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
            return;
        }

        ReferenceDocumentsList.SelectedItem = documents.FirstOrDefault(document => document.Id == selectedDocumentId)
            ?? documents[0];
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
