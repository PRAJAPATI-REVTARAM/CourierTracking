using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts;
using CourierTracking.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace CourierTracking.Api.Tracking;

/// <summary>
/// Anonymous hub that pushes public-safe tracking updates. Subscribing reveals nothing about whether a
/// shipment exists: invalid formats are rejected, valid ones are accepted silently.
/// The trusted Web relay (JWT role <see cref="RelayRole"/>) follows many shipments over one connection
/// and is exempt from the per-connection subscription cap.
/// </summary>
[AllowAnonymous]
public sealed class TrackingHub(IOptions<PublicTrackingOptions> options) : Hub<ITrackingClient>
{
    public const string RelayRole = "TrackingRelay";
    private const string SubscriptionsKey = "tracking-subscriptions";

    public async Task Subscribe(string trackingNumber)
    {
        if (!TrackingNumber.TryNormalize(trackingNumber, out var number))
            throw new HubException("Invalid tracking number.");

        var subscriptions = Subscriptions();
        if (subscriptions.Contains(number)) return;

        var isRelay = Context.User?.IsInRole(RelayRole) == true;
        if (!isRelay && subscriptions.Count >= options.Value.MaxSubscriptionsPerConnection)
            throw new HubException("Too many shipments are being followed on this connection.");

        subscriptions.Add(number);
        await Groups.AddToGroupAsync(Context.ConnectionId, TrackingHubContract.GroupName(number));
    }

    public async Task Unsubscribe(string trackingNumber)
    {
        if (!TrackingNumber.TryNormalize(trackingNumber, out var number)) return;
        if (Subscriptions().Remove(number))
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, TrackingHubContract.GroupName(number));
    }

    // Hub invocations on a single connection run sequentially by default, so no locking is required.
    private HashSet<string> Subscriptions()
    {
        if (Context.Items.TryGetValue(SubscriptionsKey, out var existing) && existing is HashSet<string> set) return set;
        var created = new HashSet<string>(StringComparer.Ordinal);
        Context.Items[SubscriptionsKey] = created;
        return created;
    }
}
