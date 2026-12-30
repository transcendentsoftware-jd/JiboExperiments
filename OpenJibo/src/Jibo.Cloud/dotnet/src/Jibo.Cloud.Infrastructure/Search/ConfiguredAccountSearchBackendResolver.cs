using Jibo.Cloud.Application.Abstractions;
using Microsoft.Extensions.Configuration;

namespace Jibo.Cloud.Infrastructure.Search;

internal sealed class ConfiguredAccountSearchBackendResolver(IConfiguration? searchConfiguration)
    : IAccountSearchBackendResolver
{
    public SearchBackendSpec? Resolve(string authenticatedAccountId)
    {
        if (GetAccountProfile(authenticatedAccountId) is not { } profile)
            return null;

        if (!string.Equals(profile["Backend"], "ChatGPT", StringComparison.OrdinalIgnoreCase) ||
            profile["CredentialRef"] is not { } credentialRef || !IsConfigurationKey(credentialRef))
            return null;

        // References are relative to the server's search credential store. Never use a
        // caller-supplied path, endpoint, or the process-wide provider credential here.
        var credential = searchConfiguration?.GetSection("Credentials")[credentialRef]?.Trim();
        if (string.IsNullOrWhiteSpace(credential) || credential.Any(char.IsWhiteSpace) || credential.Any(char.IsControl))
            return null;

        return new SearchBackendSpec(SearchBackendKind.ChatGPT, credential, profile["Model"]);
    }

    public bool IsRobotVoiceEnabled(string authenticatedAccountId) =>
        bool.TryParse(GetAccountProfile(authenticatedAccountId)?["RobotVoiceEnabled"], out var enabled) && enabled;

    private IConfigurationSection? GetAccountProfile(string authenticatedAccountId) =>
        IsConfigurationKey(authenticatedAccountId) && !authenticatedAccountId.Any(char.IsAsciiLetterUpper)
            ? searchConfiguration?.GetSection("Accounts").GetSection(authenticatedAccountId)
            : null;

    private static bool IsConfigurationKey(string? value) =>
        value is { Length: > 0 and <= 128 } &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');
}
