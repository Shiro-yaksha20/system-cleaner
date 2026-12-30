using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SystemCleaner.App.Services;

public sealed class VirusTotalService : IVirusTotalService
{
    private static readonly Uri BaseUri = new("https://www.virustotal.com/api/v3/");
    private readonly HttpClient _httpClient;
    private string? _apiKey;
    private bool _disposed;
    private VirusTotalQuotaInfo _latestQuota = VirusTotalQuotaInfo.Empty;
    private readonly SemaphoreSlim _rateLock = new(1, 1);
    private readonly Queue<DateTimeOffset> _requestWindow = new();
    private bool _isWaitingForQuota;
    private const int MaxRequestsPerWindow = 4;
    private const long SimpleUploadLimit = 32L * 1024 * 1024;
    private const long UploadLimit = 650L * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

    public VirusTotalService()
        : this(new HttpClientHandler())
    {
    }

    internal VirusTotalService(HttpMessageHandler handler)
    {
        // The limit is set per request: a large upload needs longer than a lookup.
        _httpClient = new HttpClient(handler) { BaseAddress = BaseUri, Timeout = Timeout.InfiniteTimeSpan };
    }

    public event EventHandler? ApiKeyChanged;

    public event EventHandler<VirusTotalQuotaInfo>? QuotaUpdated;

    public event EventHandler<bool>? RateLimitStateChanged;

    public bool HasApiKey => !string.IsNullOrWhiteSpace(_apiKey);

    public bool IsWaitingForQuota => _isWaitingForQuota;

    public VirusTotalQuotaInfo LatestQuota => _latestQuota;

