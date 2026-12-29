using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SmartClipVault.Services;

public sealed class LocalAiService : IDisposable
{
    public const string DefaultOllamaUrl = "http://127.0.0.1:11434";
    public const string OllamaDownloadUrl = "https://github.com/ollama/ollama/releases/latest/download/ollama-windows-amd64.zip";

    private const long MaxZipEntryBytes = 1500L * 1024 * 1024; // 1.5 GB guard
    private const long MaxTotalZipBytes = 2L * 1024 * 1024 * 1024; // 2 GB total extracted guard

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _baseDir;
    private readonly string _ollamaDir;
    private readonly string _modelsDir;
    private readonly string _baseUrl;
    private Process? _managedServerProcess;
    private int _disposed;

    public string BaseDirectory => _baseDir;
    public string OllamaExePath => Path.Combine(_ollamaDir, "ollama.exe");
    public string ModelsDirectory => _modelsDir;

    public LocalAiService(string? baseDirectory = null, HttpClient? httpClient = null, string? baseUrl = null)
    {
        _baseDir = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SmartClipVault",
                "local-ai")
            : baseDirectory;

        _ollamaDir = Path.Combine(_baseDir, "ollama");
        _modelsDir = Path.Combine(_baseDir, "models");
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? DefaultOllamaUrl : baseUrl.TrimEnd('/');
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public bool IsLocalBinaryInstalled() => File.Exists(OllamaExePath);

