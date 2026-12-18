namespace Adjutant.Core.Security;

/// <summary>
/// Stores and validates the API keys that guard the MCP and attachment endpoints.
/// </summary>
public interface IMcpKeyStore
{
    /// <summary>
    /// All persisted keys, active and revoked, newest first. Never includes the
    /// environment bootstrap key, which is not persisted and cannot be revoked.
    /// </summary>
    IReadOnlyList<McpApiKey> List();

    /// <summary>Recheck a previously authenticated credential, including a configured bootstrap key.</summary>
    McpApiKey? FindForRevalidation(string id) => List().FirstOrDefault(key => key.Id == id);

    /// <summary>
    /// Mints a new key and persists its hash. The returned secret is the only time the
    /// caller can see it — it is not recoverable from the store afterwards.
    /// </summary>
    /// <param name="label">What the key is for, so it can be told apart when revoking.</param>
    /// <param name="lifetime">How long the key works for, from now; null for a key that never expires.</param>
    /// <param name="allowedAccounts">The allowed account IDs. Null or empty grants access to all accounts available to the owner.</param>
    /// <param name="owner">The owner's sign-in email, or null for the legacy shared scope.</param>
    (McpApiKey Key, string Secret) Create(string label, TimeSpan? lifetime = null, IEnumerable<string>? allowedAccounts = null, string? owner = null);

    /// <summary>
    /// Marks an owned or legacy key revoked. Returns false when the key is unavailable to this caller.
    /// </summary>
    bool Revoke(string id, string? owner = null);

    /// <summary>
    /// Marks any active key revoked, whoever owns it, for an instance administrator who offboards
    /// a user. Returns false when there is no such active key.
    /// </summary>
    bool RevokeAsAdministrator(string id);

    /// <summary>Revokes every active key that <paramref name="owner"/> owns. Returns how many it revoked.</summary>
    int RevokeAllOwnedBy(string owner);

    /// <summary>
    /// Returns the key matching <paramref name="presentedSecret"/>, or null when the
    /// secret is absent, malformed, unknown, revoked, or expired, or when <paramref name="isAllowed"/>
    /// refuses the matching key. Only a key that is returned has its last-use time updated.
    /// </summary>
    /// <param name="presentedSecret">The secret the caller presented.</param>
    /// <param name="isAllowed">
    /// An extra check on the matching key, for example that its owner is still allowed. Null allows every key.
    /// </param>
    McpApiKey? Validate(string? presentedSecret, Func<McpApiKey, bool>? isAllowed = null);

    /// <summary>
    /// True when at least one credential can authenticate — a persisted key that is neither
    /// revoked nor expired, or the environment bootstrap key. Used at startup to decide whether to mint a first key.
    /// </summary>
    bool HasUsableKey { get; }
}
