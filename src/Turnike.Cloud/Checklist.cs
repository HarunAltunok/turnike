using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Turnike.Cloud.Data;
using Turnike.Core;

namespace Turnike.Cloud;

/// <summary>Kontrol maddesinin durumu. "Hazır" sayılanlar: tamam veya gerekçesi yazılmış kabul edilen risk.</summary>
public static class CheckStatus
{
    public const string Open = "open";
    public const string Done = "done";
    public const string AcceptedRisk = "accepted_risk";
    public const string NotApplicable = "na";

    public static readonly string[] All = [Open, Done, AcceptedRisk, NotApplicable];
}

/// <summary>Sabit katalog maddesi (Master 19.3, 19.4). <see cref="Auto"/> varsa sistem kendi kanıtını da gösterir.</summary>
public sealed record CheckItem(string Key, string Phase, string Title, string Evidence, string Role, bool Required, string? Auto = null);

/// <summary>Otomatik kontrolün sonucu: geçti mi, neye bakıldı. İnsan onayının yerine geçmez.</summary>
public sealed record AutoCheck(bool Passed, string Detail);

public sealed record CheckView(string Key, string Phase, string Title, string Evidence, string Role, bool Required, string Status,
    string? Note, string? Owner, DateTimeOffset? UpdatedAt, string? UpdatedBy, AutoCheck? Auto);

public sealed record ChecklistView(string ExhibitionId, IReadOnlyList<CheckView> Items, IReadOnlyDictionary<string, PhaseSummary> Phases);

/// <param name="Ready">Gerekli maddelerin hepsi tamam veya gerekçeli kabul edilmiş risk.</param>
public sealed record PhaseSummary(int Total, int Ready, int Open, bool Complete, int AutoFailing);

public sealed record CheckUpdate(string? Status, string? Note, string? Owner);

/// <summary>
/// Etkinlik kontrol listesi: canlı pilot öncesi (Master 19.3), açılıştan önce ve kapanış (19.4). Hiçbir madde belge
/// hazırlandığı için tamamlanmış sayılmaz: otomatik kontroller yalnız kanıt önerir, durumu yetkili kişi işaretler.
/// Gerekli madde açıkken ilgili aşama "hazır değil" görünür.
/// </summary>
public sealed class Checklist(CloudDb db, IOptions<CloudOptions> options, TimeProvider time)
{
    public const string PreLive = "prelive";
    public const string Opening = "opening";
    public const string Closing = "closing";

    public static readonly IReadOnlyList<CheckItem> Catalog =
    [
        // Master 19.3: canlı pilot öncesi.
        new("device", PreLive, "Cihaz uyumu", "Model, sürüm, onaylı bağlantı ve gerçek kabul/ret kaydı", "Üretici ve entegrasyon sorumlusu", true),
        new("lanes", PreLive, "Hatlar ve karar kapsamı", "Kanal haritası ve aynı hak için tek sahip", "Saha sorumlusu", true, "authority"),
        new("shadow", PreLive, "Gölge sonuçları", "Kritik farklar çözüldü, kalanlar açıkça kabul edildi (gölge raporu)", "Ürün ve organizatör", true),
        new("network", PreLive, "Ağ", "Her salondan ve masadan WAN kapalı çalışma kanıtı", "Mekân BT", true),
        new("kiosk", PreLive, "Kiosk", "İnternetsiz yeni kayıt, tekrar ve başka kapıda geçiş", "Kayıt firması", true),
        new("exits", PreLive, "Çıkış", "Bağımsız işletim ve kaçış düzeninin onayı", "Yetkili mekân işletmecisi", true),
        new("privacy", PreLive, "Güvenlik ve KVKK", "Yetki, kayıt kapsamı, saklama ve imha onayı", "Yetkili veri ve teknik sorumlular", true, "retention"),
        new("power", PreLive, "Güç ve kurtarma", "UPS, bağımsız yedek, ana kutu kaybı ve devralma testi", "Saha ve teknik ekip", true, "backup"),
        new("fallback", PreLive, "Eski yola dönüş", "Edge olmadan geri dönüş ve çift kesinti planı", "Eski sistem işletmecisi", true),
        new("success", PreLive, "Başarı ve durdurma", "Ölçüler, sınırlar, müdahale ve telefon zinciri", "Organizatör ve saha lideri", true),

        // Master 19.4: açılıştan önce.
        new("test-ticket", Opening, "Test biletiyle her hat", "Her hatta doğru yön, kabul, ret ve varsa sensör denendi", "Saha sorumlusu", true),
        new("list-version", Opening, "Son liste ve iptal sürümü", "Kutunun uyguladığı sürüm bulutta yayımlanan son sürüm", "Teknik nöbetçi", true, "list"),
        new("backup-time", Opening, "Yedek zamanı", "Son yedek, yedek aralığının iki katından eski değil", "Teknik nöbetçi", true, "backup"),
        new("clock-disk", Opening, "Saat ve disk", "Kutu saati güvenilir, disk alarmı yok", "Teknik nöbetçi", true, "clock-disk"),
        new("kiosk-screen", Opening, "Kiosk ve yerel ekran", "Bağlı kiosk ve görevli ekranı çalışıyor", "Kayıt sorumlusu", true),
        new("fallback-owner", Opening, "Geri dönüş sorumlusu", "Eski yola dönüş kararını verecek kişi ve telefonu belli", "Saha lideri", true),
        new("test-data", Opening, "Deneme verisi ayrıldı", "Test okutmaları gerçek rapordan ayrıldı veya not edildi", "Teknik nöbetçi", false),

        // Master 19.4: kapanış.
        new("entries-closed", Closing, "Yeni giriş kapatıldı, çıkış açık", "Giriş hatları kapatıldı; çıkış düzeni korunuyor", "Saha lideri", true),
        new("queue-empty", Closing, "Kuyruk boş", "Kutuda buluta gönderilmemiş olay yok", "Teknik nöbetçi", true, "queue"),
        new("alarms", Closing, "Açık alarm yok", "Etkinliğe ait açık alarmlar kapandı veya açıklandı", "Teknik nöbetçi", true, "alarms"),
        new("differences", Closing, "Farklar karşılaştırıldı", "Kiosk ve iptal farkları, belirsiz hareketler, manuel kayıtlar", "Teknik nöbetçi ve kayıt sorumlusu", true, "uncertain"),
        new("report", Closing, "Rapor ve kesinti özeti", "Kapanış raporu alındı, kesintiler özetlendi", "Ürün sorumlusu", true),
        new("compliance", Closing, "Uyumluluk notu ve kabul tutanağı", "Organizatörün kabulü alındı", "Organizatör", true),
        new("retention", Closing, "Veriler saklama planına göre", "Silme tarihi ve onaylayan girildi; kutu silme komutu planlandı", "Veri sorumlusu", true, "retention"),
    ];

