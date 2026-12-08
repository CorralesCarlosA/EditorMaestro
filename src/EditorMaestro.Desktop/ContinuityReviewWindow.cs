using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EditorMaestro.Infrastructure;

namespace EditorMaestro.Desktop;

internal sealed class ContinuityReviewWindow : Window
{
    public ContinuityReviewWindow(string bookName, ContinuityAnalysisResult result)
    {
        Title = $"Revisión narrativa · {bookName}";
        Width = 820;
        Height = 720;
        MinWidth = 620;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(18) };
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };

        var closeButton = new Button
        {
            Content = "Cerrar revisión",
            Padding = new Thickness(14, 8, 14, 8),
            IsCancel = true
        };
        footer.Children.Add(closeButton);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        DockPanel.SetDock(content, Dock.Top);
        var heading = new TextBlock
        {
            Text = $"Reanálisis de “{bookName}”",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold
        };
        content.Children.Add(heading);
        var summary = new TextBlock
        {
            Text = $"Se revisaron {result.ParagraphsReviewed} párrafos en {result.ChunksReviewed} bloques. "
                + "Los resultados son sugerencias para comprobar; la IA no modificó el borrador ni los tomos.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.DimGray,
            Margin = new Thickness(0, 6, 0, 16)
        };
        Grid.SetRow(summary, 1);
        content.Children.Add(summary);

        if (result.Findings.Count == 0)
        {
            var cleanResult = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(235, 246, 238)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(169, 214, 180)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Text = "No se encontraron posibles problemas en esta revisión. Esto no garantiza que no exista alguno; puedes volver a analizar después de editar.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromRgb(35, 106, 55))
                }
            };
            Grid.SetRow(cleanResult, 2);
            Grid.SetRowSpan(cleanResult, 2);
            content.Children.Add(cleanResult);
        }
        else
        {
            var count = new TextBlock
            {
                Text = $"Hallazgos para revisar: {result.Findings.Count}",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(count, 2);
            content.Children.Add(count);

            var findingsPanel = new StackPanel();
            foreach (var finding in result.Findings)
            {
                findingsPanel.Children.Add(CreateFindingCard(finding));
            }

            var findingsScrollViewer = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = findingsPanel
            };
            Grid.SetRow(findingsScrollViewer, 3);
            content.Children.Add(findingsScrollViewer);
        }

        root.Children.Add(content);
        Content = root;
    }

    private static Border CreateFindingCard(ContinuityFinding finding)
    {
        var needsPlanReview = finding.Category is "Continuidad cronológica" or "Desviación del plan";
        var accent = needsPlanReview
            ? Color.FromRgb(179, 105, 26)
            : Color.FromRgb(183, 48, 48);
        var card = new StackPanel();
        card.Children.Add(new TextBlock
        {
            Text = $"{finding.Category} · prioridad {finding.Severity} · {finding.ChapterTitle}, párrafo {finding.ParagraphNumber}",
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(accent),
            TextWrapping = TextWrapping.Wrap
        });
        card.Children.Add(new TextBlock
        {
            Text = $"Borrador: “{finding.DraftExcerpt}”",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(163, 40, 40)),
            Margin = new Thickness(0, 8, 0, 0)
        });
        card.Children.Add(new TextBlock
        {
            Text = finding.Explanation,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });

        if (!string.IsNullOrWhiteSpace(finding.ReferenceDocumentName))
        {
            card.Children.Add(new TextBlock
            {
                Text = $"{(finding.ReferenceDocumentType == "ChapterPlan" ? "Plan del capítulo" : "Tomo de canon")}: {finding.ReferenceDocumentName} · {finding.ReferenceLocator}",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(35, 118, 65)),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 0)
            });
        }

        if (!string.IsNullOrWhiteSpace(finding.EvidenceExcerpt))
        {
            card.Children.Add(new TextBlock
            {
                Text = $"Extracto de la fuente: “{finding.EvidenceExcerpt}”",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(35, 118, 65)),
                Margin = new Thickness(0, 4, 0, 0)
            });
        }

        if (!string.IsNullOrWhiteSpace(finding.Suggestion))
        {
            card.Children.Add(new TextBlock
            {
                Text = $"Sugerencia: {finding.Suggestion}",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 8, 0, 0)
            });
        }

        return new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(220, 223, 228)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = card
        };
    }
}