    public void SetApiKey(string? apiKey)
    {
        var normalized = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        if (string.Equals(_apiKey, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _apiKey = normalized;
        _httpClient.DefaultRequestHeaders.Remove("x-apikey");
        if (_apiKey is not null)
        {
            _httpClient.DefaultRequestHeaders.Add("x-apikey", _apiKey);
        }

        ApiKeyChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshQuotaAsync(CancellationToken token)
    {
        EnsureNotDisposed();
        EnsureApiKey();


        var quota = await TryFetchQuotaAsync($"users/{_apiKey}", token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("VirusTotal returned no quota.");

        _latestQuota = quota;
        QuotaUpdated?.Invoke(this, quota);
    }

    public async Task<VirusTotalAnalysis?> AnalyzeFileAsync(string filePath, CancellationToken token)
    {
        EnsureNotDisposed();
        EnsureApiKey();

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("File not found for VirusTotal analysis.", filePath);
        }

        // Optimization: Check if VT already has results for this file hash (saves upload time)
        var sha256 = await ComputeSha256Async(filePath, token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(sha256))
        {
            var existing = await GetFileDetailsAsync(sha256, token).ConfigureAwait(false);
            if (existing is not null && HasMeaningfulResults(existing))
            {
                return existing;
            }
        }

        await using var fileStream = File.OpenRead(filePath);
        if (fileStream.Length > UploadLimit)
        {
            throw new VirusTotalException("VirusTotal takes files up to 650 MB. This one is larger.", HttpStatusCode.RequestEntityTooLarge);
        }

        var uploadAddress = fileStream.Length > SimpleUploadLimit ? await GetLargeUploadAddressAsync(token).ConfigureAwait(false) : "files";
        using var multipart = new MultipartFormDataContent
        {
            { new StreamContent(fileStream), "file", Path.GetFileName(filePath) }
        };

        using var response = await PostAsync(uploadAddress, multipart, UploadTimeout, token).ConfigureAwait(false);
        UpdateQuota(response);
        await EnsureSuccessAsync(response, token).ConfigureAwait(false);
        var analysisId = await ExtractAnalysisIdAsync(response, token).ConfigureAwait(false);
        if (analysisId is null)
        {
            return null;
        }

        var analysis = await WaitForAnalysisAsync(analysisId, allowFileShortcut: true, token).ConfigureAwait(false);
        if (analysis is null)
        {
            return null;
        }

        if (IsFileSubmission(analysis) && HasMeaningfulResults(analysis))
        {
            return analysis;
        }

        return await EnrichAnalysisAsync(analysis, token).ConfigureAwait(false);
    }

    public async Task<VirusTotalAnalysis?> AnalyzeUrlAsync(string url, CancellationToken token)
    {
        EnsureNotDisposed();
        EnsureApiKey();

        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("URL is required.", nameof(url));
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["url"] = url
        });

        using var response = await PostAsync("urls", content, RequestTimeout, token).ConfigureAwait(false);
        UpdateQuota(response);
        await EnsureSuccessAsync(response, token).ConfigureAwait(false);
        var analysisId = await ExtractAnalysisIdAsync(response, token).ConfigureAwait(false);
        if (analysisId is null)
        {
            return null;
        }

        var analysis = await WaitForAnalysisAsync(analysisId, allowFileShortcut: false, token).ConfigureAwait(false);
        return await EnrichAnalysisAsync(analysis, token).ConfigureAwait(false);
    }

    public async Task<VirusTotalAnalysis?> RefreshAnalysisAsync(string analysisId, CancellationToken token)
    {
        EnsureNotDisposed();
        EnsureApiKey();

        // A file that VirusTotal already knew is listed under its hash, not under an analysis.
        if (analysisId.Length == 64 && analysisId.All(char.IsAsciiHexDigit))
        {
            return await GetFileDetailsAsync(analysisId, token).ConfigureAwait(false);
        }

        var analysis = await GetAnalysisAsync(analysisId, token).ConfigureAwait(false);
        return await EnrichAnalysisAsync(analysis, token).ConfigureAwait(false);
    }

    private async Task<VirusTotalAnalysis?> WaitForAnalysisAsync(string analysisId, bool allowFileShortcut, CancellationToken token)
    {
        const int maxAttempts = 10;
        // Start with shorter delays, use exponential backoff
        var delayMs = 500;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var analysis = await GetAnalysisAsync(analysisId, token).ConfigureAwait(false);
            if (analysis is null)
            {
                return null;
            }

            if (allowFileShortcut && IsFileSubmission(analysis))
            {
                var resolved = await TryResolveWithFileDetailsAsync(analysis, token).ConfigureAwait(false);
                if (resolved is not null)
                {
                    return resolved;
                }
            }

            if (!string.Equals(analysis.Status, "queued", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(analysis.Status, "in-progress", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(analysis.Status, "running", StringComparison.OrdinalIgnoreCase))
            {
                return analysis;
            }

            await Task.Delay(delayMs, token).ConfigureAwait(false);
            // Exponential backoff: 500ms -> 1s -> 2s -> 4s (capped)
            delayMs = Math.Min(delayMs * 2, 4000);
        }

        var finalAnalysis = await GetAnalysisAsync(analysisId, token).ConfigureAwait(false);
        if (finalAnalysis is null)
        {
            return null;
        }

        if (allowFileShortcut && IsFileSubmission(finalAnalysis))
        {
            var resolved = await TryResolveWithFileDetailsAsync(finalAnalysis, token).ConfigureAwait(false);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        return finalAnalysis;
    }

    private static bool IsFileSubmission(VirusTotalAnalysis analysis)
    {
        return string.Equals(analysis.SubmissionType, "File", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateQuota(HttpResponseMessage response)
    {
        if (response is null)
        {
            return;
        }

        try
        {
            var quota = VirusTotalQuotaInfo.FromResponse(response);
            if (!quota.HasData)
            {
                return;
            }

            _latestQuota = quota;
            QuotaUpdated?.Invoke(this, quota);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Log(ex, nameof(VirusTotalService));
        }
    }

    private async Task<VirusTotalAnalysis?> TryResolveWithFileDetailsAsync(VirusTotalAnalysis analysis, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(analysis.Sha256))
        {
            return null;
        }

        var fileDetails = await GetFileDetailsAsync(analysis.Sha256, token).ConfigureAwait(false);
        if (fileDetails is null)
        {
            return null;
        }

        if (!HasMeaningfulResults(fileDetails))
        {
            return null;
        }

        return MergeFileAnalysis(analysis, fileDetails);
    }

    private async Task<VirusTotalQuotaInfo?> TryFetchQuotaAsync(string endpoint, CancellationToken token)
    {
        try
        {
            using var response = await GetAsync(endpoint, token).ConfigureAwait(false);
            UpdateQuota(response);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            await EnsureSuccessAsync(response, token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            return await ParseQuotaAsync(stream, token).ConfigureAwait(false);
        }
        catch (VirusTotalException ex)
        {
            DiagnosticLogger.Log(ex, nameof(VirusTotalService));
            return null;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Log(ex, nameof(VirusTotalService));
            return null;
        }
    }

    private static async Task<VirusTotalQuotaInfo?> ParseQuotaAsync(Stream stream, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var dataElement))
        {
            return null;
        }

        if (!dataElement.TryGetProperty("attributes", out var attributesElement))
        {
            return null;
        }

        if (!attributesElement.TryGetProperty("quotas", out var quotasElement))
        {
            return null;
        }

        return VirusTotalQuotaInfo.FromQuotaPayload(quotasElement);
    }

    private static bool HasMeaningfulResults(VirusTotalAnalysis details)
    {
        if (details.Engines.Count > 0)
        {
            return true;
        }

        var totalVotes = details.Malicious + details.Suspicious + details.Harmless + details.Undetected;
        return totalVotes > 0;
    }

    private async Task<VirusTotalAnalysis?> GetAnalysisAsync(string analysisId, CancellationToken token)
    {
        using var response = await GetAsync($"analyses/{analysisId}", token).ConfigureAwait(false);
        UpdateQuota(response);
        await EnsureSuccessAsync(response, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await ParseAnalysisAsync(stream, token).ConfigureAwait(false);
    }

    private async Task<VirusTotalAnalysis?> GetFileDetailsAsync(string resourceId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            return null;
        }

        using var response = await GetAsync($"files/{resourceId}", token).ConfigureAwait(false);
        UpdateQuota(response);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureSuccessAsync(response, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await ParseFileAsync(stream, token).ConfigureAwait(false);
    }

    private async Task<VirusTotalAnalysis?> EnrichAnalysisAsync(VirusTotalAnalysis? analysis, CancellationToken token)
    {
        if (analysis is null)
        {
            return null;
        }

        if (!string.Equals(analysis.SubmissionType, "File", StringComparison.OrdinalIgnoreCase))
        {
            return analysis;
        }

        // Skip enrichment if we already have meaningful results (saves an API call)
        if (HasMeaningfulResults(analysis))
        {
            return analysis;
        }

        if (string.IsNullOrWhiteSpace(analysis.Sha256))
        {
            return analysis;
        }

        var fileDetails = await GetFileDetailsAsync(analysis.Sha256, token).ConfigureAwait(false);
        if (fileDetails is null)
        {
            return analysis;
        }

        return MergeFileAnalysis(analysis, fileDetails);
    }

    /// <summary>Files over 32 MB go to an address that is made for one upload.</summary>
    private async Task<string> GetLargeUploadAddressAsync(CancellationToken token)
    {
        using var response = await GetAsync("files/upload_url", token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        return document.RootElement.GetProperty("data").GetString()
            ?? throw new VirusTotalException("VirusTotal gave no address for the upload.", HttpStatusCode.BadGateway);
    }

    private static async Task<string?> ExtractAnalysisIdAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (document.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("id", out var idProperty))
        {
            return idProperty.GetString();
        }

        return null;
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var statusCode = response.StatusCode;
        string? message = null;
        string? rawContent = null;

        try
        {
            if (response.Content is not null)
            {
                rawContent = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(rawContent))
            {
                throw new JsonException("Empty response body.");
            }

            using var document = JsonDocument.Parse(rawContent);
            if (document.RootElement.TryGetProperty("error", out var errorElement))
            {
                if (errorElement.TryGetProperty("message", out var messageElement))
                {
                    message = messageElement.GetString();
                }
            }
            else if (document.RootElement.TryGetProperty("errors", out var errorsElement) &&
                     errorsElement.ValueKind == JsonValueKind.Array &&
                     errorsElement.GetArrayLength() > 0)
            {
                var first = errorsElement[0];
                if (first.TryGetProperty("message", out var messageElement))
                {
                    message = messageElement.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to generic handling with content snippet.
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            var statusText = $"VirusTotal request failed with status {(int)statusCode} ({statusCode}).";
            if (!string.IsNullOrWhiteSpace(rawContent))
            {
                var snippet = rawContent.Length > 240 ? rawContent[..240] + "..." : rawContent;
                message = $"{statusText} Response: {snippet}";
            }
            else
            {
                message = statusText;
            }
        }

        throw new VirusTotalException(message, statusCode);
    }

    private static async Task<VirusTotalAnalysis?> ParseAnalysisAsync(Stream stream, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var dataElement))
        {
            return null;
        }

        var attributes = dataElement.TryGetProperty("attributes", out var attributesElement)
            ? attributesElement
            : default;

        var status = attributesElement.ValueKind == JsonValueKind.Object &&
                     attributesElement.TryGetProperty("status", out var statusElement)
            ? statusElement.GetString() ?? "unknown"
            : "unknown";

        var statsElement = attributesElement.ValueKind == JsonValueKind.Object &&
                           attributesElement.TryGetProperty("stats", out var s)
            ? s
            : default;

        int GetStat(string name)
        {
            if (statsElement.ValueKind == JsonValueKind.Object && statsElement.TryGetProperty(name, out var value) && value.TryGetInt32(out var number))
            {
                return number;
            }

            return 0;
        }

        var engineResults = new List<VirusTotalEngineResult>();
        if (attributesElement.ValueKind == JsonValueKind.Object &&
            attributesElement.TryGetProperty("results", out var resultsElement) &&
            resultsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in resultsElement.EnumerateObject())
            {
                var category = property.Value.TryGetProperty("category", out var categoryElement)
                    ? categoryElement.GetString()
                    : null;
                var result = property.Value.TryGetProperty("result", out var resultElement)
                    ? resultElement.GetString()
                    : null;
                engineResults.Add(new VirusTotalEngineResult(property.Name, category, result));
            }
        }

        var submittedAt = DateTimeOffset.UtcNow;
        if (attributesElement.ValueKind == JsonValueKind.Object && attributesElement.TryGetProperty("date", out var dateElement) &&
            dateElement.ValueKind == JsonValueKind.Number && dateElement.TryGetInt64(out var seconds))
        {
            submittedAt = DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime();
        }

        string submissionType = "Analysis";
        string? displayName = null;
        string? sha256 = null;
        string? urlId = null;
        if (document.RootElement.TryGetProperty("meta", out var metaElement))
        {
            if (metaElement.TryGetProperty("file_info", out var fileInfo) && fileInfo.ValueKind == JsonValueKind.Object)
            {
                submissionType = "File";
                if (fileInfo.TryGetProperty("file_name", out var fileNameElement))
                {
                    displayName = fileNameElement.GetString();
                }

                if (fileInfo.TryGetProperty("sha256", out var sha256Element))
                {
                    sha256 = sha256Element.GetString();
                }
            }
            else if (metaElement.TryGetProperty("url_info", out var urlInfo) && urlInfo.ValueKind == JsonValueKind.Object)
            {
                submissionType = "URL";
                urlId = urlInfo.TryGetProperty("id", out var urlIdElement) ? urlIdElement.GetString() : null;
                if (urlInfo.TryGetProperty("url", out var urlElement))
                {
                    displayName = urlElement.GetString();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(displayName) && attributesElement.ValueKind == JsonValueKind.Object)
        {
            if (attributesElement.TryGetProperty("meaningful_name", out var meaningfulName) && meaningfulName.ValueKind == JsonValueKind.String)
            {
                displayName = meaningfulName.GetString();
            }
        }

        displayName ??= dataElement.TryGetProperty("id", out var idElem) ? idElem.GetString() : null;

        var permalink = sha256 is not null ? ReportAddress("file", sha256) : urlId is not null ? ReportAddress("url", urlId) : null;
        var analysisId = dataElement.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? string.Empty : string.Empty;

        return new VirusTotalAnalysis
        {
            Id = analysisId,
            Status = status,
            SubmissionType = submissionType,
            DisplayName = displayName,
            SubmittedAt = submittedAt,
            Malicious = GetStat("malicious"),
            Suspicious = GetStat("suspicious"),
            Harmless = GetStat("harmless"),
            Undetected = GetStat("undetected"),
            Timeout = GetStat("timeout"),
            Sha256 = sha256,
            Permalink = permalink,
            Engines = engineResults
        };
    }

    private static async Task<VirusTotalAnalysis?> ParseFileAsync(Stream stream, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var dataElement))
        {
            return null;
        }

        var attributes = dataElement.TryGetProperty("attributes", out var attributesElement)
            ? attributesElement
            : default;

        var statsElement = attributes.ValueKind == JsonValueKind.Object &&
                           attributes.TryGetProperty("last_analysis_stats", out var stats)
            ? stats
            : default;

        int GetStat(string name)
        {
            if (statsElement.ValueKind == JsonValueKind.Object && statsElement.TryGetProperty(name, out var value) && value.TryGetInt32(out var number))
            {
                return number;
            }

            return 0;
        }

        var engines = new List<VirusTotalEngineResult>();
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("last_analysis_results", out var resultsElement) &&
            resultsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in resultsElement.EnumerateObject())
            {
                var node = property.Value;
                var engineName = property.Name;
                if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty("engine_name", out var engineNameElement))
                {
                    engineName = engineNameElement.GetString() ?? engineName;
                }

                string? category = null;
                string? result = null;
                if (node.ValueKind == JsonValueKind.Object)
                {
                    if (node.TryGetProperty("category", out var categoryElement))
                    {
                        category = categoryElement.GetString();
                    }

                    if (node.TryGetProperty("result", out var resultElement))
                    {
                        result = resultElement.GetString();
                    }
                }

                engines.Add(new VirusTotalEngineResult(engineName, category, result));
            }
        }

        var submittedAt = DateTimeOffset.UtcNow;
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("last_analysis_date", out var dateElement) &&
            dateElement.ValueKind == JsonValueKind.Number &&
            dateElement.TryGetInt64(out var seconds))
        {
            submittedAt = DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime();
        }

