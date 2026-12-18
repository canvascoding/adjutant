using System.ComponentModel;
using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>Report the restricted HTTP tool set in account capabilities.</summary>
public sealed class ReadOnlyAccess(Security.IMcpCallerContextAccessor? caller = null)
{
    internal bool CanWriteContacts => CanReadContacts && caller?.Current.ContactsWrite == true;
    internal bool CanReadContacts => caller?.Current.ContactsRead == true;
    internal bool CanWrite => caller?.Current is { ReviewedWrites: true } or { NativeWrites: true };
}

/// <summary>
/// MCP tool for listing the enabled accounts
/// </summary>
[McpServerToolType]
public sealed class ListAccountsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    ILogger<ListAccountsTool> logger,
    Security.MailApprovals? approvals = null, ReadOnlyAccess? readOnly = null)
{
    private bool CanWrite => readOnly?.CanWrite == true;
    private static bool Dav(AccountInfo a) => a.Provider.ToLowerInvariant() is "dav" or "caldav";
    private bool CanEditContacts(AccountInfo a) => readOnly is null ||
        (readOnly.CanWriteContacts && a.Permissions.ContactsRead && a.Provider.ToLowerInvariant() is "dav" or "carddav" or "caldav");
    private bool CanEditCalendar(AccountInfo a) => CanWrite && Dav(a) && a.Permissions.CalendarRead;

    [McpServerTool(ReadOnly = true, Destructive = false, OpenWorld = false, Idempotent = true), Description("List the enabled accounts with their capabilities and permissions. Disabled accounts are left out unless includeDisabled is true; they are never queried by tools that fan out over all accounts. Returns accountId, provider, displayName, domains, enabled, capabilities (calendar, email, contacts), and permissions (emailRead, emailDraft, emailSend, calendarRead, calendarWrite, contactsRead, contactsWrite) for each. Permissions are what the account actually allows — a false value means every tool needing it will be refused for that account, so pick an account whose permissions cover the operation. Use the accountId values when calling other tools to scope operations to a specific account. An account with emailDraft true and emailSend false wants drafts for the user to review (create_draft, create_response_draft) instead of send_email.")]
    public async Task<string> ListAccounts(
        [Description("Also list disabled accounts (default false), e.g. to explain why an account the user expects is missing. Each entry's enabled field tells them apart, and its status field says why an account is off: disabled (by its owner), disabledByAdministrator, providerUnavailable or ownerDisabled.")] bool includeDisabled = false)
    {
        logger.LogInformation("Listing accounts: includeDisabled={IncludeDisabled}", includeDisabled);

        try
        {
            // Enabled accounts by default: a disabled account is not part of any fan-out, so
            // listing it unasked would invite the caller to pick an account that is switched off.
            var accounts = includeDisabled
                ? await accountRegistry.GetAllAccountsAsync()
                : accountRegistry.GetEnabledAccounts();

            var response = new
            {
                accounts = accounts.Select(a => new
                {
                    accountId = a.Id,
                    provider = a.Provider,
                    senderAddress = Sender(a),
                    displayName = a.DisplayName,
                    domains = a.Domains,
                    enabled = AccountActivity.IsActive(a),
                    status = AccountActivity.Describe(AccountActivity.Check(a)),
                    capabilities = AccountCapabilities.GetCapabilities(a)
                        .Where(c => readOnly is null || c.Name != "contacts" || (readOnly.CanReadContacts && a.Permissions.ContactsRead))
                        .Select(c => new { name = c.Name, readOnly = c.ReadOnly || (readOnly is not null && (c.Name == "contacts" ? !CanEditContacts(a) : !CanWrite)) ||
                            (approvals is not null && c.Name == "calendar" && !CanEditCalendar(a)) ||
                            (CanWrite && c.Name == "email" && Sender(a) is null) }),
                    permissions = Describe(AccountCapabilities.GetEffectivePermissions(a), a)
                })
            };

            return JsonSerializer.Serialize(response, new JsonSerializerOptions
            {
                WriteIndented = true
            });
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error listing accounts");
            throw ToolGuard.Failure("list accounts", ex);
        }
    }

    private static string? Sender(AccountInfo account)
    {
        if (account.Provider.ToLowerInvariant() is not ("imap" or "imap-smtp")) return null;
        var address = Providers.ImapProviderService.SenderAddress(account);
        return address.Contains('@') ? address : null;
    }

    private object Describe(AccountPermissions permissions, AccountInfo account) => new
    {
        emailRead = permissions.EmailRead,
        emailDraft = (readOnly is null || (CanWrite && Sender(account) is not null)) && permissions.EmailDraft,
        emailSend = (readOnly is null || CanWrite) && permissions.EmailSend && (approvals is null || Sender(account) is not null),
        calendarRead = permissions.CalendarRead,
        calendarWrite = permissions.CalendarWrite && (approvals is null || CanEditCalendar(account)),
        contactsRead = (readOnly is null || readOnly.CanReadContacts) && permissions.ContactsRead,
        contactsWrite = CanEditContacts(account) && permissions.ContactsWrite
    };
}