    public static readonly IReadOnlyDictionary<string, string> PhaseNames = new Dictionary<string, string>
    {
        [PreLive] = "Canlı pilot öncesi",
        [Opening] = "Açılıştan önce",
        [Closing] = "Kapanış",
    };

    public async Task<ChecklistView> GetAsync(string tenantId, string exhibitionId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        if (await t.ScalarAsync("SELECT 1 FROM exhibitions WHERE exhibition_id=$1", ct, exhibitionId) is null)
        {
            throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }

        var stored = new Dictionary<string, (string Status, string? Note, string? Owner, DateTimeOffset At, string? By)>(StringComparer.Ordinal);
        await using (var cmd = t.Command("SELECT item_key, status, note, owner, updated_at, updated_by FROM exhibition_checklist WHERE exhibition_id=$1", exhibitionId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                stored[r.GetString(0)] = (r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetString(5));
            }
        }

        var auto = await AutoChecksAsync(t, exhibitionId, ct);
        var items = Catalog.Select(c =>
        {
            var s = stored.GetValueOrDefault(c.Key);
            return new CheckView(c.Key, c.Phase, c.Title, c.Evidence, c.Role, c.Required, s.Status ?? CheckStatus.Open, s.Note, s.Owner,
                s.Status is null ? null : s.At, s.By, c.Auto is null ? null : auto.GetValueOrDefault(c.Auto));
        }).ToList();
        var phases = PhaseNames.Keys.ToDictionary(p => p, p =>
        {
            var ph = items.Where(i => i.Phase == p).ToList();
            var ready = ph.Count(IsReady);
            var requiredOpen = ph.Count(i => i.Required && !IsReady(i));
            return new PhaseSummary(ph.Count, ready, ph.Count(i => i.Status == CheckStatus.Open), requiredOpen == 0, ph.Count(i => i.Auto is { Passed: false }));
        });
        return new ChecklistView(exhibitionId, items, phases);
    }

