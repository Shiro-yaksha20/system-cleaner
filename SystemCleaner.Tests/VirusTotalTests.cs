using System.Net;
using SystemCleaner.App.Services;
using SystemCleaner.App.Settings;

namespace SystemCleaner.Tests;

public sealed class VirusTotalTests : IDisposable
{
    private const string KnownFile = "{ \"data\": { \"id\": \"HASH\", \"links\": { \"self\": \"https://www.virustotal.com/api/v3/files/HASH\" }, \"attributes\": { \"sha256\": \"HASH\", \"last_analysis_stats\": { \"malicious\": 2, \"undetected\": 60 } } } }";
    private readonly string _root = Directory.CreateTempSubdirectory("SystemCleanerTests_").FullName;
    private readonly List<string> _requests = [];

    [Fact]
    public async Task KnownFile_LinksToTheReportPageAndCanBeRefreshed()
    {
        using var service = Service(request => Answer(KnownFile.Replace("HASH", request.RequestUri!.Segments[^1])));
        var file = Path.Combine(_root, "a.txt");
        File.WriteAllText(file, "hello");

        var result = await service.AnalyzeFileAsync(file, default);
        var refreshed = await service.RefreshAnalysisAsync(result!.Id, default);

        const string hash = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";
        Assert.Equal($"https://www.virustotal.com/gui/file/{hash}", result.Permalink);
        Assert.Equal(2, refreshed!.Malicious);
        Assert.Equal([$"GET /api/v3/files/{hash}", $"GET /api/v3/files/{hash}"], _requests);
    }

    [Fact]
    public async Task WebAddress_LinksToTheReportPage()
    {
        using var service = Service(request => request.Method == HttpMethod.Post
            ? Answer("{ \"data\": { \"id\": \"u-abc-1\" } }")
            : Answer("{ \"meta\": { \"url_info\": { \"id\": \"abc\", \"url\": \"https://example.org/\" } }, \"data\": { \"id\": \"u-abc-1\", \"links\": { \"self\": \"https://www.virustotal.com/api/v3/analyses/u-abc-1\" }, \"attributes\": { \"status\": \"completed\", \"stats\": { \"harmless\": 70 } } } }"));

        var result = await service.AnalyzeUrlAsync("https://example.org/", default);

        Assert.Equal("https://www.virustotal.com/gui/url/abc", result!.Permalink);
    }

    [Fact]
    public async Task LargeFile_IsSentToAnAddressMadeForIt()
    {
        using var service = Service(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v3/files/upload_url" => Answer("{ \"data\": \"https://www.virustotal.com/_ah/upload/once\" }"),
            "/_ah/upload/once" => new HttpResponseMessage(HttpStatusCode.Forbidden), // Enough: the address is what counts here
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        await Assert.ThrowsAsync<VirusTotalException>(() => service.AnalyzeFileAsync(Sparse("big.bin", 33L * 1024 * 1024), default));

        Assert.Equal(["GET /api/v3/files/upload_url", "POST /_ah/upload/once"], _requests.Skip(1));
    }

    [Fact]
    public async Task UsedUpQuota_IsReportedAtOnce()
    {
        using var service = Service(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<VirusTotalException>(() => service.AnalyzeUrlAsync("https://example.org/", default));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DamagedSettings_DoNotLoseTheKey()
    {
        // The key is encrypted by Windows.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await new AppSettingsService(_root).SaveAsync(new AppSettings { VirusTotalApiKey = "test-key", RequireConfirmation = false });
        Assert.False((await new AppSettingsService(_root).GetAsync()).RequireConfirmation);
        File.WriteAllText(Path.Combine(_root, "settings.json"), "{ \"Theme\": ");

        var service = new AppSettingsService(_root);
        var settings = await service.GetAsync();
        await service.SaveAsync(settings);

        Assert.True(settings.RequireConfirmation);
        Assert.Equal("test-key", (await new AppSettingsService(_root).GetAsync()).VirusTotalApiKey);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private VirusTotalService Service(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var service = new VirusTotalService(new Handler(request =>
        {
            _requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return answer(request);
        }));
        service.SetApiKey("test-key");
        return service;
    }

    private static HttpResponseMessage Answer(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private string Sparse(string name, long size)
    {
        var path = Path.Combine(_root, name);
        using var stream = File.Create(path);
        stream.SetLength(size);
        return path;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}
