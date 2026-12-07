using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EditorMaestro.Infrastructure;

/// <summary>Starts and talks to the locally installed Ollama model.</summary>
public sealed class OllamaLocalAiClient : IDisposable
{
    private readonly string _rootPath;
    private readonly string _model;
    private readonly string _baseAddress;
    private readonly int _contextSize;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _startupLock = new(1, 1);
    private Process? _serverProcess;
    private bool _disposed;

    public OllamaLocalAiClient(string rootPath, string model, string baseAddress, int contextSize)
    {
        _rootPath = Path.GetFullPath(rootPath);
        _model = model;
        _baseAddress = baseAddress.TrimEnd('/');
        _contextSize = contextSize;
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(_baseAddress + "/"),
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    public async Task<string> ChatAsync(string prompt, CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken);

        var request = new OllamaChatRequest(
            _model,
            new[] { new OllamaChatMessage("user", prompt) },
            Stream: false,
            Options: new OllamaRequestOptions(Temperature: 0.1, NumContext: _contextSize, NumPredict: 700));

        using var response = await _httpClient.PostAsJsonAsync("api/chat", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<OllamaChatResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Ollama respondió con un formato vacío.");

        return result.Message?.Content?.Trim()
            ?? throw new InvalidOperationException("Ollama no devolvió texto en la respuesta.");
    }

    public async Task EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        await _startupLock.WaitAsync(cancellationToken);
        try
        {
            if (!await IsServerAvailableAsync(cancellationToken))
            {
                StartServer();

                var deadline = DateTime.UtcNow.AddSeconds(45);
                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_serverProcess?.HasExited == true)
                    {
                        throw new InvalidOperationException("Ollama se cerró al intentar iniciar el motor local.");
                    }

                    if (await IsServerAvailableAsync(cancellationToken))
                    {
                        break;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
            }

            if (!await IsServerAvailableAsync(cancellationToken))
            {
                throw new InvalidOperationException("Ollama no respondió en la dirección local configurada.");
            }

            if (!await IsModelAvailableAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    $"Ollama está activo, pero no encuentra el modelo {_model} en la carpeta local configurada.");
            }
        }
        finally
        {
            _startupLock.Release();
        }
    }

    private async Task<bool> IsServerAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync("api/tags", cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> IsModelAvailableAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync("api/tags", cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken);

        return document.RootElement.TryGetProperty("models", out var models)
            && models.EnumerateArray().Any(model =>
                model.TryGetProperty("name", out var name)
                && string.Equals(name.GetString(), _model, StringComparison.OrdinalIgnoreCase));
    }

    private void StartServer()
    {
        var executablePath = Path.Combine(_rootPath, "runtime", "ollama.exe");
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException(
                $"No se encuentra Ollama en la ubicación local configurada: {executablePath}", executablePath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = "serve",
            WorkingDirectory = Path.GetDirectoryName(executablePath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        var userProfile = _rootPath;
        var drive = Path.GetPathRoot(userProfile)!.TrimEnd(Path.DirectorySeparatorChar);
        var homePath = userProfile[drive.Length..];
        startInfo.Environment["USERPROFILE"] = userProfile;
        startInfo.Environment["HOMEDRIVE"] = drive;
        startInfo.Environment["HOMEPATH"] = homePath;
        startInfo.Environment["OLLAMA_MODELS"] = Path.Combine(_rootPath, "models");
        startInfo.Environment["OLLAMA_NO_CLOUD"] = "1";

        _serverProcess = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Windows no pudo iniciar Ollama.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _httpClient.Dispose();
        _startupLock.Dispose();
        if (_serverProcess is { HasExited: false })
        {
            try
            {
                _serverProcess.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The server already exited.
            }
        }

        _serverProcess?.Dispose();
        _disposed = true;
    }

    private sealed record OllamaChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<OllamaChatMessage> Messages,
        [property: JsonPropertyName("stream")] bool Stream,
        [property: JsonPropertyName("options")] OllamaRequestOptions Options);

    private sealed record OllamaChatMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed record OllamaRequestOptions(
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("num_ctx")] int NumContext,
        [property: JsonPropertyName("num_predict")] int NumPredict);

    private sealed record OllamaChatResponse(
        [property: JsonPropertyName("message")] OllamaChatMessageResponse? Message);

    private sealed record OllamaChatMessageResponse(
        [property: JsonPropertyName("content")] string? Content);
}