    public async Task<ChecklistView> UpdateAsync(string tenantId, string exhibitionId, string key, CheckUpdate u, string actor, CancellationToken ct)
    {
        var item = Catalog.FirstOrDefault(c => c.Key == key) ?? throw new CloudRequestException(404, "Bilinmeyen kontrol maddesi.");
        var status = u.Status?.Trim().ToLowerInvariant();
        if (status is null || !CheckStatus.All.Contains(status))
        {
            throw new CloudRequestException(400, "status: open, done, accepted_risk veya na.");
        }

        var note = string.IsNullOrWhiteSpace(u.Note) ? null : u.Note.Trim()[..Math.Min(u.Note.Trim().Length, 2000)];
        // Kabul edilen risk ve "uygulanmaz" gerekçesiz olamaz; gerekli madde "uygulanmaz" yapılamaz.
        if (status is CheckStatus.AcceptedRisk or CheckStatus.NotApplicable && note is null)
        {
            throw new CloudRequestException(400, "Kabul edilen risk veya 'uygulanmaz' için gerekçe (note) zorunlu.");
        }

        if (status == CheckStatus.NotApplicable && item.Required)
        {
            throw new CloudRequestException(400, "Gerekli madde 'uygulanmaz' yapılamaz; gerekçeli kabul edilen risk olarak işaretleyin.");
        }

        if (status == CheckStatus.Done && note is null && item.Auto is null)
        {
            throw new CloudRequestException(400, "Tamamlanan madde için kanıt (note) yazın: ne denendi, nerede kayıtlı.");
        }

        await using var t = await db.BeginAsync(tenantId, ct);
        await CloudStore.LockExhibitionAsync(t.Connection, t.Transaction, exhibitionId, ct);
        await t.ExecAsync("""
            INSERT INTO exhibition_checklist(tenant_id, exhibition_id, item_key, status, note, owner, updated_at, updated_by)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            ON CONFLICT(exhibition_id, item_key) DO UPDATE SET status=excluded.status, note=excluded.note, owner=excluded.owner,
                updated_at=excluded.updated_at, updated_by=excluded.updated_by
            """, ct, tenantId, exhibitionId, key, status, note, string.IsNullOrWhiteSpace(u.Owner) ? null : u.Owner.Trim(), time.GetUtcNow(), actor);
        await t.CommitAsync(ct);
        return await GetAsync(tenantId, exhibitionId, ct);
    }

