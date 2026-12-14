using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Turnike.Core;

namespace Turnike.Edge.Recovery;

public sealed class BackupOptions
{
    /// <summary>
    /// Yedek dizini. Ana disk kaybolduğunda da erişilebilen ayrı bir ortam olmalı (ör. USB bellek, ikinci disk).
    /// Boşsa otomatik yedek kapalıdır. Ağ paylaşımı kullanılabilir; canlı veritabanı oraya konmaz.
    /// </summary>
    public string? Directory { get; set; }

    /// <summary>Otomatik yedek aralığı. RPO bu süre artı yedek süresi kadardır (Master 15.3 "Ölçülecek iki kayıp").</summary>
    public int IntervalMinutes { get; set; } = 5;

    /// <summary>Saklanacak en fazla yedek sayısı; eskiler silinir.</summary>
    public int Keep { get; set; } = 48;

    /// <summary>32 baytlık base64 anahtar dosyası (turnike-tool backup keygen). Doluysa yedek AES-256-GCM ile şifrelenir.</summary>
    public string? EncryptionKeyPath { get; set; }
}

/// <summary>Yedeğin yanında duran, geri yüklemeden önce okunabilen özet (Master 15.3 adım 3).</summary>
public sealed record BackupManifest(
    int Format,
    string FileName,
    bool Encrypted,
    long Bytes,
    string Sha256,
    DateTimeOffset CreatedAt,
    BackupContents Contents);

public sealed record BackupContents(
    string? EdgeId,
    int Epoch,
    string? ExhibitionId,
    long ListVersion,
    string? ListDigest,
    int Tickets,
    int KioskTickets,
    int States,
    int OpenGrants,
    long OutboxMaxSeq,
    int OutboxPending,
    DateTimeOffset? LastEventAt,
    string QuickCheck);

public sealed record BackupStatus(
    bool Enabled,
    DateTimeOffset? LastSuccessAt,
    string? LastFile,
    long? LastBytes,
    DateTimeOffset? LastAttemptAt,
    string? LastError,
    int ConsecutiveFailures,
    int IntervalMinutes);

public static class BackupInspector
{
    /// <summary>Düz SQLite yedeğini salt okunur açar: bütünlük kontrolü ve içerik özeti.</summary>
    public static BackupContents Inspect(string dbPath)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        conn.Open();
        string Scalar(string sql) => Convert.ToString(Exec(conn, sql), CultureInfo.InvariantCulture) ?? "";
        var check = Scalar("PRAGMA quick_check");
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT key, value FROM meta";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                meta[r.GetString(0)] = r.GetString(1);
            }
        }

        var lastEvent = Exec(conn, "SELECT MAX(occurred_ms) FROM outbox");
        return new BackupContents(
            meta.GetValueOrDefault("edge_id"),
            meta.TryGetValue("epoch", out var e) ? int.Parse(e, CultureInfo.InvariantCulture) : 0,
            meta.GetValueOrDefault("exhibition_id"),
            meta.TryGetValue("list_version", out var v) ? long.Parse(v, CultureInfo.InvariantCulture) : 0,
            meta.GetValueOrDefault("list_digest"),
            Convert.ToInt32(Exec(conn, "SELECT count(*) FROM tickets"), CultureInfo.InvariantCulture),
            Convert.ToInt32(Exec(conn, "SELECT count(*) FROM tickets WHERE source='Kiosk'"), CultureInfo.InvariantCulture),
            Convert.ToInt32(Exec(conn, "SELECT count(*) FROM ticket_state"), CultureInfo.InvariantCulture),
            Convert.ToInt32(Exec(conn, "SELECT count(*) FROM grants WHERE status='pending'"), CultureInfo.InvariantCulture),
            Convert.ToInt64(Exec(conn, "SELECT COALESCE(MAX(seq),0) FROM outbox"), CultureInfo.InvariantCulture),
            Convert.ToInt32(Exec(conn, "SELECT count(*) FROM outbox WHERE status=0"), CultureInfo.InvariantCulture),
            lastEvent is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null,
            check);
    }

    public static string Sha256Of(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static object? Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }
}

