using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Turnike.Core.Messaging;
using Turnike.Cloud.Security;

namespace Turnike.Cloud;

public sealed record EdgeTelemetryDto(string EdgeId, bool? Online, DateTimeOffset? OnlineChangedAt, DateTimeOffset? ReceivedAt, JsonElement? Telemetry);

/// <summary>
/// Son telemetri, bellekte. Kalıcı kayıt değildir: kutunun asıl verisi (olaylar, liste durumu) HTTPS ile gelir ve
/// veritabanındadır. Birden fazla bulut örneğinde her örnek kendi aboneliğinden aynı görünümü kurar.
/// </summary>
public sealed class TelemetryStore(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Entry> _edges = new(StringComparer.Ordinal);

    public void Telemetry(string tenantId, string edgeId, JsonElement payload) =>
        _edges.AddOrUpdate(edgeId, _ => new Entry(tenantId) { Payload = payload, ReceivedAt = time.GetUtcNow() },
            (_, e) => e with { TenantId = tenantId, Payload = payload, ReceivedAt = time.GetUtcNow() });

    public void Online(string tenantId, string edgeId, bool online) =>
        _edges.AddOrUpdate(edgeId, _ => new Entry(tenantId) { Online = online, OnlineChangedAt = time.GetUtcNow() },
            (_, e) => e with { TenantId = tenantId, Online = online, OnlineChangedAt = time.GetUtcNow() });

    public List<EdgeTelemetryDto> ForTenant(string tenantId) =>
        [.. _edges.Where(kv => kv.Value.TenantId == tenantId).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new EdgeTelemetryDto(kv.Key, kv.Value.Online, kv.Value.OnlineChangedAt, kv.Value.ReceivedAt, kv.Value.Payload))];

    private sealed record Entry(string TenantId)
    {
        public bool? Online { get; init; }

        public DateTimeOffset? OnlineChangedAt { get; init; }

        public DateTimeOffset? ReceivedAt { get; init; }

        public JsonElement? Payload { get; init; }
    }
}

/// <summary>
/// Bulutun MQTT ucu. Değişiklik bildirimlerini Edge'lere iletir, Edge konularını dinler. Konudaki firma ile kutunun
/// kayıtlı firması tutmazsa mesaj atılır (aracı ACL'sine ek savunma).
/// </summary>
public sealed class MqttBridge(IOptions<CloudOptions> options, IdentityStore identity, TelemetryStore telemetry, TimeProvider time,
    ILogger<MqttBridge> log) : BackgroundService
{
    private readonly MqttOptions _o = options.Value.Mqtt;
    private readonly ConcurrentDictionary<string, (string? Tenant, DateTimeOffset At)> _edgeTenants = new(StringComparer.Ordinal);
    private MqttLink? _link;
    private long _rejected;

    public bool Enabled => _o.Enabled;

    public bool Connected => _link?.Connected ?? false;

    public long Rejected => Interlocked.Read(ref _rejected);

    /// <summary>Etkinlikte değişiklik oldu: o etkinliğin kutuları HTTPS ile eşitlesin. Bağlı değilse sessizce geçer.</summary>
    public Task NotifyChangedAsync(string tenantId, string exhibitionId, IReadOnlyList<string> kinds) =>
        _link is { Connected: true } l
            ? l.PublishJsonAsync(MqttTopics.Changed(tenantId, exhibitionId), new { exhibitionId, kinds, at = time.GetUtcNow() }, false, CancellationToken.None)
            : Task.FromResult(false);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_o.Enabled)
        {
            return;
        }

        await using var link = new MqttLink(_o, $"turnike-cloud-{Environment.MachineName}-{Environment.ProcessId}", log, [MqttTopics.AllEdges], OnMessageAsync);
        _link = link;
        await link.RunAsync(stoppingToken);
    }

    internal async Task OnMessageAsync(string topic, byte[] payload)
    {
        if (!MqttTopics.TryParseEdge(topic, out var tenant, out var edgeId, out var kind))
        {
            return;
        }

        if (await EdgeTenantAsync(edgeId) != tenant)
        {
            Interlocked.Increment(ref _rejected);
            log.LogWarning("MQTT: {Edge} kutusu {Tenant} firmasına kayıtlı değil; mesaj atıldı ({Topic}).", edgeId, tenant, topic);
            return;
        }

        using var doc = JsonDocument.Parse(payload);
        switch (kind)
        {
            case "telemetry" when doc.RootElement.ValueKind == JsonValueKind.Object:
                telemetry.Telemetry(tenant, edgeId, doc.RootElement.Clone());
                break;
            case "online":
                var online = doc.RootElement.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.Object when doc.RootElement.TryGetProperty("online", out var o) => o.ValueKind == JsonValueKind.True,
                    _ => false,
                };
                telemetry.Online(tenant, edgeId, online);
                break;
        }
    }

    private async Task<string?> EdgeTenantAsync(string edgeId)
    {
        var now = time.GetUtcNow();
        if (_edgeTenants.TryGetValue(edgeId, out var c) && now - c.At < TimeSpan.FromSeconds(60))
        {
            return c.Tenant;
        }

        var edge = (await identity.EdgesAsync(null, CancellationToken.None)).FirstOrDefault(e => e.EdgeId == edgeId && !e.Revoked);
        _edgeTenants[edgeId] = (edge?.TenantId, now);
        return edge?.TenantId;
    }
}
