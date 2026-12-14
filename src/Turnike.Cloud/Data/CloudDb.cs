using System.Data;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Turnike.Cloud.Data;

public sealed class DatabaseOptions
{
    public const string Section = "Cloud:Database";

    /// <summary>
    /// Uygulama rolü adı. Doluysa göçlerden sonra bu role tablo erişimi verilir. Uygulama rolü tablo sahibi,
    /// süper kullanıcı veya BYPASSRLS olmamalıdır (Master 12.1).
    /// </summary>
    public string? AppRole { get; set; }

    /// <summary>true ise uygulama bağlantısı süper kullanıcı, BYPASSRLS veya tablo sahibiyse hizmet başlamaz.</summary>
    public bool RequireLeastPrivilege { get; set; }

    /// <summary>false ise şema göçleri başlangıçta çalışmaz (ayrı bakım adımıyla çalıştırılır).</summary>
    public bool MigrateOnStartup { get; set; } = true;
}

public sealed record DatabasePosture(string User, bool Superuser, bool BypassRls, int OwnedTables)
{
    public bool LeastPrivilege => !Superuser && !BypassRls && OwnedTables == 0;
}

/// <summary>
/// İki bağlantı: uygulama (RLS altında, firma bağlamı her işlemde açıkça kurulur) ve bakım (şema sahibi, yalnız göç).
/// Bakım bağlantısı tanımlı değilse geliştirme kolaylığı için uygulama bağlantısı kullanılır; FORCE ROW LEVEL SECURITY
/// sayesinde tablo sahibi de politikalara tabidir, ama sahip politikayı kapatabileceğinden üretimde ayrı rol gerekir.
/// </summary>
public sealed class CloudDb(NpgsqlDataSource app, MaintenanceDataSource maintenance, IOptions<DatabaseOptions> options, ILogger<CloudDb> log)
{
    public const string TenantSetting = "turnike.tenant_id";

    public NpgsqlDataSource App => app;

    /// <summary>Firma bağlamı kurulmuş işlem. Bağlam işlem sonunda (commit veya rollback) PostgreSQL tarafından silinir.</summary>
    public async Task<TenantTx> BeginAsync(string tenantId, CancellationToken ct, IsolationLevel isolation = IsolationLevel.ReadCommitted)
    {
        if (string.IsNullOrEmpty(tenantId))
        {
            throw new InvalidOperationException("Firma bağlamı olmadan veri işlemi açılamaz.");
        }

        var conn = await app.OpenConnectionAsync(ct);
        try
        {
            var tx = await conn.BeginTransactionAsync(isolation, ct);
            await using (var set = new NpgsqlCommand($"SELECT set_config('{TenantSetting}', $1, true)", conn, tx))
            {
                set.Parameters.AddWithValue(tenantId);
                await set.ExecuteNonQueryAsync(ct);
            }

            return new TenantTx(tenantId, conn, tx);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    /// <summary>Firma bağlamı gerektirmeyen dizin tabloları (firma, kullanıcı, oturum, cihaz) için bağlantı.</summary>
    public ValueTask<NpgsqlConnection> OpenDirectoryAsync(CancellationToken ct) => app.OpenConnectionAsync(ct);

    public async Task MigrateAsync(CancellationToken ct)
    {
        await using var conn = await maintenance.Source.OpenConnectionAsync(ct);
        await Migrations.ApplyAsync(conn, options.Value.AppRole, log, ct);
    }

    public async Task<DatabasePosture> CheckPostureAsync(CancellationToken ct)
    {
        await using var conn = await app.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT current_user, r.rolsuper, r.rolbypassrls,
                   (SELECT count(*) FROM pg_tables WHERE schemaname='public' AND tableowner=current_user)::int
            FROM pg_roles r WHERE r.rolname = current_user
            """, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var posture = new DatabasePosture(r.GetString(0), r.GetBoolean(1), r.GetBoolean(2), r.GetInt32(3));
        if (!posture.LeastPrivilege)
        {
            var msg = $"Uygulama veritabanı rolü '{posture.User}' en az yetkili değil (süper={posture.Superuser}, " +
                      $"bypassrls={posture.BypassRls}, sahip olduğu tablo={posture.OwnedTables}). Firma izolasyonu tek başına RLS'ye güvenemez.";
            if (options.Value.RequireLeastPrivilege)
            {
                throw new InvalidOperationException(msg);
            }

            log.LogWarning("{Message}", msg);
        }

        return posture;
    }
}

/// <summary>Bakım (göç) bağlantısını uygulama bağlantısından ayırt etmek için sarmalayıcı.</summary>
public sealed class MaintenanceDataSource(NpgsqlDataSource source)
{
    public NpgsqlDataSource Source => source;
}

public sealed class TenantTx(string tenantId, NpgsqlConnection conn, NpgsqlTransaction tx) : IAsyncDisposable
{
    public string TenantId => tenantId;

    public NpgsqlConnection Connection => conn;

    public NpgsqlTransaction Transaction => tx;

    public NpgsqlCommand Command(string sql, params object?[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var a in args)
        {
            cmd.Parameters.AddWithValue(a ?? DBNull.Value);
        }

        return cmd;
    }

    public async Task<int> ExecAsync(string sql, CancellationToken ct, params object?[] args)
    {
        await using var cmd = Command(sql, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<object?> ScalarAsync(string sql, CancellationToken ct, params object?[] args)
    {
        await using var cmd = Command(sql, args);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is DBNull ? null : v;
    }

    public async Task<T?> ScalarAsync<T>(string sql, CancellationToken ct, params object?[] args)
    {
        var v = await ScalarAsync(sql, ct, args);
        return v is null ? default : (T)v;
    }

    public Task CommitAsync(CancellationToken ct) => tx.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await tx.DisposeAsync();
        await conn.DisposeAsync();
    }
}
