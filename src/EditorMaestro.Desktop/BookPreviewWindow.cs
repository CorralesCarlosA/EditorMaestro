using System.Printing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using EditorMaestro.Core;
using Microsoft.Win32;
using WParagraph = System.Windows.Documents.Paragraph;
using WRun = System.Windows.Documents.Run;
using WTextAlignment = System.Windows.TextAlignment;
using WFontFamily = System.Windows.Media.FontFamily;
using OParagraph = DocumentFormat.OpenXml.Wordprocessing.Paragraph;
using ORun = DocumentFormat.OpenXml.Wordprocessing.Run;
using OText = DocumentFormat.OpenXml.Wordprocessing.Text;
using OBold = DocumentFormat.OpenXml.Wordprocessing.Bold;

namespace EditorMaestro.Desktop;

internal sealed class BookPreviewWindow : Window
{
    private readonly string _bookName;
    private readonly IReadOnlyList<StoryChapter> _chapters;
    private readonly FlowDocument _document;

    public BookPreviewWindow(string bookName, IReadOnlyList<StoryChapter> chapters)
    {
        _bookName = bookName;
        _chapters = chapters;
        Title = $"Vista previa · {bookName}";
        Width = 900;
        Height = 740;
        MinWidth = 700;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _document = BuildPreviewDocument(bookName, chapters);
        var reader = new FlowDocumentReader
        {
            Document = _document,
            ViewingMode = FlowDocumentReaderViewingMode.Page,
            IsFindEnabled = true,
            IsPrintEnabled = false,
            Margin = new Thickness(10)
        };

        var exportDocxButton = new Button
        {
            Content = "Exportar a DOCX",
            Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 0, 8, 0)
        };
        exportDocxButton.Click += ExportDocx_Click;

