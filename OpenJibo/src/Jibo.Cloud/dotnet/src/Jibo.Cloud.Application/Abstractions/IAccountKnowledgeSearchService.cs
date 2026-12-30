namespace Jibo.Cloud.Application.Abstractions;

/// <summary>
/// Executes search on an account's configured provider. The caller supplies the account ID
/// from its authenticated session or an authoritative ownership lookup.
/// </summary>
public interface IAccountKnowledgeSearchService
{
    Task<KnowledgeSearchResult?> SearchForAccountAsync(
        string authenticatedAccountId, string query, CancellationToken cancellationToken = default);
}
