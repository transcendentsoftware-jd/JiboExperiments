using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jibo.Cloud.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace Jibo.Cloud.Infrastructure.Search;

public sealed class ChatGptSearchProvider(
    HttpClient httpClient,
    SearchBackendOptions options,
    ILogger<ChatGptSearchProvider> logger,
    AccountSearchBilling? billing = null)
    : IKnowledgeSearchProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ConcurrentDictionary<CacheKey, CacheEntry> _cache = new();
    private static readonly EventId AccountUsageEvent = new(4300, "AccountSearchProviderUsage");

    public SearchBackendKind Kind => SearchBackendKind.ChatGPT;

    /// <summary>Test hook: camera service address used instead of OPENJIBO_JIBO_CAMERA_URL.</summary>
    internal Uri? CameraUrlOverride { get; init; }

    internal const string CameraUnavailableReply =
        "I couldn't get a picture from my camera just now. Try asking me again in a moment.";

    public async Task<KnowledgeSearchResult?> SearchAsync(
        KnowledgeSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.BackendSpec.Kind != SearchBackendKind.ChatGPT ||
            string.IsNullOrWhiteSpace(request.BackendSpec.Credential) ||
            string.IsNullOrWhiteSpace(request.Query))
            return null;

        var endpoint = SearchBackendSettingsResolver.ResolveEndpoint(request.BackendSpec);
        if (string.IsNullOrWhiteSpace(endpoint)) return null;

        var model = SearchBackendSettingsResolver.ResolveModel(request.BackendSpec);

        // "What do you see?": take a fresh photo with Jibo's camera and let the model describe it.
        // Never cached, since the answer depends on the moment.
        // The self-hosted camera setting is server-wide and has no account ownership.
        var cameraUri = request.AccountId is null ? CameraUrlOverride ?? RobotCameraSettings.CameraBaseUri : null;
        if (cameraUri is not null && RobotCameraSettings.IsVisionQuestion(request.Query))
        {
            var photo = await TryTakeCameraPhotoAsync(cameraUri, cancellationToken);
            return photo is null
                ? new KnowledgeSearchResult(CameraUnavailableReply, SearchBackendKind.ChatGPT)
                : await TryCompleteAsync(
                    endpoint,
                    request.BackendSpec.Credential,
                    model,
                    request.Query.Trim(),
                    cancellationToken,
                    photo);
        }

        var credentialDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.BackendSpec.Credential)));
        var cacheKey = new CacheKey(request.AccountId, credentialDigest, model, request.Query.Trim().ToUpperInvariant());
        if (TryGetCachedValue(cacheKey, out var cachedResult))
            return cachedResult;

        var result = await TryCompleteAsync(
            endpoint,
            request.BackendSpec.Credential,
            model,
            request.Query.Trim(),
            cancellationToken,
            accountId: request.AccountId);
        if (result is null)
            return KnowledgeSearchResult.Unavailable(SearchBackendKind.ChatGPT);

        if (result.Outcome == KnowledgeSearchOutcome.BudgetLimitReached)
            return result;

        SetCachedValue(
            cacheKey,
            result,
            result.Outcome == KnowledgeSearchOutcome.Found
                ? options.CacheTtlSeconds
                : options.FailureCacheTtlSeconds);
        return result;
    }

    private async Task<KnowledgeSearchResult?> TryCompleteAsync(
        string endpoint,
        string apiKey,
        string model,
        string prompt,
        CancellationToken cancellationToken,
        byte[]? photo = null,
        string? accountId = null)
    {
        var attempted = false;
        int? statusCode = null;
        var outcome = "request_error";
        JsonElement usage = default;
        string? responseModel = null;
        string? responseTier = null;
        AccountSearchReservation? reservation = null;
        try
        {
            var (systemMessage, userMessage) = JiboKnowledgeSearchPrompts.BuildChatGptMessages(
                prompt,
                options.LlmInstructions);
            if (accountId is not null)
            {
                if (billing is null)
                    return null;

                var budget = await billing.ReserveAsync(accountId, model,
                    Encoding.UTF8.GetByteCount(systemMessage) + Encoding.UTF8.GetByteCount(userMessage),
                    cancellationToken);
                if (budget.LimitReached)
                    return new KnowledgeSearchResult(string.Empty, SearchBackendKind.ChatGPT,
                        KnowledgeSearchOutcome.BudgetLimitReached);
                reservation = budget.Reservation;
                if (reservation is null)
                    return null;
            }
            object userContent = photo is null
                ? userMessage
                : new object[]
                {
                    new
                    {
                        type = "text",
                        text = userMessage + "\n\n(The attached photo was just taken with your own camera. " +
                               "Describe what you see in one to three short spoken sentences.)"
                    },
                    new
                    {
                        type = "image_url",
                        image_url = new
                        {
                            url = $"data:{DetectImageMediaType(photo) ?? "image/jpeg"};base64,{Convert.ToBase64String(photo)}"
                        }
                    }
                };
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            if (reservation is not null)
                httpRequest.Headers.Add("X-Client-Request-Id", reservation.Id.ToString("D"));
            httpRequest.Content = JsonContent.Create(
                new ChatCompletionRequest(
                    model,
                    [
                        new ChatCompletionMessage("system", systemMessage),
                        new ChatCompletionMessage("user", userContent)
                    ], MaxCompletionTokens: reservation?.MaxOutputTokens,
                    ServiceTier: reservation is null ? null : "default"));

            cancellationToken.ThrowIfCancellationRequested();
            attempted = true;
            using var response = await httpClient.SendAsync(httpRequest, cancellationToken);
            statusCode = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                outcome = "http_error";
                logger.LogWarning("ChatGPT lookup failed with status {StatusCode}.", response.StatusCode);
                return KnowledgeSearchResult.Unavailable(SearchBackendKind.ChatGPT);
            }

            outcome = "response_error";
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var parsed = JsonSerializer.Deserialize<ChatCompletionResponse>(body, JsonOptions);
            if (parsed is not null)
            {
                usage = parsed.Usage;
                if (parsed.Model.ValueKind == JsonValueKind.String)
                    responseModel = parsed.Model.GetString();
                if (parsed.ServiceTier.ValueKind == JsonValueKind.String)
                    responseTier = parsed.ServiceTier.GetString();
                outcome = "completed";
            }
            var answerText = KnowledgeSearchResponseFormatter.NormalizeForSpeech(
                parsed?.Choices?.FirstOrDefault()?.Message?.Content ?? string.Empty);
            return string.IsNullOrWhiteSpace(answerText)
                ? KnowledgeSearchResult.NotFound(SearchBackendKind.ChatGPT)
                : new KnowledgeSearchResult(answerText, SearchBackendKind.ChatGPT);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "canceled";
            throw;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("ChatGPT lookup failed for model {Model} ({FailureType}).",
                model, exception.GetType().Name);
            return accountId is not null && reservation is null
                ? null
                : KnowledgeSearchResult.Unavailable(SearchBackendKind.ChatGPT);
        }
        finally
        {
            if (accountId is not null && reservation is not null)
            {
                var input = ReadTokenCount(usage, "prompt_tokens");
                var output = ReadTokenCount(usage, "completion_tokens");
                var cached = ReadCachedInput(usage, input);
                if (attempted)
                    RecordAccountUsage(reservation.Id, accountId, model, responseModel, responseTier, outcome, statusCode,
                        input, cached, output);

                using var settlementDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await billing!.ReconcileAsync(reservation, attempted, responseModel, responseTier, input, cached, output,
                        settlementDeadline.Token);
                }
                catch (Exception exception)
                {
                    logger.LogWarning("Account search settlement {UsageId} could not be confirmed ({FailureType}).",
                        reservation.Id, exception.GetType().Name);
                }
            }
        }
    }

    private static long? ReadCachedInput(JsonElement usage, long? input) =>
        usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("prompt_tokens_details", out var details) &&
        ReadTokenCount(details, "cached_tokens") is { } cached && input is { } totalInput && cached <= totalInput
            ? cached
            : null;

    private void RecordAccountUsage(Guid id, string accountId, string requestedModel, string? responseModel,
        string? responseTier, string outcome, int? statusCode, long? input, long? cachedInput, long? output)
    {
        logger.LogInformation(AccountUsageEvent,
            "Account search provider usage {UsageId} account={AccountId} provider={Provider} requestedModel={RequestedModel} " +
            "responseModel={ResponseModel} tier={ResponseTier} outcome={ProviderOutcome} status={HttpStatusCode} " +
            "inputTokens={InputTokens} cachedInputTokens={CachedInputTokens} outputTokens={OutputTokens}",
            id, accountId, "openai", requestedModel, responseModel, responseTier, outcome, statusCode, input, cachedInput, output);
    }

    private static long? ReadTokenCount(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var tokens) &&
        tokens.ValueKind == JsonValueKind.Number && tokens.TryGetInt64(out var count) && count >= 0
            ? count
            : null;

    // Jibo's media service: POST /media/photo {"camera":1,"type":2,"filters":[]} -> {"id":"..."},
    // then GET /media/photo?id=... returns the JPEG (camera 1 = right, type 2 = snapshot).
    private async Task<byte[]?> TryTakeCameraPhotoAsync(Uri cameraUri, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var takeRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(cameraUri, "/media/photo"))
            {
                Content = new StringContent("""{"camera":1,"type":2,"filters":[]}""", Encoding.UTF8, "application/json")
            };
            using var takeResponse = await httpClient.SendAsync(takeRequest, timeout.Token);
            if (!takeResponse.IsSuccessStatusCode)
            {
                logger.LogWarning("Jibo camera did not take a photo (HTTP {Status}).", (int)takeResponse.StatusCode);
                return null;
            }

            var photoId = ReadPhotoId(await takeResponse.Content.ReadAsStringAsync(timeout.Token));
            if (photoId is null) return null;

            var bytes = await httpClient.GetByteArrayAsync(
                new Uri(cameraUri, "/media/photo?id=" + Uri.EscapeDataString(photoId)),
                timeout.Token);
            if (DetectImageMediaType(bytes) is null) return null;

            logger.LogInformation("Took a photo with Jibo's camera ({Bytes} bytes).", bytes.Length);
            return bytes;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Jibo camera photo failed.");
            return null;
        }
    }

    internal static string? ReadPhotoId(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("id", out var id) &&
                   id.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(id.GetString())
                ? id.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? DetectImageMediaType(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
        if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        return null;
    }

    private bool TryGetCachedValue(CacheKey cacheKey, out KnowledgeSearchResult? result)
    {
        result = null;
        if (!_cache.TryGetValue(cacheKey, out var entry) || entry.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return false;

        result = entry.Result;
        return true;
    }

    private void SetCachedValue(CacheKey cacheKey, KnowledgeSearchResult? result, int ttlSeconds)
    {
        _cache[cacheKey] = new CacheEntry(
            result,
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, ttlSeconds)));
    }

    private readonly record struct CacheKey(string? AccountId, string CredentialDigest, string Model, string Query);

    private sealed record CacheEntry(KnowledgeSearchResult? Result, DateTimeOffset ExpiresAtUtc);

    private sealed record ChatCompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")]
        IReadOnlyList<ChatCompletionMessage> Messages,
        [property: JsonPropertyName("stream")] bool Stream = false,
        [property: JsonPropertyName("max_completion_tokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? MaxCompletionTokens = null,
        [property: JsonPropertyName("service_tier"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? ServiceTier = null);

    private sealed record ChatCompletionMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")]
        object Content);

    private sealed record ChatCompletionResponse(
        [property: JsonPropertyName("model")] JsonElement Model,
        [property: JsonPropertyName("usage")] JsonElement Usage,
        [property: JsonPropertyName("service_tier")] JsonElement ServiceTier,
        [property: JsonPropertyName("choices")]
        IReadOnlyList<ChatCompletionChoice>? Choices);

    private sealed record ChatCompletionChoice(
        [property: JsonPropertyName("message")]
        ChatCompletionResponseMessage? Message);

    // Requests may carry text or text + image parts; responses always carry text.
    private sealed record ChatCompletionResponseMessage(
        [property: JsonPropertyName("role")] string? Role,
        [property: JsonPropertyName("content")]
        string? Content);
}