/// <summary>
/// Tutarlı, doğrulanmış ve isteğe bağlı şifreli yedek üretir (Master 15.3 adım 2–3). Kopya SQLite yedekleme
/// API'siyle ayrı okuyucu bağlantıdan alınır; kararlar beklemez. Kopya açılıp sınanmadan yedek "başarılı" sayılmaz.
/// </summary>
public sealed class BackupManager(EdgeStore store, IOptions<EdgeOptions> options, TimeProvider time, ILogger<BackupManager> log)
{
    private readonly SemaphoreSlim _single = new(1, 1);
    private BackupStatus _status = new(!string.IsNullOrEmpty(options.Value.Backup.Directory), null, null, null, null, null, 0,
        options.Value.Backup.IntervalMinutes);

    public BackupStatus Status => _status;

    public async Task<BackupManifest> RunOnceAsync(string? directory = null, CancellationToken ct = default)
    {
        var o = options.Value;
        var dir = directory ?? o.Backup.Directory
            ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(o.DatabasePath))!, "backup");
        await _single.WaitAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var tmp = Path.Combine(dir, $".tmp-{Guid.NewGuid():N}.db");
        try
        {
            Directory.CreateDirectory(dir);
            store.BackupTo(tmp);
            var contents = BackupInspector.Inspect(tmp);
            if (!string.Equals(contents.QuickCheck, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Yedek kopyası bütünlük kontrolünden geçmedi: " + contents.QuickCheck);
            }

            var stamp = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
            var baseName = $"edge-{o.EdgeId}-{o.ExhibitionId}-{stamp}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}";
            var encrypted = !string.IsNullOrEmpty(o.Backup.EncryptionKeyPath);
            var final = Path.Combine(dir, baseName + (encrypted ? ".tkb" : ".db"));
            if (encrypted)
            {
                BackupCrypto.Encrypt(tmp, final, BackupCrypto.LoadKey(o.Backup.EncryptionKeyPath!));
                File.Delete(tmp);
            }
            else
            {
                File.Move(tmp, final);
            }

            var manifest = new BackupManifest(1, Path.GetFileName(final), encrypted, new FileInfo(final).Length,
                BackupInspector.Sha256Of(final), now, contents);
            var manifestPath = Path.Combine(dir, baseName + ".json");
            var manifestTmp = manifestPath + ".tmp";
            await File.WriteAllTextAsync(manifestTmp, Json.Serialize(manifest), ct).ConfigureAwait(false);
            File.Move(manifestTmp, manifestPath, overwrite: true);
            Prune(dir, o.EdgeId, o.ExhibitionId, Math.Max(1, o.Backup.Keep));
            _status = _status with
            {
                LastSuccessAt = now,
                LastFile = final,
                LastBytes = manifest.Bytes,
                LastAttemptAt = now,
                LastError = null,
                ConsecutiveFailures = 0,
            };
            return manifest;
        }
        catch (Exception e) when (e is IOException or SqliteException or UnauthorizedAccessException or CryptographicException)
        {
            _status = _status with { LastAttemptAt = now, LastError = e.Message, ConsecutiveFailures = _status.ConsecutiveFailures + 1 };
            log.LogError(e, "Yedek alınamadı ({Failures}. ardışık)", _status.ConsecutiveFailures);
            throw;
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }

            _single.Release();
        }
    }

    private void Prune(string dir, string edgeId, string exhibitionId, int keep)
    {
        var manifests = Directory.GetFiles(dir, $"edge-{edgeId}-{exhibitionId}-*.json")
            .OrderByDescending(f => f, StringComparer.Ordinal)
            .Skip(keep);
        foreach (var m in manifests)
        {
            var stem = Path.Combine(dir, Path.GetFileNameWithoutExtension(m));
            foreach (var f in new[] { stem + ".db", stem + ".tkb", m })
            {
                try
                {
                    File.Delete(f);
                }
                catch (IOException e)
                {
                    log.LogWarning("Eski yedek silinemedi {File}: {Error}", f, e.Message);
                }
            }
        }
    }
}

/// <summary>Belirlenen aralıkla otomatik yedek. Hata kapı kararlarını etkilemez; durum ekranda görünür.</summary>
public sealed class BackupService(BackupManager manager, IOptions<EdgeOptions> options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value.Backup;
        if (string.IsNullOrEmpty(o.Directory) || o.IntervalMinutes <= 0)
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(o.IntervalMinutes);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await manager.RunOnceAsync(ct: stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SqliteException or UnauthorizedAccessException or CryptographicException)
            {
                // Durumda raporlandı; bir sonraki aralıkta tekrar denenir.
            }

            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
