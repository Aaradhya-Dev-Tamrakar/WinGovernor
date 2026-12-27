using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Win32;
using WinGovernor.Models;
using WinGovernor.Services;
using WinGovernor.Services.Storage;

namespace WinGovernor.Tests;

public sealed class StorageAiAdvisorTests : IDisposable
{
    private readonly string _testKeyPath = $@"Software\WinGovernor.Tests.Advisor.{Guid.NewGuid():N}";

    public void Dispose()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(_testKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
        }
    }

    [Fact]
    public void Dpapi_secret_store_round_trips_encrypts_and_clears_key()
    {
        var store = new AdvisorSecretStore(Registry.CurrentUser, _testKeyPath);
        Assert.False(store.HasApiKey());
        Assert.Null(store.LoadApiKey());

        string sampleValue = "unit-test-placeholder-" + Guid.NewGuid().ToString("N");
        store.SaveApiKey(sampleValue);

        Assert.True(store.HasApiKey());
        Assert.Equal(sampleValue, store.LoadApiKey());

        // Stored registry value must be encrypted (never plaintext).
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(_testKeyPath);
        string? rawValue = key?.GetValue(AdvisorSecretStore.ApiKeyValueName) as string;
        Assert.False(string.IsNullOrWhiteSpace(rawValue));
        Assert.DoesNotContain(sampleValue, rawValue, StringComparison.Ordinal);

        store.ClearApiKey();
        Assert.False(store.HasApiKey());
        Assert.Null(store.LoadApiKey());
    }

    [Fact]
    public void Advisor_defaults_are_disabled_without_consent()
    {
        Assert.False(AppPreferences.GetAdvisorEnabled(Registry.CurrentUser, _testKeyPath));
        Assert.False(AppPreferences.GetAdvisorConsentAccepted(Registry.CurrentUser, _testKeyPath));
        Assert.Equal(StorageAdvisorConstants.DefaultBaseUrl, AppPreferences.GetAdvisorBaseUrl(Registry.CurrentUser, _testKeyPath));
        Assert.Equal(StorageAdvisorConstants.DefaultModel, AppPreferences.GetAdvisorModel(Registry.CurrentUser, _testKeyPath));
        Assert.Equal(
            StorageAdvisorConstants.DefaultMaxGroupsPerRequest,
            AppPreferences.GetAdvisorMaxGroupsPerRequest(Registry.CurrentUser, _testKeyPath));
    }

    [Fact]
    public async Task Disabled_advisor_makes_zero_network_calls()
    {
        var handler = new CountingHttpMessageHandler(_ => throw new InvalidOperationException("Must not call network"));
        using var client = new HttpClient(handler);
        var store = new AdvisorSecretStore(Registry.CurrentUser, _testKeyPath);
        store.SaveApiKey("unit-test-disabled");

        var settings = new StorageAdvisorSettings(
            Enabled: false,
            ConsentAccepted: true,
            BaseUrl: "https://api.openai.com/v1",
            Model: "gpt-4o-mini",
            MaxGroupsPerRequest: 5);

        var service = new StorageAiAdvisorService(client, store, () => settings);
        StorageAdvisorResult result = await service.AnalyzeUnknownGroupsAsync(MakeUnknownGroups(3));

        Assert.True(result.Skipped);
        Assert.False(result.Succeeded);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Consent_required_before_first_outbound_call()
    {
        var handler = new CountingHttpMessageHandler(_ => throw new InvalidOperationException("Must not call network"));
        using var client = new HttpClient(handler);
        var store = new AdvisorSecretStore(Registry.CurrentUser, _testKeyPath);
        store.SaveApiKey("unit-test-no-consent");

        var settings = new StorageAdvisorSettings(
            Enabled: true,
            ConsentAccepted: false,
            BaseUrl: "https://api.openai.com/v1",
            Model: "gpt-4o-mini",
            MaxGroupsPerRequest: 5);

        var service = new StorageAiAdvisorService(client, store, () => settings);
        StorageAdvisorResult result = await service.AnalyzeUnknownGroupsAsync(MakeUnknownGroups(2));

        Assert.True(result.Skipped);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Payload_capping_limits_unknown_groups_and_sends_metadata_only()
    {
        string? capturedBody = null;
        string? capturedAuth = null;

        var handler = new CountingHttpMessageHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            const string responseJson = """
                {
                  "choices": [
                    {
                      "message": {
                        "content": "{\"suggestions\":[{\"relativeLabel\":\"grp-01\",\"summary\":\"Likely cache\",\"suggestedAction\":\"Inspect\"}]}"
                      }
                    }
                  ]
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var store = new AdvisorSecretStore(Registry.CurrentUser, _testKeyPath);
        store.SaveApiKey("unit-test-value");

        var settings = new StorageAdvisorSettings(
            Enabled: true,
            ConsentAccepted: true,
            BaseUrl: "https://api.openai.com/v1",
            Model: "gpt-4o-mini",
            MaxGroupsPerRequest: 3);

        var service = new StorageAiAdvisorService(client, store, () => settings);
        var items = MakeUnknownGroups(7);
        StorageAdvisorResult result = await service.AnalyzeUnknownGroupsAsync(items);

        Assert.True(result.Succeeded);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal(3, result.SentCount);
        Assert.Equal(4, result.CappedCount);
        Assert.Equal("Bearer unit-test-value", capturedAuth);
        Assert.NotNull(capturedBody);
        Assert.Contains("grp-07", capturedBody);
        Assert.DoesNotContain("grp-01", capturedBody);
        Assert.DoesNotContain("C:\\\\", capturedBody);
    }

    [Fact]
    public async Task TestConnectionAsync_reports_http_failure_clearly()
    {
        var handler = new CountingHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.Unauthorized) { ReasonPhrase = "Unauthorized" });

        using var client = new HttpClient(handler);
        var store = new AdvisorSecretStore(Registry.CurrentUser, _testKeyPath);
        store.SaveApiKey("unit-test-invalid");

        var settings = new StorageAdvisorSettings(
            Enabled: true,
            ConsentAccepted: true,
            BaseUrl: "https://api.openai.com/v1",
            Model: "gpt-4o-mini",
            MaxGroupsPerRequest: 5);

        var service = new StorageAiAdvisorService(client, store, () => settings);
        StorageAdvisorTestResult result = await service.TestConnectionAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(401, result.StatusCode);
        Assert.Contains("401", result.Message);
        Assert.Contains("API key", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BaseUrl_validation_rejects_insecure_non_loopback_http()
    {
        Assert.False(StorageAiAdvisorService.TryValidateBaseUrl("http://example.com/v1", out _, out _));
        Assert.True(StorageAiAdvisorService.TryValidateBaseUrl("http://localhost:11434/v1", out Uri? local, out _));
        Assert.Equal("http://localhost:11434/v1/chat/completions", local?.ToString());
        Assert.True(StorageAiAdvisorService.TryValidateBaseUrl("https://api.openai.com/v1", out Uri? https, out _));
        Assert.Equal("https://api.openai.com/v1/chat/completions", https?.ToString());
    }

    private static List<StorageClassificationItem> MakeUnknownGroups(int count)
    {
        var list = new List<StorageClassificationItem>();
        for (int i = 1; i <= count; i++)
        {
            list.Add(new StorageClassificationItem(
                RelativeLabel: $"grp-{i:D2}",
                Classification: new StorageClassificationResult(
                    Owner: "Unknown",
                    Role: StorageArtifactRole.Unknown,
                    Confidence: StorageConfidence.Unknown,
                    ProtectedSource: false,
                    Evidence: Array.Empty<string>()),
                LogicalBytes: i * 1024L,
                FileCount: i));
        }
        return list;
    }

    private sealed class CountingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int CallCount { get; private set; }

        public CountingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_responder(request));
        }
    }
}