    /// <summary>Basılabilir tutanak (Markdown): aşamalar, durum, kanıt, kim/ne zaman ve otomatik kontrol sonuçları.</summary>
    public async Task<string> RecordAsync(string tenantId, string exhibitionId, CancellationToken ct)
    {
        var v = await GetAsync(tenantId, exhibitionId, ct);
        var sb = new StringBuilder();
        sb.AppendLine($"# Etkinlik kontrol tutanağı: {exhibitionId}").AppendLine();
        sb.AppendLine($"Oluşturma: {time.GetUtcNow():yyyy-MM-dd HH:mm} UTC. Durumları yetkili kişiler işaretler; otomatik kontrol yalnız kanıt önerir.").AppendLine();
        foreach (var (phase, name) in PhaseNames)
        {
            var s = v.Phases[phase];
            sb.AppendLine($"## {name}: {(s.Complete ? "hazır" : "HAZIR DEĞİL")} ({s.Ready}/{s.Total})").AppendLine();
            sb.AppendLine("| Kontrol | Sorumlu rol | Durum | Kanıt / gerekçe | Kim, ne zaman | Otomatik |").AppendLine("|---|---|---|---|---|---|");
            foreach (var i in v.Items.Where(i => i.Phase == phase))
            {
                var who = i.UpdatedBy is null ? "" : $"{i.UpdatedBy}, {i.UpdatedAt:yyyy-MM-dd HH:mm}";
                var auto = i.Auto is null ? "" : $"{(i.Auto.Passed ? "geçti" : "KALDI")}: {i.Auto.Detail}";
                sb.AppendLine($"| {i.Title}{(i.Required ? "" : " (isteğe bağlı)")} | {i.Owner ?? i.Role} | {StatusText(i.Status)} | {Cell(i.Note)} | {who} | {Cell(auto)} |");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static bool IsReady(CheckView i) => i.Status is CheckStatus.Done or CheckStatus.NotApplicable
        || (i.Status == CheckStatus.AcceptedRisk && !string.IsNullOrEmpty(i.Note));

    private static string StatusText(string s) => s switch
    {
        CheckStatus.Done => "Tamam",
        CheckStatus.AcceptedRisk => "Kabul edilen risk",
        CheckStatus.NotApplicable => "Uygulanmaz",
        _ => "Açık",
    };

    private static string Cell(string? s) => (s ?? "").Replace("|", "/", StringComparison.Ordinal).ReplaceLineEndings(" ");

    /// <summary>Sistemin kendi verisinden kanıt: kutu sağlık sinyali, liste sürümü, alarmlar, durumlar, saklama kaydı.</summary>
    private async Task<Dictionary<string, AutoCheck>> AutoChecksAsync(TenantTx t, string exhibitionId, CancellationToken ct)
    {
        var mon = options.Value.Monitoring;
        var now = time.GetUtcNow();
        var fresh = TimeSpan.FromSeconds(mon.HeartbeatSeconds * Math.Max(1, mon.MissedHeartbeats));
        var edges = new List<(string EdgeId, DateTimeOffset At, EdgeHeartbeat Hb)>();
        await using (var cmd = t.Command("SELECT edge_id, received_at, payload::text FROM edge_health WHERE exhibition_id=$1 ORDER BY edge_id", exhibitionId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                edges.Add((r.GetString(0), r.GetFieldValue<DateTimeOffset>(1), Json.Deserialize<EdgeHeartbeat>(r.GetString(2))));
            }
        }

        var holder = await t.ScalarAsync("SELECT edge_id || ' (dönem ' || epoch || ')' FROM exhibition_authority WHERE exhibition_id=$1", ct, exhibitionId) as string;
        var latest = await t.ScalarAsync("SELECT MAX(version) FROM list_versions WHERE exhibition_id=$1", ct, exhibitionId) as long?;
        var openAlarms = Convert.ToInt32(await t.ScalarAsync("SELECT count(*) FROM alarms WHERE exhibition_id=$1 AND cleared_at IS NULL", ct, exhibitionId),
            CultureInfo.InvariantCulture);
        var diskAlarms = Convert.ToInt32(await t.ScalarAsync(
            "SELECT count(*) FROM alarms WHERE exhibition_id=$1 AND cleared_at IS NULL AND kind = ANY($2)",
            ct, exhibitionId, new[] { AlarmKinds.DiskLow, AlarmKinds.Storage, AlarmKinds.Clock }), CultureInfo.InvariantCulture);
        var uncertain = Convert.ToInt32(await t.ScalarAsync("SELECT count(*) FROM ticket_state_view WHERE exhibition_id=$1 AND presence='Uncertain'", ct,
            exhibitionId), CultureInfo.InvariantCulture);
        var purgeAfter = await t.ScalarAsync("SELECT purge_after::text || ' · onay: ' || retention_approved_by FROM exhibitions WHERE exhibition_id=$1", ct,
            exhibitionId) as string;

        string Edges(Func<(string EdgeId, DateTimeOffset At, EdgeHeartbeat Hb), string> f) => string.Join("; ", edges.Select(f));
        var none = new AutoCheck(false, "Bu etkinlik için kutudan sağlık sinyali yok.");
        var result = new Dictionary<string, AutoCheck>(StringComparer.Ordinal)
        {
            ["authority"] = holder is null
                ? new AutoCheck(false, "Karar sahibi kutu atanmamış.")
                : new AutoCheck(true, $"Karar sahibi: {holder}."),
            ["list"] = edges.Count == 0 || latest is null ? (latest is null ? new AutoCheck(false, "Yayımlanmış liste yok.") : none)
                : new AutoCheck(edges.All(e => e.Hb.ListVersion == latest && now - e.At <= fresh),
                    $"Son sürüm {latest}. " + Edges(e => $"{e.EdgeId}: {e.Hb.ListVersion}{(now - e.At > fresh ? " (sinyal eski)" : "")}")),
            ["backup"] = edges.Count == 0 ? none
                : new AutoCheck(edges.All(e => e.Hb.BackupEnabled && e.Hb.LastBackupAt is { } b && now - b <= TimeSpan.FromMinutes(2 * Math.Max(1, e.Hb.BackupIntervalMinutes))),
                    Edges(e => !e.Hb.BackupEnabled ? $"{e.EdgeId}: yedek kapalı"
                        : e.Hb.LastBackupAt is { } b ? $"{e.EdgeId}: son yedek {Math.Round((now - b).TotalMinutes)} dk önce" : $"{e.EdgeId}: hiç yedek yok")),
            ["clock-disk"] = edges.Count == 0 ? none
                : new AutoCheck(edges.All(e => e.Hb.ClockTrusted && e.Hb.StorageHealthy) && diskAlarms == 0,
                    Edges(e => $"{e.EdgeId}: saat {(e.Hb.ClockTrusted ? "güvenilir" : "GÜVENİLMEZ")}, disk boş "
                        + (e.Hb.DiskFreeBytes is { } d ? $"{d / (1024 * 1024)} MB" : "bilinmiyor")) + $"; açık saat/disk alarmı {diskAlarms}"),
            ["queue"] = edges.Count == 0 ? none
                : new AutoCheck(edges.All(e => e.Hb.OutboxPending == 0 && now - e.At <= fresh),
                    Edges(e => $"{e.EdgeId}: bekleyen {e.Hb.OutboxPending}{(now - e.At > fresh ? " (sinyal eski, kutu kapalı olabilir)" : "")}")),
            ["alarms"] = new AutoCheck(openAlarms == 0, $"Açık alarm: {openAlarms}."),
            ["uncertain"] = new AutoCheck(uncertain == 0, $"Geçişi belirsiz bilet: {uncertain} (incelenmeli, sayılara karışmaz)."),
            ["retention"] = purgeAfter is null
                ? new AutoCheck(false, "Silme tarihi ve onaylayan girilmemiş.")
                : new AutoCheck(true, $"Silme tarihi {purgeAfter}."),
        };
        return result;
    }
}
