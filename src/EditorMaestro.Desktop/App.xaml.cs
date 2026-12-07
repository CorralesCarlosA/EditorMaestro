using System.Configuration;
using System.Data;
using System.Windows;
using System.IO;
using System.Text.Json;
using EditorMaestro.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace EditorMaestro.Desktop;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var settingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            using var settings = JsonDocument.Parse(File.ReadAllText(settingsPath));
            var connectionString = settings.RootElement.GetProperty("ConnectionStrings")
                .GetProperty("EditorMaestro").GetString();
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException("Falta la conexión a la base de datos.");

            var options = new DbContextOptionsBuilder<EditorMaestroDbContext>()
                .UseSqlServer(connectionString).Options;
            var localAiSettings = settings.RootElement.GetProperty("LocalAi");
            var localAiClient = new OllamaLocalAiClient(
                localAiSettings.GetProperty("RootPath").GetString()!,
                localAiSettings.GetProperty("Model").GetString()!,
                localAiSettings.GetProperty("BaseAddress").GetString()!,
                localAiSettings.GetProperty("ContextSize").GetInt32());
            await using (var database = new EditorMaestroDbContext(options))
                await DatabaseInitializer.InitializeAsync(database);
            new MainWindow(options, localAiClient).Show();
        }
        catch (Exception exception)
        {
            MessageBox.Show($"No se pudo iniciar Editor Maestro.\n\n{exception.Message}",
                "Error al iniciar", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }
}

