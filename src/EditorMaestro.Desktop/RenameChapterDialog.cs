using System.Windows;
using System.Windows.Controls;

namespace EditorMaestro.Desktop;

internal sealed class RenameChapterDialog : Window
{
    private readonly TextBox _titleBox;

    public string NewTitle => _titleBox.Text.Trim();

    public RenameChapterDialog(string currentTitle)
    {
        Title = "Renombrar capítulo";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        _titleBox = new TextBox { Text = currentTitle, Padding = new Thickness(8) };
        var saveButton = new Button
        {
            Content = "Guardar nombre",
            Padding = new Thickness(12, 7, 12, 7),
            IsDefault = true,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var cancelButton = new Button
        {
            Content = "Cancelar",
            Padding = new Thickness(12, 7, 12, 7),
            IsCancel = true
        };

        saveButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(NewTitle))
            {
                MessageBox.Show(this, "Escribe un nombre para el capítulo.", "Falta el nombre",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                _titleBox.Focus();
                return;
            }

            DialogResult = true;
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        buttons.Children.Add(saveButton);
        buttons.Children.Add(cancelButton);

        var content = new StackPanel { Margin = new Thickness(18) };
        content.Children.Add(new TextBlock { Text = "Nombre del capítulo", Margin = new Thickness(0, 0, 0, 8) });
        content.Children.Add(_titleBox);
        content.Children.Add(buttons);
        Content = content;

        Loaded += (_, _) =>
        {
            _titleBox.Focus();
            _titleBox.SelectAll();
        };
    }
}
