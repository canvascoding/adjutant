using System.ComponentModel;
using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for moving multiple emails to a folder in a single batch operation
/// </summary>
[McpServerToolType]
public sealed class BulkMoveEmailsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<BulkMoveEmailsTool> logger)
{
    private static readonly SemaphoreSlim Throttle = new(10);
    private const int MaxBatchSize = 50;

    [McpServerTool(ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false), Description("Move multiple emails to a folder or apply labels in a single batch operation. More efficient than calling move_email repeatedly.")]
    public async Task<string> BulkMoveEmails(
        [Description("Array of emails to move, each with 'accountId' and 'emailId'. Maximum 50 items. Obtain values from get_emails or search_emails.")] BulkEmailItem[] items,
        [Description("Destination for all emails: 'archive', 'inbox', 'trash', 'spam', 'drafts' (Microsoft, IMAP), 'sentitems' (Microsoft, IMAP), or a custom folder ID (Microsoft), label ID (Google) or folder name (IMAP). Aliases: 'deleteditems'='trash', 'junkemail'='spam'.")] string destination)
    {
        logger.LogInformation("Bulk moving emails to {Destination}", destination);

        ToolGuard.RequireNonEmpty(destination, nameof(destination));

        if (items == null || items.Length == 0)
            throw new McpException("items array must not be empty");

        if (items.Length > MaxBatchSize)
            throw new McpException($"Batch size {items.Length} exceeds maximum of {MaxBatchSize}");

        // Validate all items have required fields
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.AccountId) || string.IsNullOrEmpty(item.EmailId))
                throw new McpException("Each item must have 'accountId' and 'emailId' fields");
        }

        try
        {
            // Resolve accounts once per unique accountId
            var accounts = await ToolGuard.ResolveBulkAccountsAsync(accountRegistry, items);

            var results = await Task.WhenAll(items.Select(async item =>
            {
                await Throttle.WaitAsync();
                try
                {
                    var (account, error) = accounts[item.AccountId];
                    if (account is null)
                        return new BulkResultItem(item.EmailId, item.AccountId, false, error);

                    var provider = providerFactory.GetProvider(account.Provider);
                    var newEmailId = await provider.MoveEmailAsync(item.AccountId, item.EmailId, destination, CancellationToken.None);
                    return new BulkResultItem(item.EmailId, item.AccountId, true, null, newEmailId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error moving email {EmailId} in account {AccountId}", item.EmailId, item.AccountId);
                    return new BulkResultItem(item.EmailId, item.AccountId, false, ToolGuard.DescribeItemFailure("move email", ex));
                }
                finally
                {
                    Throttle.Release();
                }
            }));

            var succeeded = results.Count(r => r.Success);
            var failed = results.Count(r => !r.Success);

            logger.LogInformation("Bulk move to '{Destination}' complete: {Succeeded} succeeded, {Failed} failed out of {Total}",
                destination, succeeded, failed, results.Length);

            return JsonSerializer.Serialize(new
            {
                totalRequested = results.Length,
                succeeded,
                failed,
                destination,
                results = results.Select(r => new { r.EmailId, r.AccountId, r.Success, r.NewEmailId, error = r.Error })
            }, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in bulk_move_emails tool");
            throw ToolGuard.Failure("bulk move emails", ex);
        }
    }

    /// <param name="NewEmailId">The message's ID after the move (null when unknown or on failure).</param>
    private sealed record BulkResultItem(
        string EmailId, string AccountId, bool Success, string? Error, string? NewEmailId = null);
}