        string? displayName = null;
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("meaningful_name", out var nameElement) &&
            nameElement.ValueKind == JsonValueKind.String)
        {
            displayName = nameElement.GetString();
        }

        if (string.IsNullOrWhiteSpace(displayName) &&
            attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("names", out var namesElement) &&
            namesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var nameCandidate in namesElement.EnumerateArray())
            {
                if (nameCandidate.ValueKind == JsonValueKind.String)
                {
                    displayName = nameCandidate.GetString();
                    if (!string.IsNullOrWhiteSpace(displayName))
                    {
                        break;
                    }
                }
            }
        }

        string? sha256 = null;
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("sha256", out var shaElement) &&
            shaElement.ValueKind == JsonValueKind.String)
        {
            sha256 = shaElement.GetString();
        }

        long? sizeBytes = null;
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("size", out var sizeElement) &&
            sizeElement.ValueKind == JsonValueKind.Number &&
            sizeElement.TryGetInt64(out var sizeValue))
        {
            sizeBytes = sizeValue;
        }

        string? fileType = null;
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("type_description", out var typeElement) &&
            typeElement.ValueKind == JsonValueKind.String)
        {
            fileType = typeElement.GetString();
        }

        var tags = new List<string>();
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("tags", out var tagsElement) &&
            tagsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var tagElement in tagsElement.EnumerateArray())
            {
                if (tagElement.ValueKind == JsonValueKind.String)
                {
                    var tag = tagElement.GetString();
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        tags.Add(tag);
                    }
                }
            }
        }

        var names = new List<string>();
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("names", out var altNamesElement) &&
            altNamesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in altNamesElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var value = item.GetString();
                    if (!string.IsNullOrWhiteSpace(value) && !names.Contains(value))
                    {
                        names.Add(value);
                    }
                }
            }
        }

        int? reputation = null;
        if (attributes.ValueKind == JsonValueKind.Object &&
            attributes.TryGetProperty("reputation", out var reputationElement) &&
            reputationElement.ValueKind == JsonValueKind.Number &&
            reputationElement.TryGetInt32(out var reputationValue))
        {
            reputation = reputationValue;
        }

        // "links.self" is the address for programs. This is the page for people.
        var permalink = sha256 is null ? null : ReportAddress("file", sha256);

        var id = dataElement.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString() ?? string.Empty
            : string.Empty;

        return new VirusTotalAnalysis
        {
            Id = id,
            Status = "completed",
            SubmissionType = "File",
            DisplayName = displayName,
            SubmittedAt = submittedAt,
            Malicious = GetStat("malicious"),
            Suspicious = GetStat("suspicious"),
            Harmless = GetStat("harmless"),
            Undetected = GetStat("undetected"),
            Timeout = GetStat("timeout"),
            Sha256 = sha256,
            Permalink = permalink,
            SizeBytes = sizeBytes,
            FileType = fileType,
            Tags = tags,
            Names = names,
            Reputation = reputation,
            Engines = engines
        };
    }

    private static string ReportAddress(string kind, string id) => $"https://www.virustotal.com/gui/{kind}/{id}";

    private static VirusTotalAnalysis MergeFileAnalysis(VirusTotalAnalysis original, VirusTotalAnalysis fileDetails)
    {
        return new VirusTotalAnalysis
        {
            Id = original.Id,
            Status = string.IsNullOrWhiteSpace(fileDetails.Status) ? original.Status : fileDetails.Status,
            SubmissionType = original.SubmissionType,
            DisplayName = fileDetails.DisplayName ?? original.DisplayName,
            SubmittedAt = fileDetails.SubmittedAt != default ? fileDetails.SubmittedAt : original.SubmittedAt,
            Malicious = fileDetails.Malicious,
            Suspicious = fileDetails.Suspicious,
            Harmless = fileDetails.Harmless,
            Undetected = fileDetails.Undetected,
            Timeout = fileDetails.Timeout,
            Sha256 = fileDetails.Sha256 ?? original.Sha256,
            Permalink = fileDetails.Permalink ?? original.Permalink,
            SizeBytes = fileDetails.SizeBytes ?? original.SizeBytes,
            FileType = fileDetails.FileType ?? original.FileType,
            Tags = fileDetails.Tags.Count > 0 ? fileDetails.Tags : original.Tags,
            Names = fileDetails.Names.Count > 0 ? fileDetails.Names : original.Names,
            Reputation = fileDetails.Reputation ?? original.Reputation,
            Engines = fileDetails.Engines.Count > 0 ? fileDetails.Engines : original.Engines
        };
    }

    private Task<HttpResponseMessage> PostAsync(string uri, HttpContent content, TimeSpan timeout, CancellationToken token) =>
        SendAsync(limited => _httpClient.PostAsync(uri, content, limited), timeout, token);

    private Task<HttpResponseMessage> GetAsync(string uri, CancellationToken token) =>
        SendAsync(limited => _httpClient.GetAsync(uri, limited), RequestTimeout, token);

    private async Task<HttpResponseMessage> SendAsync(Func<CancellationToken, Task<HttpResponseMessage>> send, TimeSpan timeout, CancellationToken token)
    {
        await WaitForRequestSlotAsync(token).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            return await send(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new VirusTotalException("VirusTotal did not answer in time.", HttpStatusCode.RequestTimeout);
        }
    }

    private async Task WaitForRequestSlotAsync(CancellationToken token)
    {
        while (true)
        {
            TimeSpan? delay = null;
            await _rateLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var now = DateTimeOffset.UtcNow;
                while (_requestWindow.Count > 0 && now - _requestWindow.Peek() >= RateWindow)
                {
                    _requestWindow.Dequeue();
                }

                if (_requestWindow.Count < MaxRequestsPerWindow)
                {
                    _requestWindow.Enqueue(now);
                    if (_isWaitingForQuota)
                    {
                        UpdateRateLimitState(false);
                    }

                    return;
                }

                delay = (_requestWindow.Peek() + RateWindow) - now;
            }
            finally
            {
                _rateLock.Release();
            }

            if (!delay.HasValue || delay.Value <= TimeSpan.Zero)
            {
                continue;
            }

            UpdateRateLimitState(true);
            await Task.Delay(delay.Value, token).ConfigureAwait(false);
        }
    }

    private void UpdateRateLimitState(bool waiting)
    {
        if (_isWaitingForQuota == waiting)
        {
            return;
        }

        _isWaitingForQuota = waiting;
        RateLimitStateChanged?.Invoke(this, waiting);
    }

    private static async Task<string?> ComputeSha256Async(string filePath, CancellationToken token)
    {
        try
        {
            await using var stream = File.OpenRead(filePath);
            using var sha256 = System.Security.Cryptography.SHA256.Create();
            var hashBytes = await sha256.ComputeHashAsync(stream, token).ConfigureAwait(false);
            return Convert.ToHexString(hashBytes).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private void EnsureApiKey()
    {
        if (!HasApiKey)
        {
            throw new InvalidOperationException("VirusTotal API key is not configured.");
        }
    }

    private void EnsureNotDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(VirusTotalService));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }
}
