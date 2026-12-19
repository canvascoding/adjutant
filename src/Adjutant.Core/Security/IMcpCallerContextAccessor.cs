using Adjutant.Core.Models;

namespace Adjutant.Core.Security;

/// <summary>Provides the credential scope for the current MCP call.</summary>
public interface IMcpCallerContextAccessor
{
    McpCallerContext Current { get; }
}

/// <param name="UserId">The sign-in email of the credential's owner, or null for a credential without an owner.</param>
/// <param name="CredentialId">The API key ID or OAuth authorization ID, for audit logs.</param>
/// <param name="AllowedAccounts">The accounts that the credential is limited to; empty for all available accounts.</param>
/// <param name="OrganizationId">The caller's organization.</param>
/// <param name="IsInstanceAdmin">
/// True when <paramref name="UserId"/> is an enabled instance administrator. Read when the
/// context is built, from the user store. Only such a user, among users, reaches the legacy
/// shared accounts (see <see cref="CanAccessAccount"/>).
/// </param>
public sealed record McpCallerContext(
    string? UserId,
    string? CredentialId,
    IReadOnlyList<string> AllowedAccounts,
    string OrganizationId = AccountInfo.DefaultOrganizationId,
    bool IsInstanceAdmin = false)
{
    public bool EndSeries { get; init; }
    public bool ContactsDelete { get; init; }
    public bool ContactsWrite { get; init; }
    public bool ContactsRead { get; init; }
    public bool NativeWrites { get; init; }
    public bool ReviewedWrites { get; init; }

    public static McpCallerContext Unrestricted { get; } = new(null, null, []) { IsUnrestricted = true };

    internal bool IsUnrestricted { get; private init; }

    public bool Owns(string? owner, string organizationId) =>
        string.Equals(OrganizationId, organizationId, StringComparison.Ordinal) &&
        string.Equals(UserId, owner, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the caller can reach <paramref name="account"/> at all. An owned account is
    /// reachable only by its owner. An account without an owner (the legacy shared scope) is
    /// reachable only by a caller without a user (a legacy key without an owner, the
    /// <c>ADJUTANT_MCP_KEY</c> key without an owner, an anonymous caller when no key is
    /// required) and by an enabled instance administrator. Other users get the same result as
    /// for an unknown account. The stdio server is unrestricted.
    /// </summary>
    public bool CanAccessAccount(AccountInfo account) =>
        IsUnrestricted || (account.Owner is null
            ? OrganizationId == AccountInfo.DefaultOrganizationId &&
              account.OrganizationId == AccountInfo.DefaultOrganizationId &&
              CanUseLegacyScope
            : Owns(account.Owner, account.OrganizationId));

    /// <summary>True when the caller may use the legacy shared scope (accounts without an owner).</summary>
    public bool CanUseLegacyScope => IsUnrestricted || UserId is null || IsInstanceAdmin;

    public bool AllowsAccount(string accountId) =>
        AllowedAccounts.Count == 0 || AllowedAccounts.Contains(accountId, StringComparer.OrdinalIgnoreCase);
}

internal sealed class UnrestrictedMcpCallerContextAccessor : IMcpCallerContextAccessor
{
    public McpCallerContext Current => McpCallerContext.Unrestricted;
}