    public async Task<bool> IsServerReachableAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            using var res = await _http.GetAsync($"{_baseUrl}/api/tags", timeoutCts.Token).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> IsModelAvailableAsync(string modelName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            return false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            using var res = await _http.GetAsync($"{_baseUrl}/api/tags", timeoutCts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                return false;

            var json = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var m in models.EnumerateArray())
            {
                if (m.TryGetProperty("name", out var nameProp))
                {
                    var name = nameProp.GetString();
                    if (!string.IsNullOrEmpty(name) &&
                        (string.Equals(name, modelName, StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith(modelName + ":", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public async Task DownloadAndExtractOllamaAsync(IProgress<(string Status, double? Percent)>? progress = null, CancellationToken ct = default)
    {
        if (IsLocalBinaryInstalled())
            return;

        Directory.CreateDirectory(_baseDir);
        Directory.CreateDirectory(_ollamaDir);
        Directory.CreateDirectory(_modelsDir);

        var tempZip = Path.Combine(_baseDir, $"ollama-dl-{Guid.NewGuid():N}.zip");
        try
        {
            progress?.Report(("Downloading Ollama runtime…", 0));
            using (var response = await _http.GetAsync(OllamaDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (!string.Equals(response.RequestMessage?.RequestUri?.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Refused non-HTTPS download redirect for Ollama runtime.");
                var totalBytes = response.Content.Headers.ContentLength;
                await using var contentStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await contentStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    readTotal += read;
                    if (totalBytes is > 0)
                        progress?.Report(($"Downloading Ollama ({readTotal / (1024.0 * 1024.0):F1} / {totalBytes.Value / (1024.0 * 1024.0):F1} MB)…", (double)readTotal / totalBytes.Value * 100.0));
                    else
                        progress?.Report(($"Downloading Ollama ({readTotal / (1024.0 * 1024.0):F1} MB)…", null));
                }
            }

            progress?.Report(("Extracting Ollama…", null));
            try
            {
                ExtractZipSafely(tempZip, _ollamaDir, ct);
            }
            catch
            {
                try { if (Directory.Exists(_ollamaDir)) Directory.Delete(_ollamaDir, recursive: true); } catch { }
                throw;
            }

            if (!IsLocalBinaryInstalled())
                throw new FileNotFoundException("ollama.exe was not found in downloaded archive.", OllamaExePath);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    public static void ExtractZipSafely(string zipPath, string destinationDir, CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationDir);
        var fullDestDir = Path.GetFullPath(destinationDir);
        if (!fullDestDir.EndsWith(Path.DirectorySeparatorChar))
            fullDestDir += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        long totalExtracted = 0;
        var buffer = new byte[81920];
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            if (entry.Length > MaxZipEntryBytes)
                throw new InvalidDataException($"Zip entry '{entry.FullName}' exceeds size limit.");

            var targetPath = Path.GetFullPath(Path.Combine(fullDestDir, entry.FullName));
            if (!targetPath.StartsWith(fullDestDir, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsafe zip entry path: {entry.FullName}");

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            using var entryStream = entry.Open();
            using var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
            long entryBytes = 0;
            int read;
            while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                entryBytes += read;
                totalExtracted += read;
                if (entryBytes > MaxZipEntryBytes || totalExtracted > MaxTotalZipBytes)
                    throw new InvalidDataException($"Zip archive exceeds extracted size limit at '{entry.FullName}'.");
                outStream.Write(buffer, 0, read);
            }
        }
    }

    public async Task EnsureServerRunningAsync(IProgress<(string Status, double? Percent)>? progress = null, CancellationToken ct = default)
    {
        if (await IsServerReachableAsync(ct).ConfigureAwait(false))
            return;

        if (!IsLocalBinaryInstalled())
            throw new InvalidOperationException("Ollama binary is not installed.");

        Directory.CreateDirectory(_modelsDir);
        progress?.Report(("Starting local Ollama server…", null));

        var psi = new ProcessStartInfo
        {
            FileName = OllamaExePath,
            Arguments = "serve",
            WorkingDirectory = _ollamaDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        psi.Environment["OLLAMA_MODELS"] = _modelsDir;
        psi.Environment["OLLAMA_HOST"] = "127.0.0.1:11434";

        _managedServerProcess = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start local Ollama server.");

        for (int i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (_managedServerProcess.HasExited)
                throw new InvalidOperationException($"Local Ollama server exited unexpectedly (code {_managedServerProcess.ExitCode}).");
            if (await IsServerReachableAsync(ct).ConfigureAwait(false))
                return;
            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        throw new TimeoutException("Timed out waiting for local Ollama server to respond.");
    }

    public async Task PullModelAsync(string modelName, IProgress<(string Status, double? Percent)>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        progress?.Report(($"Pulling model '{modelName}'…", 0));

        var payload = JsonSerializer.Serialize(new { name = modelName, stream = true });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/pull")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();

        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("error", out var errProp))
                    throw new InvalidOperationException(errProp.GetString() ?? "Model pull failed.");

                var status = doc.RootElement.TryGetProperty("status", out var stProp) ? stProp.GetString() ?? "Pulling…" : "Pulling…";
                double? pct = null;
                if (doc.RootElement.TryGetProperty("total", out var totProp) &&
                    doc.RootElement.TryGetProperty("completed", out var compProp) &&
                    totProp.TryGetInt64(out var total) && total > 0 &&
                    compProp.TryGetInt64(out var completed))
                {
                    pct = (double)completed / total * 100.0;
                }
                progress?.Report(($"{status}", pct));
            }
            catch (JsonException)
            {
            }
        }
    }

    public async IAsyncEnumerable<string> GenerateStreamAsync(
        string modelName,
        string prompt,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { model = modelName, prompt, stream = true });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/generate")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();

        await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string? chunk = null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("response", out var respProp))
                    chunk = respProp.GetString();
            }
            catch (JsonException)
            {
            }

            if (!string.IsNullOrEmpty(chunk))
                yield return chunk;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        StopManagedServer();
        if (_ownsHttpClient)
            _http.Dispose();
    }

    public long GetDiskUsageBytes()
    {
        if (!Directory.Exists(_baseDir))
            return 0;

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_baseDir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch
        {
        }
        return total;
    }

    public bool DeleteLocalAiData()
    {
        StopManagedServer();
        if (!Directory.Exists(_baseDir))
            return false;

        try
        {
            Directory.Delete(_baseDir, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Failed to delete Local AI directory '{_baseDir}': {ex.Message}");
            return false;
        }
    }

    private void StopManagedServer()
    {
        try
        {
            if (_managedServerProcess is { HasExited: false })
            {
                _managedServerProcess.Kill(entireProcessTree: true);
                _managedServerProcess.WaitForExit(3000);
            }
        }
        catch
        {
        }
        finally
        {
            _managedServerProcess?.Dispose();
            _managedServerProcess = null;
        }
    }
}
