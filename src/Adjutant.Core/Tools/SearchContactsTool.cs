using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for searching contacts
/// </summary>
[McpServerToolType]
public sealed class SearchContactsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<SearchContactsTool> logger)
{
    [McpServerTool(ReadOnly = true, Destructive = false, OpenWorld = true, Idempotent = true), Description("Search contacts by name, email, or company for specific account or all accounts" + ListPages.Instructions)]
    public async Task<string> SearchContacts(
        [Description("Search query string")] string query,
        [Description("Specific account ID, or omit for all accounts")] string? accountId = null,
        [Description("Contacts per page, default 15, maximum 30")] int count = 15, string? cursor = null)
    {
        logger.LogInformation("Searching contacts: queryLength={QueryLength}, accountId={AccountId}, count={Count}",
            query?.Length ?? 0, accountId, count);

        if (string.IsNullOrWhiteSpace(query))
            throw new McpException("query is required");

        // A failed account is reported here rather than being indistinguishable from one with no data.
        var warnings = new List<object>();

        List<AccountInfo> validAccounts;
        if (string.IsNullOrEmpty(accountId))
        {
            validAccounts = ToolGuard.GetFanOutAccounts(accountRegistry, warnings);
            if (validAccounts.Count > 0)
            {
                // Skip accounts without contact-read permission (and providers with no contacts
                // at all) rather than fanning out into a NotSupportedException.
                validAccounts = ToolGuard.FilterByPermission(
                    validAccounts, AccountPermission.ContactsRead, logger, "search_contacts");
                if (validAccounts.Count == 0)
                    throw ToolGuard.NoPermittedAccounts(AccountPermission.ContactsRead);
            }
        }
        else
        {
            validAccounts = new List<AccountInfo>
            {
                await ToolGuard.RequireAccountAsync(accountRegistry, accountId, AccountPermission.ContactsRead)
            };
        }

        var scope = ListPages.Scope(validAccounts, new { tool = nameof(SearchContacts), accountId, query }, count);
        if (cursor != null) return ListPages.Continue(scope, cursor, count);

        try
        {
            var tasks = validAccounts.Select(async account =>
            {
                try
                {
                    var provider = providerFactory.GetProvider(account!.Provider);
                    var bound = provider is Providers.DavProviderService ? 20001 : 1000;
                    var contacts = (await provider.SearchContactsAsync(account.Id, query, bound, CancellationToken.None)).ToList();
                    if (contacts.Count >= bound)
                        lock (warnings) warnings.Add(new { accountId = account.Id, warning = "Provider limit reached. Narrow the search." });
                    return contacts;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error searching contacts in account {AccountId}", account!.Id);
                    lock (warnings)
                    {
                        warnings.Add(new { accountId = account.Id, error = ToolGuard.DescribeAccountFailure(ex, "contacts") });
                    }
                    return Enumerable.Empty<Contact>();
                }
            });

            var results = await Task.WhenAll(tasks);
            var allContacts = results.SelectMany(c => c)
                .OrderBy(c => c.DisplayName).ThenBy(c => c.AccountId).ThenBy(c => c.Id)
                .ToList();

            return ListPages.Start(scope, "contacts", allContacts.Select(c => new
                {
                    id = c.Id,
                    accountId = c.AccountId,
                    displayName = c.DisplayName,
                    addressBookName = c.AddressBookName,
                    emailAddresses = c.EmailAddresses.Select(e => e.Address),
                    phoneNumbers = c.PhoneNumbers.Select(p => p.Number),
                    companyName = c.CompanyName,
                    jobTitle = c.JobTitle
                }), count, warnings);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in search_contacts tool");
            throw ToolGuard.Failure("search contacts", ex);
        }
    }
}
