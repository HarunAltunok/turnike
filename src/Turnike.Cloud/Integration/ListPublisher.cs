using Microsoft.Extensions.Options;
using Npgsql;
using Turnike.Cloud.Data;

namespace Turnike.Cloud.Integration;

/// <summary>
/// Ertelenmiş liste yayını. Kayıt API'si her değişiklikte tam liste üretmez; etkinliği "yayın bekliyor" olarak işaretler.
/// Bu servis bekleme süresi dolan etkinlikler için tek sürüm yayımlar; böylece saniyede onlarca kayıt tek sürümde
/// birleşir ve her Edge çekişi küçük kalır. Dosya içe aktarma veya iptal gibi başka bir yayın bekleyenleri de kapsar.
/// </summary>
public sealed class ListPublisher(CloudDb db, IOptions<CloudOptions> options, TimeProvider time, ILogger<ListPublisher> log,
    LiveNotifier? live = null) : BackgroundService
{
    private readonly IntegrationOptions _o = options.Value.Integration;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(_o.PublishDelayMs / 2, 100, 1000));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PublishDueAsync(force: false, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or CloudRequestException)
            {
                log.LogWarning(e, "Bekleyen liste yayını başarısız; tekrar denenecek.");
            }

            try
            {
                await Task.Delay(interval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Bekleme süresi dolan (veya <paramref name="force"/> ile hepsi) etkinlikleri yayımlar; yayımlanan sayısını döndürür.</summary>
    public async Task<int> PublishDueAsync(bool force, CancellationToken ct)
    {
        var due = new List<(string Exhibition, string Tenant)>();
        await using (var conn = await db.OpenDirectoryAsync(ct))
        await using (var cmd = new NpgsqlCommand("""
            SELECT exhibition_id, tenant_id FROM exhibition_directory
            WHERE publish_requested_at IS NOT NULL AND ($1 OR publish_requested_at <= now() - $2::interval)
            """, conn))
        {
            cmd.Parameters.AddWithValue(force);
            cmd.Parameters.AddWithValue(TimeSpan.FromMilliseconds(_o.PublishDelayMs));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                due.Add((r.GetString(0), r.GetString(1)));
            }
        }

        var published = 0;
        foreach (var (exhibition, tenant) in due)
        {
            await using var t = await db.BeginAsync(tenant, ct);
            await CloudStore.LockExhibitionAsync(t.Connection, t.Transaction, exhibition, ct);
            // Kilit alındıktan sonra yeniden bakılır: arada başka bir yayın bekleyenleri zaten kapsamış olabilir.
            if (await t.ScalarAsync("SELECT publish_requested_at FROM exhibition_directory WHERE exhibition_id=$1", ct, exhibition) is null)
            {
                continue;
            }

            var version = await CloudStore.NextVersionAsync(t.Connection, t.Transaction, exhibition, ct);
            await CloudStore.PublishAsync(t.Connection, t.Transaction, tenant, exhibition, version, "api", time.GetUtcNow(), ct);
            await t.CommitAsync(ct);
            published++;
            live?.Notify(tenant, exhibition, LiveKinds.List);
            log.LogInformation("API değişiklikleri yayımlandı: {Exhibition} sürüm {Version}", exhibition, version);
        }

        return published;
    }
}
