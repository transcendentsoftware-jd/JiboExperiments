using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Infrastructure.Persistence;
using Npgsql;

namespace Jibo.Cloud.Api.Hosting;

internal static class IsolatedStagingCredentialProofHost
{
    private const string Section = "OpenJibo:StagingCredentialProof:";

    internal static bool IsRequested(IConfiguration config) =>
        config.GetValue<bool>(Section + "RunIsolated");

    internal static async Task RunAsync(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        if (!string.Equals(config["OpenJibo:Deployment:Mode"], "managed", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The isolated staging proof host requires managed mode.");

        var registryOptions = config.GetSection(TrustedProtocolCredentialRegistryOptions.SectionName)
            .Get<TrustedProtocolCredentialRegistryOptions>();
        if (registryOptions is not { Enabled: true, Credentials.Count: 1 })
            throw new InvalidOperationException("The isolated staging proof host requires one trusted credential.");

        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.AddSingleton(_ => RuntimePairingCredentialEvidenceKey.Create(
            config.GetSection(RuntimePairingCredentialEvidenceOptions.SectionName)
                .Get<RuntimePairingCredentialEvidenceOptions>() ?? new()));
        builder.Services.AddSingleton(sp =>
        {
            var registry = new TrustedProtocolCredentialRegistry(registryOptions,
                sp.GetRequiredService<RuntimePairingCredentialEvidenceKey>());
            if (!registry.IsReady)
                throw new InvalidOperationException("The isolated staging proof registry is unavailable.");
            return new AwsSigV4RequestVerifier(new InMemoryCloudStateStore(), trustedCredentials: registry);
        });
        var replayConnection = ReadReplayConnection(config);
        builder.Services.AddSingleton<IHubTokenReplayAdmissionStore>(_ =>
            new PostgreSqlHubTokenReplayAdmissionStore(replayConnection));

        var app = builder.Build();
        _ = app.Services.GetRequiredService<AwsSigV4RequestVerifier>();
        _ = app.Services.GetRequiredService<IHubTokenReplayAdmissionStore>();
        app.MapGet("/health", () => Results.Json(new { ok = true, service = "OpenJibo isolated staging credential proof" }));
        app.MapPost("/", (HttpContext context) => StagingCredentialProofEndpoint.IsProofRequest(context.Request)
            ? StagingCredentialProofEndpoint.HandleAsync(context, context.RequestAborted, isolated: true)
            : Results.NotFound().ExecuteAsync(context));
        await app.RunAsync();
    }

    private static string ReadReplayConnection(IConfiguration config)
    {
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(config[Section + "ReplayConnectionString"] ?? "");
            if (connection.Host == "psql-openjibo-managed-gepetg3y.postgres.database.azure.com" &&
                connection.Port == 5432 && connection.Database == "openjibo_royal_proof" &&
                connection.Username == "openjibo_royal_staging_replay" && connection.SslMode == SslMode.VerifyFull &&
                !string.IsNullOrWhiteSpace(connection.Password))
                return connection.ConnectionString;
        }
        catch (ArgumentException)
        {
            // Do not surface connection-string parse details.
        }
        throw new InvalidOperationException("The isolated proof host requires Royal's staging replay database and role.");
    }
}
