using Adjutant.Core.Models;
using Adjutant.Core.Services;
using ModelContextProtocol;

namespace Adjutant.Core.Security;

public sealed record ReviewOrigin(string BaseUrl);

/// <summary>Store the exact proposed resource, never reconstruct a write from a follow-up prompt.</summary>
public sealed class CalendarApprovals(IMcpCallerContextAccessor callers, TimeProvider clock, ReviewOrigin origin)
{
    public sealed record Change(Uri Target, string Calendar, string? Before, string After, string? Etag);
    public sealed record Review(Guid Id, AccountInfo Account, string Credential, Change Change,
        DateTimeOffset Expires, bool Approved = false);

    private readonly Dictionary<Guid, Review> _pending = [];
    private readonly Lock _gate = new();

    private void Prune()
    {
        foreach (var review in _pending.Values.Where(r => r.Expires <= clock.GetUtcNow()).ToArray())
            _pending.Remove(review.Id);
    }

    public (Guid Id, string Url) Request(AccountInfo account, Change change)
    {
        var credential = callers.Current.CredentialId;
        if (!callers.Current.ReviewedWrites || credential is null)
            throw new McpException("Calendar authorization required.");
        if (change.After.Length + (change.Before?.Length ?? 0) > 256_000)
            throw new McpException("Event too large to review.");
        lock (_gate)
        {
            Prune();
            if (_pending.Count >= 64) throw new McpException("Too many pending changes.");
            var id = Guid.NewGuid();
            _pending.Add(id, new(id, account, credential, change, clock.GetUtcNow().AddMinutes(5)));
            return (id, $"{origin.BaseUrl}/admin/ui/calendar-review/{id}");
        }
    }

    public Review? Find(Guid id)
    {
        lock (_gate)
        {
            Prune();
            return _pending.GetValueOrDefault(id);
        }
    }

    public bool Decide(Review item, bool approve)
    {
        lock (_gate)
        {
            Prune();
            if (item.Approved || !ReferenceEquals(_pending.GetValueOrDefault(item.Id), item))
                return false;
            if (approve) _pending[item.Id] = item with { Approved = true };
            else _pending.Remove(item.Id);
            return true;
        }
    }

    public Change Consume(Guid id, AccountInfo account)
    {
        lock (_gate)
        {
            Prune();
            if (!_pending.TryGetValue(id, out var item) || !item.Approved ||
                !callers.Current.ReviewedWrites || callers.Current.CredentialId != item.Credential ||
                !account.HasSameConnection(item.Account) || !AccountActivity.IsActive(account) ||
                !AccountCapabilities.IsAllowed(account, AccountPermission.CalendarWrite) ||
                !AccountCapabilities.IsAllowed(account, AccountPermission.CalendarRead))
                throw new McpException("Calendar change unavailable, expired or not approved for this account.");
            _pending.Remove(id);
            return item.Change;
        }
    }
}
