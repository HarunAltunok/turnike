using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Turnike.Cloud.Security;

namespace Turnike.Cloud;

/// <summary>
/// Canlı bildirim (Master 6.4, K06): yalnız "şu etkinlikte şu tür değişiklik oldu" der; ekran veriyi HTTPS ile yeniden
/// çeker. Bildirim kaçarsa ekran periyodik kontrol ve yeniden bağlanmada eksiği kapatır. Grup adı firmayı da taşır
/// (Master 12.1 "SignalR grupları da aynı kapsamı taşır").
/// </summary>
[Authorize(Policy = Policies.Viewer)]
public sealed class LiveHub(IdentityStore identity) : Hub
{
    public const string Path = "/hubs/live";

    public static string Group(string tenantId, string exhibitionId) => $"ex:{tenantId}:{exhibitionId}";

    /// <summary>Etkinliği izlemeye başlar. Başka firmanın etkinliği "bulunamadı" ile reddedilir.</summary>
    public async Task Watch(string exhibitionId)
    {
        var caller = Caller.From(Context.User!);
        string tenant;
        try
        {
            tenant = await caller.TenantForExhibitionAsync(identity, exhibitionId, Context.ConnectionAborted);
        }
        catch (CloudRequestException)
        {
            throw new HubException("Etkinlik bulunamadı.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, Group(tenant, exhibitionId), Context.ConnectionAborted);
    }

    public async Task Unwatch(string exhibitionId)
    {
        var caller = Caller.From(Context.User!);
        var tenant = caller.IsPlatform ? await identity.ExhibitionTenantAsync(exhibitionId, Context.ConnectionAborted) : caller.TenantId;
        if (tenant is not null)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(tenant, exhibitionId), Context.ConnectionAborted);
        }
    }
}

/// <summary>
/// Kutu kanalı (Master 6.4 "Cloud ↔ Edge: HTTPS + SignalR"). Edge kendi etkinliğini izler; bulut liste veya yetki
/// değişince "changed" der, Edge HTTPS ile hemen eşitler. Bildirim yalnız haberdir: kaçarsa periyodik eşitleme aynı
/// sonuca varır, bağlantı yeniden kurulunca Edge ayrıca bir eşitleme turu yapar. Yalnız kutu kimliği (mTLS veya
/// geliştirme anahtarı) bağlanabilir; kutu yalnız kendi firmasının etkinliğini izleyebilir.
/// </summary>
[Authorize(Policy = Policies.Edge)]
public sealed class EdgeHub(IdentityStore identity) : Hub
{
    public const string Path = "/hubs/edge";

    public static string Group(string tenantId, string exhibitionId) => $"edge:{tenantId}:{exhibitionId}";

    public async Task Watch(string exhibitionId)
    {
        var caller = Caller.From(Context.User!);
        var tenant = await identity.ExhibitionTenantAsync(exhibitionId, Context.ConnectionAborted);
        if (tenant is null || tenant != caller.TenantId)
        {
            throw new HubException("Etkinlik bulunamadı.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, Group(tenant, exhibitionId), Context.ConnectionAborted);
    }
}

public static class LiveKinds
{
    public const string Events = "events";
    public const string List = "list";
    public const string Tickets = "tickets";
    public const string Reviews = "reviews";
    public const string Authority = "authority";
    public const string Alarms = "alarms";
}

/// <summary>
/// Bildirimleri etkinlik başına kısa pencerede birleştirir (yoğun saatte saniyede yüzlerce olay tek bildirim olur).
/// Gönderim hatası işlemi etkilemez.
/// </summary>
public sealed class LiveNotifier(IHubContext<LiveHub> hub, IHubContext<EdgeHub> edges, ILogger<LiveNotifier> log, MqttBridge? mqtt = null)
{
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);

    private readonly ConcurrentDictionary<string, PendingGroup> _pending = new(StringComparer.Ordinal);

    public void Notify(string tenantId, string exhibitionId, string kind)
    {
        var group = LiveHub.Group(tenantId, exhibitionId);
        var p = _pending.GetOrAdd(group, _ => new PendingGroup());
        bool schedule;
        lock (p)
        {
            p.Kinds.Add(kind);
            schedule = !p.Scheduled;
            p.Scheduled = true;
        }

        if (schedule)
        {
            _ = FlushLaterAsync(group, tenantId, exhibitionId, p);
        }
    }

    private async Task FlushLaterAsync(string group, string tenantId, string exhibitionId, PendingGroup p)
    {
        await Task.Delay(Window).ConfigureAwait(false);
        string[] kinds;
        lock (p)
        {
            kinds = [.. p.Kinds.Order(StringComparer.Ordinal)];
            p.Kinds.Clear();
            p.Scheduled = false;
        }

        try
        {
            await hub.Clients.Group(group).SendAsync("changed", new { exhibitionId, kinds, at = DateTimeOffset.UtcNow }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            log.LogDebug(e, "Canlı bildirim gönderilemedi ({Group}).", group);
        }

        // Kutulara da haber ver: yalnız eşitlemeyi tetikleyen türler. Olay kabulü kutunun kendi işidir.
        var forEdges = kinds.Where(k => k is LiveKinds.List or LiveKinds.Authority).ToArray();
        if (forEdges.Length > 0)
        {
            try
            {
                await edges.Clients.Group(EdgeHub.Group(tenantId, exhibitionId))
                    .SendAsync("changed", new { exhibitionId, kinds = forEdges, at = DateTimeOffset.UtcNow }).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log.LogDebug(e, "Kutu bildirimi gönderilemedi ({Group}).", group);
            }
        }

        // İsteğe bağlı ikinci yol: MQTT açıksa aynı haber aracı üzerinden de gider.
        if (mqtt is { Enabled: true } && forEdges.Length > 0)
        {
            try
            {
                await mqtt.NotifyChangedAsync(tenantId, exhibitionId, forEdges).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log.LogDebug(e, "MQTT bildirimi gönderilemedi ({Group}).", group);
            }
        }
    }

    private sealed class PendingGroup
    {
        public HashSet<string> Kinds { get; } = new(StringComparer.Ordinal);

        public bool Scheduled { get; set; }
    }
}
