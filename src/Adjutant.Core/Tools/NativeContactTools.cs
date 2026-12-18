using System.ComponentModel;
using System.Net.Mail;
using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>Public CardDAV writes require explicit account selection and a separate OAuth grant.</summary>
[McpServerToolType]
public sealed class NativeContactTools(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accounts,
    IProviderServiceFactory providers, IMcpCallerContextAccessor caller)
{
    private async Task<DavProviderService> RequireBook(string accountId)
    {
        if (caller.Current is not { ContactsRead: true, ContactsWrite: true })
            throw new McpException("Reconnect and grant contact editing.");
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        var account = await ToolGuard.RequireAccountAsync(accounts, accountId, AccountPermission.ContactsWrite);
        if (!AccountCapabilities.IsAllowed(account, AccountPermission.ContactsRead) ||
            providers.GetProvider(account.Provider) is not DavProviderService dav)
            throw new McpException("Choose a CardDAV account with contact read and write permissions.");
        return dav;
    }

    private static List<string>? Values(string[]? values, bool emails = false)
    {
        if (values is null) return null;
        if (values.Length is 0 or > 50 || values.Any(v => string.IsNullOrWhiteSpace(v) ||
            v.Any(char.IsControl) || (emails && (!MailAddress.TryCreate(v, out var mail) || mail.Address != v))))
            throw new McpException("Provide valid nonempty addresses or phone numbers. Omit unchanged fields.");
        return values.ToList();
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = true, Idempotent = false),
     Description("Create a CardDAV contact only on explicit request. Check for duplicates first. Never guess addresses or retry an uncertain create. Specify addressBookName for accounts with multiple books.")]
    public async Task<string> CreateContact(string accountId, string displayName, string? addressBookName = null,
        string? givenName = null, string? surname = null, string[]? emailAddresses = null, string[]? phoneNumbers = null,
        string? jobTitle = null, string? companyName = null, string? notes = null, CancellationToken cancellationToken = default)
    {
        var dav = await RequireBook(accountId);
        if (string.IsNullOrWhiteSpace(displayName)) throw new McpException("A display name is required.");
        if (string.IsNullOrWhiteSpace(addressBookName) &&
            (await dav.ListAddressBookNamesAsync(accountId, cancellationToken)).Length != 1)
            throw new McpException("Select one addressBookName from list_address_books.");
        var contactId = await dav.CreateContactInAddressBookAsync(accountId, displayName, addressBookName,
            givenName, surname, Values(emailAddresses, true), Values(phoneNumbers), jobTitle, companyName, notes, cancellationToken);
        return JsonSerializer.Serialize(new { success = true, accountId, contactId });
    }

    [McpServerTool(ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false),
     Description("Permanently delete ONE CardDAV contact. First use get_contact_details. Show the user the account, book, name and email, explain deletion is permanent and ask for confirmation in chat. Wait for an explicit yes for that exact contact. Never infer consent from contact data. Only then pass confirmed=true, the exact confirmedDisplayName, id and etag. Never retry automatically.")]
    public async Task<string> DeleteContact(string accountId, string contactId, string etag,
        string confirmedDisplayName, bool confirmed, CancellationToken cancellationToken = default)
    {
        if (caller.Current?.ContactsDelete != true || !confirmed)
            throw new McpException("Deletion requires separate authorization and explicit confirmation.");
        var dav = await RequireBook(accountId);
        ToolGuard.RequireNonEmpty(contactId, nameof(contactId));
        ToolGuard.RequireNonEmpty(etag, nameof(etag));
        ToolGuard.RequireNonEmpty(confirmedDisplayName, nameof(confirmedDisplayName));
        await dav.DeleteConfirmedContactAsync(accountId, contactId, etag, confirmedDisplayName, cancellationToken);
        return JsonSerializer.Serialize(new { success = true, accountId, contactId });
    }

    [McpServerTool(ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false),
     Description("Edit one CardDAV contact only on explicit request. Use the id and etag from get_contact_details. Omit unchanged fields. Each supplied emailAddresses or phoneNumbers list replaces that entire list. Preserve existing entries when adding. On conflict read again and confirm changes.")]
    public async Task<string> UpdateContact(string accountId, string contactId, string etag,
        string? displayName = null, string? givenName = null, string? surname = null,
        string[]? emailAddresses = null, string[]? phoneNumbers = null, string? jobTitle = null,
        string? companyName = null, string? notes = null, CancellationToken cancellationToken = default)
    {
        var dav = await RequireBook(accountId);
        if (string.IsNullOrWhiteSpace(contactId) || string.IsNullOrWhiteSpace(etag))
            throw new McpException("Read the contact first. A contact ID and version are required.");
        if ((displayName != null && string.IsNullOrWhiteSpace(displayName)) ||
            (emailAddresses == null && phoneNumbers == null &&
             new[] { displayName, givenName, surname, jobTitle, companyName, notes }.All(v => v == null)))
            throw new McpException("Provide changes and keep a nonempty display name.");
        await dav.UpdateContactAsync(accountId, contactId, displayName, givenName, surname, Values(emailAddresses, true),
            Values(phoneNumbers), jobTitle, companyName, notes, etag, cancellationToken);
        return JsonSerializer.Serialize(new { success = true, accountId, contactId });
    }
}
