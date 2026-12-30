using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Domain.Models;
using Microsoft.AspNetCore.Http.Features;

namespace Jibo.Cloud.Api.Hosting;

internal static class StagingCredentialProofEndpoint
{
    private const string Section = "OpenJibo:StagingCredentialProof:";
    private static readonly string[] SignedFields =
        ["Authorization", "Host", "X-Amz-Content-Sha256", "X-Amz-Date", "X-Amz-Target"];

    internal static bool IsProofRequest(HttpRequest request) =>
        request.Headers["X-Amz-Target"].Any(value =>
            string.Equals(value, StagingCredentialProof.Target, StringComparison.OrdinalIgnoreCase));

    internal static async Task HandleAsync(HttpContext context, CancellationToken cancellationToken,
        bool isolated = false)
    {
        var request = context.Request;
        var services = context.RequestServices;
        var config = services.GetRequiredService<IConfiguration>();
        var expectedHost = isolated ? StagingCredentialProof.IsolatedHost : StagingCredentialProof.Host;
        // Container Apps terminates TLS at the isolated app's ingress. The app
        // must use HTTPS-only ingress and expose no extra target ports.
        var secureTransport = request.IsHttps || (isolated &&
            Environment.GetEnvironmentVariable("CONTAINER_APP_NAME") == "openjibo-royal-proof" &&
            request.Headers["X-Forwarded-Proto"] is { Count: 1 } proto && proto[0] == "https");
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        if (!bool.TryParse(config[Section + "Enabled"], out var enabled) || !enabled ||
            !string.Equals(config["OpenJibo:Deployment:Mode"], "managed", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(request.Host.Value, expectedHost, StringComparison.OrdinalIgnoreCase) ||
            !secureTransport || !HttpMethods.IsPost(request.Method) ||
            context.Features.Get<IHttpRequestFeature>()?.RawTarget != "/" ||
            request.ContentLength != StagingCredentialProof.ChallengeLength ||
            !long.TryParse(config[Section + "ExpiresUnixSeconds"], out var expires))
            return;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in SignedFields)
        {
            var values = request.Headers[name];
            if (values.Count != 1 || values[0] is not { Length: > 0 and <= 1024 } value) return;
            headers.Add(name, value);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var replay = services.GetService<IHubTokenReplayAdmissionStore>();
            if (replay is null) return;
            var body = new byte[StagingCredentialProof.ChallengeLength];
            await request.Body.ReadExactlyAsync(body, deadline.Token);
            var proof = new StagingCredentialProof(services.GetRequiredService<AwsSigV4RequestVerifier>(),
                services.GetRequiredService<RuntimePairingCredentialEvidenceKey>(), replay, TimeProvider.System);
            var result = await proof.VerifyAsync(new ProtocolEnvelope
            {
                Method = request.Method,
                Path = "/",
                HostName = expectedHost,
                Headers = headers,
                BodyBytes = body
            }, config[Section + "ChallengeDigest"], config[Section + "ExpectedBinding"], expires, deadline.Token);
            if (result is null) return;
            deadline.Token.ThrowIfCancellationRequested();
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(result, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The operator must discard the window if the nonce was consumed without a receipt.
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
        catch (Exception ex) when (ex is IOException or Npgsql.NpgsqlException or InvalidOperationException or ArgumentException)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
    }
}