        var exportPdfButton = new Button
        {
            Content = "Exportar a PDF",
            Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 0, 8, 0)
        };
        exportPdfButton.Click += ExportPdf_Click;

        var closeButton = new Button
        {
            Content = "Cerrar",
            Padding = new Thickness(12, 7, 12, 7),
            IsCancel = true
        };

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(10)
        };
        buttonPanel.Children.Add(exportDocxButton);
        buttonPanel.Children.Add(exportPdfButton);
        buttonPanel.Children.Add(closeButton);

        var layout = new DockPanel();
        DockPanel.SetDock(buttonPanel, Dock.Bottom);
        layout.Children.Add(buttonPanel);
        layout.Children.Add(reader);
        Content = layout;
    }

    private static FlowDocument BuildPreviewDocument(string bookName, IReadOnlyList<StoryChapter> chapters)
    {
        var document = new FlowDocument
        {
            PageWidth = 576,
            PageHeight = 864,
            PagePadding = new Thickness(68),
            ColumnWidth = 440,
            IsColumnWidthFlexible = false,
            FontFamily = new WFontFamily("Georgia"),
            FontSize = 14.67,
            TextAlignment = WTextAlignment.Justify
        };

        document.Blocks.Add(new WParagraph(new WRun(bookName))
        {
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            TextAlignment = WTextAlignment.Center,
            Margin = new Thickness(0, 230, 0, 300)
        });

        foreach (var chapter in chapters)
        {
            document.Blocks.Add(new WParagraph(new WRun(chapter.Title))
            {
                BreakPageBefore = true,
                FontSize = 22,
                FontWeight = FontWeights.Bold,
                TextAlignment = WTextAlignment.Center,
                KeepWithNext = true,
                Margin = new Thickness(0, 28, 0, 24)
            });

            var lines = chapter.DraftText.Replace("\r\n", "\n").Split('\n');
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                document.Blocks.Add(new WParagraph(new WRun(line))
                {
                    TextAlignment = WTextAlignment.Justify,
                    TextIndent = 24,
                    LineHeight = 19.3,
                    Margin = new Thickness(0, 0, 0, 7)
                });
            }
        }

        return document;
    }

    private void ExportDocx_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Exportar libro como Word",
            FileName = $"{MakeSafeFileName(_bookName)}.docx",
            Filter = "Documento de Word (*.docx)|*.docx",
            DefaultExt = ".docx",
            AddExtension = true,
            OverwritePrompt = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            using var wordDocument = WordprocessingDocument.Create(
                dialog.FileName, WordprocessingDocumentType.Document);
            var mainPart = wordDocument.AddMainDocumentPart();
            var body = new Body();

            body.Append(CreateWordParagraph(_bookName, isTitle: true));
            for (var chapterIndex = 0; chapterIndex < _chapters.Count; chapterIndex++)
            {
                var chapter = _chapters[chapterIndex];
                body.Append(CreateWordParagraph(chapter.Title, isHeading: true, breakPageBefore: true));
                foreach (var line in chapter.DraftText.Replace("\r\n", "\n").Split('\n'))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        body.Append(CreateWordParagraph(line));
                    }
                }
            }

            var sectionProperties = new SectionProperties(
                new PageSize { Width = 8640, Height = 12960 },
                new PageMargin { Top = 1080, Right = 1080, Bottom = 1080, Left = 1080 });
            body.Append(sectionProperties);
            mainPart.Document = new Document(body);
            mainPart.Document.Save();
            MessageBox.Show(this, "El libro se exportó a DOCX.", "Exportación completa",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"No se pudo crear el DOCX.\n\n{exception.Message}",
                "Error al exportar", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportPdf_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var printServer = new LocalPrintServer();
            var pdfPrinter = printServer.GetPrintQueues()
                .FirstOrDefault(queue => string.Equals(queue.Name, "Microsoft Print to PDF", StringComparison.OrdinalIgnoreCase));

            if (pdfPrinter is null)
            {
                MessageBox.Show(this,
                    "No se encontró “Microsoft Print to PDF”. Actívalo en las características de Windows y vuelve a intentarlo.",
                    "Impresora PDF no disponible", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var printDialog = new PrintDialog { PrintQueue = pdfPrinter };
            if (printDialog.ShowDialog() == true)
            {
                printDialog.PrintDocument(
                    ((IDocumentPaginatorSource)_document).DocumentPaginator,
                    $"{_bookName} - Editor Maestro");
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"No se pudo exportar a PDF.\n\n{exception.Message}",
                "Error al exportar", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static OParagraph CreateWordParagraph(
        string text,
        bool isTitle = false,
        bool isHeading = false,
        bool breakPageBefore = false)
    {
        var runProperties = new RunProperties(new RunFonts { Ascii = "Georgia", HighAnsi = "Georgia" });
        if (isTitle || isHeading)
        {
            runProperties.Append(new OBold());
            runProperties.Append(new FontSize { Val = isTitle ? "56" : "36" });
        }
        else
        {
            runProperties.Append(new FontSize { Val = "24" });
        }

        var run = new ORun(runProperties, new OText(text) { Space = SpaceProcessingModeValues.Preserve });
        var properties = new ParagraphProperties();
        if (isTitle)
        {
            properties.Append(new Justification { Val = JustificationValues.Center });
            properties.Append(new SpacingBetweenLines { Before = "3600", After = "2400" });
        }
        else if (isHeading)
        {
            properties.Append(new Justification { Val = JustificationValues.Center });
            properties.Append(new KeepNext());
            properties.Append(new SpacingBetweenLines { Before = "480", After = "360" });
        }
        else
        {
            properties.Append(new Justification { Val = JustificationValues.Both });
            properties.Append(new Indentation { FirstLine = "360" });
            properties.Append(new SpacingBetweenLines
            {
                After = "140",
                Line = "312",
                LineRule = LineSpacingRuleValues.Auto
            });
        }
        if (breakPageBefore)
        {
            properties.Append(new PageBreakBefore());
        }

        return new OParagraph(properties, run);
    }

    private static string MakeSafeFileName(string name)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var safeName = new string(name.Select(character => invalidCharacters.Contains(character) ? '_' : character).ToArray());
        return string.IsNullOrWhiteSpace(safeName) ? "Libro" : safeName;
    }
}
