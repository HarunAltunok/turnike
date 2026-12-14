using System.Globalization;
using Microsoft.Data.Sqlite;
using Turnike.Core;

namespace Turnike.Edge.Recovery;

public sealed record RestoreRequest(
    string BackupPath,
    string TargetDatabasePath,
    string NewEdgeId,
    string? KeyPath = null,
    int? Epoch = null,
    bool OldOwnerIsolatedConfirmed = false,
    bool Force = false);

public sealed record RestoreResult(
    string TargetDatabasePath,
    string FromEdgeId,
    int FromEpoch,
    string NewEdgeId,
    int NewEpoch,
    BackupContents Contents,
    string? ReplacedFile);

/// <summary>
/// Soğuk yedekle devralma (Master 15.3). Kopya doğrulanır, yeni kutunun kimliği ve daha yüksek bir yetki dönemi
/// yazılır. Eski olaylar özgün kimlikleriyle gönderim kuyruğunda kalır; yeni kararlar yeni akışa yazılır. Eski
/// sahibin ayrıldığı yetkili görevlice onaylanmadan geri yükleme yapılmaz. Son yedekten sonraki boşluk
/// onaylanana kadar kesin tekrar engeli askıya alınır.
/// </summary>
public static class Restore
{
    public static RestoreResult Run(RestoreRequest r, TimeProvider time)
    {
        if (!r.OldOwnerIsolatedConfirmed)
        {
            throw new InvalidOperationException(
                "Eski kutunun karar yolunun kesildiği doğrulanmadan devralınmaz (Master 15.3 adım 4). Doğruladıysanız --confirm-old-isolated verin.");
        }

        Turnike.Core.Security.DeviceCertificates.ValidateEdgeId(r.NewEdgeId);
        if (!File.Exists(r.BackupPath))
        {
            throw new FileNotFoundException("Yedek bulunamadı.", r.BackupPath);
        }

        var manifestPath = Path.ChangeExtension(r.BackupPath, ".json");
        BackupManifest? manifest = File.Exists(manifestPath) ? Json.Deserialize<BackupManifest>(File.ReadAllText(manifestPath)) : null;
        if (manifest is not null && !string.Equals(manifest.Sha256, BackupInspector.Sha256Of(r.BackupPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Yedek dosyası özetle eşleşmiyor (bozulmuş veya değiştirilmiş).");
        }

        var work = Path.Combine(Path.GetTempPath(), "turnike-restore-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            if (BackupCrypto.IsEncrypted(r.BackupPath))
            {
                if (r.KeyPath is null)
                {
                    throw new InvalidOperationException("Yedek şifreli; --key gerekli.");
                }

                BackupCrypto.Decrypt(r.BackupPath, work, BackupCrypto.LoadKey(r.KeyPath));
            }
            else
            {
                File.Copy(r.BackupPath, work);
            }

            var contents = BackupInspector.Inspect(work);
            if (!string.Equals(contents.QuickCheck, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Yedek bütünlük kontrolünden geçmedi: " + contents.QuickCheck);
            }

            if (contents.EdgeId is null || contents.ExhibitionId is null)
            {
                throw new InvalidDataException("Yedekte kutu veya etkinlik kimliği yok.");
            }

            var newEpoch = Math.Max(contents.Epoch + 1, r.Epoch ?? 0);
            string? replaced = null;
            var target = Path.GetFullPath(r.TargetDatabasePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (File.Exists(target) || File.Exists(target + "-wal"))
            {
                if (!r.Force)
                {
                    throw new IOException($"{target} zaten var. Mevcut veritabanını korumak için durduruldu (--force ile kenara alınır).");
                }

                replaced = target + ".replaced-" + time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                File.Move(target, replaced);
                foreach (var side in new[] { "-wal", "-shm" })
                {
                    if (File.Exists(target + side))
                    {
                        File.Move(target + side, replaced + side);
                    }
                }
            }

            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = work, Pooling = false }.ToString()))
            {
                conn.Open();
                using var tx = conn.BeginTransaction();
                void Meta(string key, string? value)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    if (value is null)
                    {
                        cmd.CommandText = "DELETE FROM meta WHERE key=$k";
                    }
                    else
                    {
                        cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
                        cmd.Parameters.AddWithValue("$v", value);
                    }

                    cmd.Parameters.AddWithValue("$k", key);
                    cmd.ExecuteNonQuery();
                }

                Meta("edge_id", r.NewEdgeId);
                Meta("epoch", newEpoch.ToString(CultureInfo.InvariantCulture));
                Meta("fence", null);
                Meta("takeover_from", $"{contents.EdgeId}:{contents.Epoch}");
                Meta("takeover_at", time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
                Meta("gap_unresolved", "1");
                tx.Commit();
            }

            File.Copy(work, target);
            return new RestoreResult(target, contents.EdgeId, contents.Epoch, r.NewEdgeId, newEpoch, BackupInspector.Inspect(target), replaced);
        }
        finally
        {
            if (File.Exists(work))
            {
                File.Delete(work);
            }
        }
    }
}
