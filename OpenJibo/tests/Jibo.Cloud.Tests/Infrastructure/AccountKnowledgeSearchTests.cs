using System.Net;
using System.Net.Http.Json;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Infrastructure.DependencyInjection;
using Jibo.Cloud.Infrastructure.Search;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jibo.Cloud.Tests.Infrastructure;

public sealed class AccountKnowledgeSearchTests
{
    [Fact]
    public async Task UsageCountsProviderCallsByAccountAndSkipsLocalCacheAndSharedSearch()
    {
        var logger = new UsageLogger();
        var budget = new RecordingBudget();
        var handler = new RecordingOpenAiHandler
        {
            Usage = new { prompt_tokens = 120, completion_tokens = 23, prompt_tokens_details = new { cached_tokens = 100 } }
        };
        var service = CreateSearch(CreateConfiguration(), handler, logger: logger, budget: budget);

        const string question = "Where is the private fixture?";
        await service.SearchForAccountAsync("account-a", question);
        await service.SearchForAccountAsync("account-a", question);
        await service.SearchForAccountAsync("account-b", question);
        await service.SearchAsync(question);
        await service.SearchForAccountAsync("unknown", question);

        Assert.Equal(3, handler.Credentials.Count);
        Assert.Equal(new[] { "account-a", "account-b" },
            logger.Events.Select(entry => Assert.IsType<string>(entry["AccountId"])));
        Assert.Equal(2, logger.Events.Select(entry => Assert.IsType<Guid>(entry["UsageId"])).Distinct().Count());
        Assert.All(logger.Events, entry =>
        {
            Assert.Equal("openai", entry["Provider"]);
            Assert.Equal("completed", entry["ProviderOutcome"]);
            Assert.Equal(entry["RequestedModel"], entry["ResponseModel"]);
            Assert.Equal(120L, entry["InputTokens"]);
            Assert.Equal(100L, entry["CachedInputTokens"]);
            Assert.Equal(23L, entry["OutputTokens"]);
            Assert.DoesNotContain(entry.Values, value => value is string text &&
                (text.Contains(question) || text.Contains("account-alpha") || text.Contains("Fixture reply")));
        });
        Assert.Equal(new[] { "account-a", "account-b" }, budget.Reservations.Select(row => row.Account));
        Assert.All(budget.Reservations, row => Assert.Equal(0.010752m, row.Amount));
        Assert.Equal(budget.Reservations.Select(row => row.Id), budget.Settlements.Select(row => row.Id));
        Assert.All(budget.Settlements, row => Assert.Equal(0.00037m, row.Amount));
        Assert.Equal(new int?[] { 256, 256, null }, handler.OutputLimits);
        Assert.Equal(budget.Reservations.Select(row => (Guid?)row.Id).Append(null), handler.ClientRequestIds);
    }

    [Theory]
    [InlineData("missing", "completed", 200)]
    [InlineData("invalid", "completed", 200)]
    [InlineData("tier-mismatch", "completed", 200)]
    [InlineData("rejected", "http_error", 401)]
    [InlineData("canceled", "canceled", null)]
    public async Task UnreportedUsageStaysUnknown(string scenario, string outcome, int? status)
    {
        var logger = new UsageLogger();
        using var cancellation = new CancellationTokenSource();
        var handler = new RecordingOpenAiHandler
        {
            RejectAccountAlpha = scenario == "rejected",
            OnSend = scenario == "canceled" ? cancellation.Cancel : null,
            Usage = scenario switch
            {
                "invalid" => new { prompt_tokens = -1, completion_tokens = "invalid" },
                "tier-mismatch" => new { prompt_tokens = 120, completion_tokens = 23 },
                _ => null
            },
            ServiceTier = scenario == "tier-mismatch" ? "priority" : "default"
        };
        var budget = new RecordingBudget();
        var service = CreateSearch(CreateConfiguration(), handler, logger: logger, budget: budget);
        if (scenario == "canceled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.SearchForAccountAsync("account-a", "What is my answer?", cancellation.Token));
        }
        else
        {
            var result = await service.SearchForAccountAsync("account-a", "What is my answer?");
            Assert.Equal(scenario == "rejected" ? KnowledgeSearchOutcome.Unavailable : KnowledgeSearchOutcome.Found,
                result?.Outcome);
        }

        var entry = Assert.Single(logger.Events);
        Assert.Equal(outcome, entry["ProviderOutcome"]);
        Assert.Equal(status, entry["HttpStatusCode"]);
        Assert.Equal(scenario == "tier-mismatch" ? 120L : (long?)null, entry["InputTokens"]);
        Assert.Equal(scenario == "tier-mismatch" ? 23L : (long?)null, entry["OutputTokens"]);
        Assert.Null(entry["CachedInputTokens"]);
        Assert.Single(budget.Reservations);
        Assert.Empty(budget.Settlements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrDeniedBudgetPreventsProviderCallsAndNeverUsesTheSharedKey(bool configured)
    {
        var configuration = CreateConfiguration();
        if (!configured) configuration["Accounts:account-a:Budget:MonthlyLimitUsd"] = null;
        var budget = new RecordingBudget { Allow = false };
        var handler = new RecordingOpenAiHandler();
        var service = CreateSearch(configuration, handler, budget: budget);

        var result = await service.SearchForAccountAsync("account-a", "What is my answer?");

        Assert.Equal(configured ? KnowledgeSearchOutcome.BudgetLimitReached : KnowledgeSearchOutcome.Unavailable,
            result?.Outcome);
        Assert.Empty(handler.Credentials);
        Assert.Equal(configured ? 1 : 0, budget.Reservations.Count);
    }

    [Fact]
    public async Task EachAccountUsesItsConfiguredKeyAndRotatesWithoutReusingTheOldCache()
    {
        var configuration = CreateConfiguration();
        var handler = new RecordingOpenAiHandler();
        var service = CreateSearch(configuration, handler);

        var first = await service.SearchForAccountAsync("account-a", "What is my answer?");
        var second = await service.SearchForAccountAsync("account-b", "What is my answer?");
        var cached = await service.SearchForAccountAsync("account-a", "What is my answer?");

        configuration["Credentials:alpha"] = "rotated-alpha";
        var rotated = await service.SearchForAccountAsync("account-a", "What is my answer?");

        Assert.Equal(new[] { "account-alpha", "account-beta", "rotated-alpha" }, handler.Credentials);
        Assert.Equal(new[] { "alpha-model", "beta-model", "alpha-model" }, handler.Models);
        Assert.Equal("Fixture reply 1.", first!.AnswerText);
        Assert.Equal("Fixture reply 2.", second!.AnswerText);
        Assert.Equal(first, cached);
        Assert.Equal("Fixture reply 3.", rotated!.AnswerText);
    }

    [Fact]
    public async Task AccountAndSharedCachesStaySeparateEvenWhenTheyUseTheSameKeyAndModel()
    {
        var configuration = CreateConfiguration();
        configuration["Accounts:account-b:CredentialRef"] = "alpha";
        configuration["Accounts:account-b:Model"] = "alpha-model";
        var handler = new RecordingOpenAiHandler();
        var service = CreateSearch(configuration, handler, sharedKey: "account-alpha");

        var first = await service.SearchForAccountAsync("account-a", "Same question");
        var second = await service.SearchForAccountAsync("account-b", "Same question");
        var shared = await service.SearchAsync("Same question");

        Assert.Equal(3, handler.Credentials.Count);
        Assert.Equal("Fixture reply 1.", first!.AnswerText);
        Assert.Equal("Fixture reply 2.", second!.AnswerText);
        Assert.Equal("Fixture reply 3.", shared!.AnswerText);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("ACCOUNT-A")]
    [InlineData("account-c")]
    [InlineData("account-d")]
    [InlineData("account-e")]
    [InlineData("account-a:invalid")]
    public async Task MissingOrInvalidAccountOptionsNeverUseSharedSearch(string accountId)
    {
        var handler = new RecordingOpenAiHandler();
        var service = CreateSearch(CreateConfiguration(), handler);

        var result = await service.SearchForAccountAsync(accountId, "What is my answer?");

        Assert.Equal(KnowledgeSearchOutcome.Unavailable, result?.Outcome);
        Assert.Empty(handler.Credentials);
    }

    [Fact]
    public async Task RejectedAccountKeyDoesNotFallBackToEitherSharedProvider()
    {
        var handler = new RecordingOpenAiHandler { RejectAccountAlpha = true };
        var service = CreateSearch(CreateConfiguration(), handler);

        var result = await service.SearchForAccountAsync("account-a", "What is my answer?");
        var shared = await service.SearchAsync("What is my answer?");

        Assert.Equal(KnowledgeSearchOutcome.Unavailable, result?.Outcome);
        Assert.Equal(KnowledgeSearchOutcome.Found, shared?.Outcome);
        Assert.Equal(new[] { "account-alpha", "shared-key" }, handler.Credentials);
    }

    [Fact]
    public async Task AccountSearchCannotUseTheServerGlobalCamera()
    {
        var handler = new RecordingOpenAiHandler();
        var service = CreateSearch(CreateConfiguration(), handler, cameraUrl: new Uri("http://camera.example.test"));

        var result = await service.SearchForAccountAsync("account-a", "What do you see?");

        Assert.Equal(KnowledgeSearchOutcome.Found, result?.Outcome);
        Assert.Equal(new[] { "account-alpha" }, handler.Credentials);
    }

    [Fact]
    public async Task DependencyInjectionLoadsAccountSearchSettingsFromTheServerConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            CreateConfiguration().AsEnumerable().Select(entry =>
                new KeyValuePair<string, string?>($"OpenJibo:Search:{entry.Key}", entry.Value))).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOpenJiboCloud(configuration);
        services.RemoveAll<IKnowledgeSearchProvider>();
        services.AddSingleton<IAccountSearchBudgetStore, RecordingBudget>();
        var handler = new RecordingOpenAiHandler();
        services.AddSingleton<IKnowledgeSearchProvider>(provider =>
            new ChatGptSearchProvider(new HttpClient(handler), provider.GetRequiredService<SearchBackendOptions>(),
                NullLogger<ChatGptSearchProvider>.Instance, provider.GetRequiredService<AccountSearchBilling>()));
        using var registered = services.BuildServiceProvider();

        var result = await registered.GetRequiredService<IAccountKnowledgeSearchService>()
            .SearchForAccountAsync("account-b", "What is my answer?");

        Assert.Equal(KnowledgeSearchOutcome.Found, result?.Outcome);
        Assert.Equal(new[] { "account-beta" }, handler.Credentials);
    }

    private static IConfigurationRoot CreateConfiguration()
    {
        var values = new Dictionary<string, string?>
        {
            ["Accounts:account-a:Backend"] = "ChatGPT",
            ["Accounts:account-a:CredentialRef"] = "alpha",
            ["Accounts:account-a:Model"] = "alpha-model",
            ["Accounts:account-b:Backend"] = "ChatGPT",
            ["Accounts:account-b:CredentialRef"] = "beta",
            ["Accounts:account-b:Model"] = "beta-model",
            ["Accounts:account-c:Backend"] = "ChatGPT",
            ["Accounts:account-c:CredentialRef"] = "missing",
            ["Accounts:account-d:Backend"] = "Ollama",
            ["Accounts:account-d:CredentialRef"] = "alpha",
            ["Accounts:account-e:Backend"] = "ChatGPT",
            ["Accounts:account-e:CredentialRef"] = "nested:alpha",
            ["Credentials:alpha"] = "account-alpha",
            ["Credentials:beta"] = "account-beta",
            ["Credentials:nested:alpha"] = "should-not-be-used"
        };
        foreach (var account in new[] { "account-a", "account-b" })
        {
            var prefix = $"Accounts:{account}:Budget:";
            values[prefix + "MonthlyLimitUsd"] = "10";
            values[prefix + "MaxInputTokens"] = "4096";
            values[prefix + "MaxOutputTokens"] = "256";
            values[prefix + "InputUsdPerMillion"] = "2";
            values[prefix + "CachedInputUsdPerMillion"] = "1";
            values[prefix + "OutputUsdPerMillion"] = "10";
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static KnowledgeSearchService CreateSearch(
        IConfiguration searchConfiguration, RecordingOpenAiHandler handler, string sharedKey = "shared-key",
        Uri? cameraUrl = null, ILogger<ChatGptSearchProvider>? logger = null, RecordingBudget? budget = null)
    {
        var options = SearchBackendOptions.Create($"ChatGPT!{sharedKey}!alpha-model", "Ollama", 300, 45);
        var provider = new ChatGptSearchProvider(new HttpClient(handler), options,
            logger ?? NullLogger<ChatGptSearchProvider>.Instance,
            new AccountSearchBilling(searchConfiguration, budget ?? new RecordingBudget()))
        {
            CameraUrlOverride = cameraUrl
        };
        return new KnowledgeSearchService(options, [provider, new UnexpectedFallback()],
            NullLogger<KnowledgeSearchService>.Instance, new ConfiguredAccountSearchBackendResolver(searchConfiguration));
    }

    private sealed class RecordingBudget : IAccountSearchBudgetStore
    {
        public List<(Guid Id, string Account, decimal Amount)> Reservations { get; } = [];
        public List<(Guid Id, decimal Amount)> Settlements { get; } = [];
        public bool Allow { get; init; } = true;

        public Task<bool> ReserveAsync(Guid id, string accountId, string model, decimal reservedUsd,
            decimal monthlyLimitUsd, CancellationToken cancellationToken)
        {
            Reservations.Add((id, accountId, reservedUsd));
            return Task.FromResult(Allow);
        }

        public Task SettleAsync(Guid id, decimal actualUsd, long? inputTokens, long? cachedInputTokens, long? outputTokens,
            CancellationToken cancellationToken)
        {
            Settlements.Add((id, actualUsd));
            return Task.CompletedTask;
        }
    }

    private sealed class UsageLogger : ILogger<ChatGptSearchProvider>
    {
        public List<Dictionary<string, object?>> Events { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "AccountSearchProviderUsage")
                Events.Add(Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state).ToDictionary());
        }
    }

    private sealed class RecordingOpenAiHandler : HttpMessageHandler
    {
        public List<string> Credentials { get; } = [];
        public List<string> Models { get; } = [];
        public List<int?> OutputLimits { get; } = [];
        public List<Guid?> ClientRequestIds { get; } = [];
        public string ServiceTier { get; init; } = "default";
        public bool RejectAccountAlpha { get; init; }
        public object? Usage { get; init; }
        public Action? OnSend { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://api.openai.com/v1/chat/completions", request.RequestUri?.AbsoluteUri);
            Credentials.Add(Assert.IsType<string>(request.Headers.Authorization?.Parameter));
            using var payload = System.Text.Json.JsonDocument.Parse(
                await request.Content!.ReadAsStringAsync(cancellationToken));
            Models.Add(Assert.IsType<string>(payload.RootElement.GetProperty("model").GetString()));
            OutputLimits.Add(payload.RootElement.TryGetProperty("max_completion_tokens", out var limit)
                ? limit.GetInt32()
                : null);
            ClientRequestIds.Add(request.Headers.TryGetValues("X-Client-Request-Id", out var ids)
                ? Guid.Parse(Assert.Single(ids))
                : null);
            OnSend?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (RejectAccountAlpha && Credentials[^1] == "account-alpha")
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    model = Models[^1],
                    service_tier = ServiceTier,
                    usage = Usage,
                    choices = new[] { new { message = new { content = $"Fixture reply {Credentials.Count}." } } }
                })
            };
        }
    }

    private sealed class UnexpectedFallback : IKnowledgeSearchProvider
    {
        public SearchBackendKind Kind => SearchBackendKind.Ollama;

        public Task<KnowledgeSearchResult?> SearchAsync(
            KnowledgeSearchRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Account search cannot use the shared fallback.");
    }
}
