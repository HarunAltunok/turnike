using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Npgsql;
using Turnike.Cloud.Data;
using Turnike.Core.Security;

namespace Turnike.Cloud.Security;

public sealed record EdgeIdentity(string EdgeId, string TenantId, string Method);

public sealed record UserDto(Guid UserId, string? TenantId, string Username, string DisplayName, string Role, bool Disabled,
    DateTimeOffset? LockedUntil, DateTimeOffset CreatedAt);

public sealed record SessionUser(Guid UserId, string? TenantId, string Username, string DisplayName, string Role, DateTimeOffset ExpiresAt);

public sealed record LoginResult(string Token, DateTimeOffset ExpiresAt, SessionUser User);

public sealed record TenantDto(string TenantId, string Name, DateTimeOffset CreatedAt, bool Disabled);

public sealed record EdgeDto(string EdgeId, string TenantId, string Name, bool Revoked, DateTimeOffset CreatedAt,
    IReadOnlyList<EdgeCertificateDto> Certificates);

public sealed record AuditEntryDto(long Id, string Actor, string Action, string? Target, string? Detail, string? ClientIp, DateTimeOffset At);

public sealed record EdgeCertificateDto(string Thumbprint, string Subject, DateTimeOffset NotBefore, DateTimeOffset NotAfter, bool Revoked);

public sealed record CreateUserRequest(string Username, string DisplayName, string Password, string Role, string? TenantId = null);

public sealed record RegisterEdgeRequest(string EdgeId, string TenantId, string? Name = null, string? CertificatePem = null);

/// <summary>
/// Kimlik dizini: firmalar, kullanıcılar, oturumlar ve cihazlar (Master 12.1–12.2). Bu tablolar ziyaretçi verisi
/// taşımaz ve firma bağlamı kurulmadan önce okunur; firma sınırı burada uygulama kodunda, veri tablolarında ayrıca
/// RLS ile korunur. Parolalar PBKDF2 özetiyle, oturum ve API anahtarları SHA-256 özetiyle saklanır.
/// </summary>
public sealed class IdentityStore(CloudDb db, IOptions<CloudOptions> options, TimeProvider time, ILogger<IdentityStore> log)
{
    private readonly CloudOptions _o = options.Value;

    // ------------------------------------------------------------ Firma

    public async Task CreateTenantAsync(string tenantId, string name, CancellationToken ct)
    {
        Require(IsSlug(tenantId), "tenantId 1-64 karakter; harf, rakam, '-', '_' veya '.' olmalı.");
        Require(!string.IsNullOrWhiteSpace(name), "name zorunlu.");
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("INSERT INTO tenants(tenant_id, name) VALUES($1,$2) ON CONFLICT(tenant_id) DO NOTHING", conn);
        cmd.Parameters.AddWithValue(tenantId);
        cmd.Parameters.AddWithValue(name);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<TenantDto>> TenantsAsync(string? only, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "SELECT tenant_id, name, created_at, disabled_at IS NOT NULL FROM tenants WHERE $1::text IS NULL OR tenant_id=$1 ORDER BY tenant_id", conn);
        cmd.Parameters.AddWithValue((object?)only ?? DBNull.Value);
        var list = new List<TenantDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TenantDto(r.GetString(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2), r.GetBoolean(3)));
        }

        return list;
    }

    /// <summary>Etkinliğin firması (dizinden). Etkinlik yoksa null.</summary>
    public async Task<string?> ExhibitionTenantAsync(string exhibitionId, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT tenant_id FROM exhibition_directory WHERE exhibition_id=$1", conn);
        cmd.Parameters.AddWithValue(exhibitionId);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    // ------------------------------------------------------------ Kullanıcı

    public async Task<UserDto> CreateUserAsync(CreateUserRequest r, CancellationToken ct)
    {
        Require(Roles.IsKnown(r.Role), "Bilinmeyen rol.");
        Require((r.Role == Roles.PlatformAdmin) == (r.TenantId is null), "Platform yöneticisi firmasız, diğer roller firmalı olmalı.");
        Require(!string.IsNullOrWhiteSpace(r.Username) && r.Username.Length <= 100 && r.Username.Trim() == r.Username, "Geçersiz kullanıcı adı.");
        CheckPasswordPolicy(r.Password, r.Username);
        var id = Guid.CreateVersion7();
        var hash = PasswordHasher.Hash(r.Password, _o.Sessions.PasswordIterations);
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO users(user_id, tenant_id, username, display_name, password_hash, role) VALUES($1,$2,$3,$4,$5,$6)
            RETURNING created_at
            """, conn);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue((object?)r.TenantId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(r.Username);
        cmd.Parameters.AddWithValue(string.IsNullOrWhiteSpace(r.DisplayName) ? r.Username : r.DisplayName);
        cmd.Parameters.AddWithValue(hash);
        cmd.Parameters.AddWithValue(r.Role);
        try
        {
            var created = (DateTime)(await cmd.ExecuteScalarAsync(ct))!;
            return new UserDto(id, r.TenantId, r.Username, r.DisplayName, r.Role, false, null, new DateTimeOffset(created, TimeSpan.Zero));
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new CloudRequestException(409, "Kullanıcı adı kullanımda.");
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new CloudRequestException(400, "Firma bulunamadı.");
        }
    }

    public async Task<List<UserDto>> UsersAsync(string? tenantId, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT user_id, tenant_id, username, display_name, role, disabled_at IS NOT NULL, locked_until, created_at
            FROM users WHERE ($1::text IS NULL AND tenant_id IS NULL) OR tenant_id = $1 ORDER BY username
            """, conn);
        cmd.Parameters.AddWithValue((object?)tenantId ?? DBNull.Value);
        var list = new List<UserDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new UserDto(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6), r.GetFieldValue<DateTimeOffset>(7)));
        }

        return list;
    }

    public async Task<UserDto?> FindUserAsync(Guid userId, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT user_id, tenant_id, username, display_name, role, disabled_at IS NOT NULL, locked_until, created_at FROM users WHERE user_id=$1
            """, conn);
        cmd.Parameters.AddWithValue(userId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new UserDto(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6), r.GetFieldValue<DateTimeOffset>(7))
            : null;
    }

    /// <summary>Devre dışı bırakma bütün oturumları da kapatır.</summary>
    public async Task SetDisabledAsync(Guid userId, bool disabled, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand(
            "UPDATE users SET disabled_at = CASE WHEN $2 THEN COALESCE(disabled_at, $3) ELSE NULL END, failed_attempts=0, locked_until=NULL WHERE user_id=$1", conn, tx))
        {
            cmd.Parameters.AddWithValue(userId);
            cmd.Parameters.AddWithValue(disabled);
            cmd.Parameters.AddWithValue(time.GetUtcNow());
            if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            {
                throw new CloudRequestException(404, "Kullanıcı bulunamadı.");
            }
        }

        if (disabled)
        {
            await RevokeSessionsAsync(conn, tx, userId, ct);
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>Parolayı değiştirir ve kullanıcının bütün oturumlarını kapatır.</summary>
    public async Task SetPasswordAsync(Guid userId, string password, CancellationToken ct)
    {
        var user = await FindUserAsync(userId, ct) ?? throw new CloudRequestException(404, "Kullanıcı bulunamadı.");
        CheckPasswordPolicy(password, user.Username);
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand(
            "UPDATE users SET password_hash=$2, password_changed_at=$3, failed_attempts=0, locked_until=NULL WHERE user_id=$1", conn, tx))
        {
            cmd.Parameters.AddWithValue(userId);
            cmd.Parameters.AddWithValue(PasswordHasher.Hash(password, _o.Sessions.PasswordIterations));
            cmd.Parameters.AddWithValue(time.GetUtcNow());
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await RevokeSessionsAsync(conn, tx, userId, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<bool> VerifyPasswordAsync(Guid userId, string password, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT password_hash FROM users WHERE user_id=$1", conn);
        cmd.Parameters.AddWithValue(userId);
        return PasswordHasher.Verify(password, await cmd.ExecuteScalarAsync(ct) as string);
    }

    // ------------------------------------------------------------ Oturum

    /// <summary>
    /// Giriş. Bilinmeyen kullanıcı ve yanlış parola aynı yanıtı ve yaklaşık aynı süreyi alır. Ardışık başarısız
    /// denemeler hesabı kısa süre kilitler (IP başına hız sınırı ayrıca uç noktada uygulanır).
    /// </summary>
    public async Task<LoginResult?> LoginAsync(string username, string password, string? clientIp, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        Guid id;
        string? tenantId;
        string name, display, role, hash;
        int failed;
        DateTimeOffset? lockedUntil;
        bool disabled, tenantDisabled;
        await using (var cmd = new NpgsqlCommand("""
            SELECT u.user_id, u.tenant_id, u.username, u.display_name, u.role, u.password_hash, u.failed_attempts, u.locked_until,
                   u.disabled_at IS NOT NULL, COALESCE(t.disabled_at IS NOT NULL, false)
            FROM users u LEFT JOIN tenants t ON t.tenant_id = u.tenant_id
            WHERE lower(u.username) = lower($1) FOR UPDATE OF u
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue(username ?? "");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
            {
                PasswordHasher.BurnEquivalentTime(_o.Sessions.PasswordIterations);
                return null;
            }

            id = r.GetGuid(0);
            tenantId = r.IsDBNull(1) ? null : r.GetString(1);
            name = r.GetString(2);
            display = r.GetString(3);
            role = r.GetString(4);
            hash = r.GetString(5);
            failed = r.GetInt32(6);
            lockedUntil = r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7);
            disabled = r.GetBoolean(8);
            tenantDisabled = r.GetBoolean(9);
        }

        var locked = lockedUntil > now;
        var ok = PasswordHasher.Verify(password ?? "", hash) && !locked && !disabled && !tenantDisabled;
        if (!ok)
        {
            if (!locked)
            {
                failed++;
                var lockNow = failed >= _o.Sessions.MaxFailedLogins;
                await using var upd = new NpgsqlCommand("UPDATE users SET failed_attempts=$2, locked_until=$3 WHERE user_id=$1", conn, tx);
                upd.Parameters.AddWithValue(id);
                upd.Parameters.AddWithValue(lockNow ? 0 : failed);
                upd.Parameters.AddWithValue(lockNow ? now.AddMinutes(_o.Sessions.LockoutMinutes) : DBNull.Value);
                await upd.ExecuteNonQueryAsync(ct);
                if (lockNow)
                {
                    log.LogWarning("Kullanıcı {User} ardışık başarısız girişler nedeniyle {Minutes} dk kilitlendi.", name, _o.Sessions.LockoutMinutes);
                }
            }

            await tx.CommitAsync(ct);
            return null;
        }

        if (PasswordHasher.NeedsRehash(hash, _o.Sessions.PasswordIterations))
        {
            await using var re = new NpgsqlCommand("UPDATE users SET password_hash=$2 WHERE user_id=$1", conn, tx);
            re.Parameters.AddWithValue(id);
            re.Parameters.AddWithValue(PasswordHasher.Hash(password!, _o.Sessions.PasswordIterations));
            await re.ExecuteNonQueryAsync(ct);
        }

        var token = Secrets.NewToken();
        var expires = now.AddHours(_o.Sessions.LifetimeHours);
        await using (var reset = new NpgsqlCommand("UPDATE users SET failed_attempts=0, locked_until=NULL WHERE user_id=$1", conn, tx))
        {
            reset.Parameters.AddWithValue(id);
            await reset.ExecuteNonQueryAsync(ct);
        }

        await using (var ins = new NpgsqlCommand(
            "INSERT INTO sessions(token_hash, user_id, created_at, expires_at, last_seen, client_ip) VALUES($2,$1,$3,$4,$3,$5)", conn, tx))
        {
            ins.Parameters.AddWithValue(id);
            ins.Parameters.AddWithValue(Secrets.HashToken(token));
            ins.Parameters.AddWithValue(now);
            ins.Parameters.AddWithValue(expires);
            ins.Parameters.AddWithValue((object?)clientIp ?? DBNull.Value);
            await ins.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new LoginResult(token, expires, new SessionUser(id, tenantId, name, display, role, expires));
    }

    /// <summary>Geçerli oturumu çözer; boşta kalma süresini aşan, süresi dolan, iptal edilen veya kullanıcısı kapatılan oturum null.</summary>
    public async Task<SessionUser?> ValidateSessionAsync(string token, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE sessions s SET last_seen = $2
            FROM users u LEFT JOIN tenants t ON t.tenant_id = u.tenant_id
            WHERE s.token_hash = $1 AND u.user_id = s.user_id
              AND s.revoked_at IS NULL AND s.expires_at > $2 AND s.last_seen > $3
              AND u.disabled_at IS NULL AND (t.tenant_id IS NULL OR t.disabled_at IS NULL)
            RETURNING u.user_id, u.tenant_id, u.username, u.display_name, u.role, s.expires_at
            """, conn);
        cmd.Parameters.AddWithValue(Secrets.HashToken(token));
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(now.AddMinutes(-_o.Sessions.IdleMinutes));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new SessionUser(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetFieldValue<DateTimeOffset>(5))
            : null;
    }

    public async Task LogoutAsync(string token, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("UPDATE sessions SET revoked_at=$2 WHERE token_hash=$1 AND revoked_at IS NULL", conn);
        cmd.Parameters.AddWithValue(Secrets.HashToken(token));
        cmd.Parameters.AddWithValue(time.GetUtcNow());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Hiç platform yöneticisi yoksa yapılandırmadaki ilk yöneticiyi oluşturur.</summary>
    public async Task EnsureBootstrapAdminAsync(CancellationToken ct)
    {
        var b = _o.Bootstrap;
        if (string.IsNullOrEmpty(b.AdminUsername) || string.IsNullOrEmpty(b.AdminPassword))
        {
            return;
        }

        await using (var conn = await db.OpenDirectoryAsync(ct))
        await using (var cmd = new NpgsqlCommand("SELECT count(*) FROM users WHERE role='platform_admin'", conn))
        {
            if ((long)(await cmd.ExecuteScalarAsync(ct))! > 0)
            {
                return;
            }
        }

        await CreateUserAsync(new CreateUserRequest(b.AdminUsername, "Platform yöneticisi", b.AdminPassword, Roles.PlatformAdmin), ct);
        log.LogWarning("İlk platform yöneticisi '{User}' yapılandırmadan oluşturuldu. Parolayı değiştirin ve Bootstrap ayarını kaldırın.", b.AdminUsername);
    }

    // ------------------------------------------------------------ Cihaz

    public async Task<EdgeDto> RegisterEdgeAsync(RegisterEdgeRequest r, CancellationToken ct)
    {
        try
        {
            DeviceCertificates.ValidateEdgeId(r.EdgeId);
        }
        catch (ArgumentException e)
        {
            throw new CloudRequestException(400, e.Message);
        }

        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO edges(edge_id, tenant_id, name) VALUES($1,$2,$3)
            ON CONFLICT(edge_id) DO NOTHING
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue(r.EdgeId);
            cmd.Parameters.AddWithValue(r.TenantId);
            cmd.Parameters.AddWithValue(r.Name ?? r.EdgeId);
            try
            {
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                throw new CloudRequestException(400, "Firma bulunamadı.");
            }
        }

        await using (var chk = new NpgsqlCommand("SELECT tenant_id FROM edges WHERE edge_id=$1", conn, tx))
        {
            chk.Parameters.AddWithValue(r.EdgeId);
            if ((string)(await chk.ExecuteScalarAsync(ct))! != r.TenantId)
            {
                // Kiralık kutu başka firmaya geçecekse önce kapatılır ve yeni kimlikle kaydedilir (Master 12.1).
                throw new CloudRequestException(409, "Edge başka bir firmaya kayıtlı.");
            }
        }

        if (!string.IsNullOrWhiteSpace(r.CertificatePem))
        {
            await AddCertificateAsync(conn, tx, r.EdgeId, r.CertificatePem, ct);
        }

        await tx.CommitAsync(ct);
        return (await EdgesAsync(r.TenantId, ct)).First(e => e.EdgeId == r.EdgeId);
    }

    public async Task AddCertificateAsync(string edgeId, string certificatePem, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await AddCertificateAsync(conn, tx, edgeId, certificatePem, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task AddCertificateAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string edgeId, string pem, CancellationToken ct)
    {
        X509Certificate2 cert;
        try
        {
            cert = DeviceCertificates.LoadPublic(pem);
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException)
        {
            throw new CloudRequestException(400, "Sertifika okunamadı.");
        }

        using (cert)
        {
            if (DeviceCertificates.EdgeIdOf(cert) != edgeId)
            {
                throw new CloudRequestException(400, "Sertifikadaki Edge kimliği kayıtla eşleşmiyor.");
            }

            await using var cmd = new NpgsqlCommand("""
                INSERT INTO edge_certificates(thumbprint, edge_id, subject, not_before, not_after) VALUES($1,$2,$3,$4,$5)
                ON CONFLICT(thumbprint) DO NOTHING
                """, conn, tx);
            cmd.Parameters.AddWithValue(DeviceCertificates.Thumbprint(cert));
            cmd.Parameters.AddWithValue(edgeId);
            cmd.Parameters.AddWithValue(cert.Subject);
            cmd.Parameters.AddWithValue(new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero));
            cmd.Parameters.AddWithValue(new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero));
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>Cihazı (bütün sertifikalarıyla) veya yalnız tek sertifikayı iptal eder. Çevrimiçi istekler hemen reddedilir.</summary>
    public async Task RevokeEdgeAsync(string edgeId, string? thumbprint, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = thumbprint is null
            ? new NpgsqlCommand("UPDATE edges SET revoked_at = COALESCE(revoked_at, $2) WHERE edge_id=$1", conn)
            : new NpgsqlCommand("UPDATE edge_certificates SET revoked_at = COALESCE(revoked_at, $2) WHERE edge_id=$1 AND thumbprint=$3", conn);
        cmd.Parameters.AddWithValue(edgeId);
        cmd.Parameters.AddWithValue(time.GetUtcNow());
        if (thumbprint is not null)
        {
            cmd.Parameters.AddWithValue(thumbprint.ToUpperInvariant());
        }

        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
        {
            throw new CloudRequestException(404, "Edge veya sertifika bulunamadı.");
        }
    }

    public async Task<List<EdgeDto>> EdgesAsync(string? tenantId, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        var certs = new Dictionary<string, List<EdgeCertificateDto>>(StringComparer.Ordinal);
        await using (var c = new NpgsqlCommand("""
            SELECT c.edge_id, c.thumbprint, c.subject, c.not_before, c.not_after, c.revoked_at IS NOT NULL
            FROM edge_certificates c JOIN edges e ON e.edge_id = c.edge_id
            WHERE $1::text IS NULL OR e.tenant_id = $1 ORDER BY c.not_before
            """, conn))
        {
            c.Parameters.AddWithValue((object?)tenantId ?? DBNull.Value);
            await using var r = await c.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!certs.TryGetValue(r.GetString(0), out var l))
                {
                    certs[r.GetString(0)] = l = [];
                }

                l.Add(new EdgeCertificateDto(r.GetString(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3), r.GetFieldValue<DateTimeOffset>(4), r.GetBoolean(5)));
            }
        }

        var list = new List<EdgeDto>();
        await using var cmd = new NpgsqlCommand(
            "SELECT edge_id, tenant_id, name, revoked_at IS NOT NULL, created_at FROM edges WHERE $1::text IS NULL OR tenant_id=$1 ORDER BY edge_id", conn);
        cmd.Parameters.AddWithValue((object?)tenantId ?? DBNull.Value);
        await using var rr = await cmd.ExecuteReaderAsync(ct);
        while (await rr.ReadAsync(ct))
        {
            list.Add(new EdgeDto(rr.GetString(0), rr.GetString(1), rr.GetString(2), rr.GetBoolean(3), rr.GetFieldValue<DateTimeOffset>(4),
                certs.GetValueOrDefault(rr.GetString(0)) ?? []));
        }

        return list;
    }

    /// <summary>
    /// Zinciri doğrulanmış istemci sertifikasını kayıtlı cihaza eşler. Parmak izi kayıtlı, iptal edilmemiş ve
    /// sertifikadaki kimlik kayıtla aynı olmalıdır; cihaz da iptal edilmemiş olmalıdır.
    /// </summary>
    public async Task<EdgeIdentity?> FindEdgeByCertificateAsync(X509Certificate2 cert, CancellationToken ct)
    {
        var claimed = DeviceCertificates.EdgeIdOf(cert);
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT e.edge_id, e.tenant_id FROM edge_certificates c JOIN edges e ON e.edge_id = c.edge_id
            JOIN tenants t ON t.tenant_id = e.tenant_id
            WHERE c.thumbprint = $1 AND c.revoked_at IS NULL AND e.revoked_at IS NULL AND t.disabled_at IS NULL AND c.not_after > $2
            """, conn);
        cmd.Parameters.AddWithValue(DeviceCertificates.Thumbprint(cert));
        cmd.Parameters.AddWithValue(time.GetUtcNow());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.GetString(0) != claimed)
        {
            return null;
        }

        return new EdgeIdentity(r.GetString(0), r.GetString(1), "certificate");
    }

    public async Task<EdgeIdentity?> FindEdgeByApiKeyAsync(string edgeId, string apiKey, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(edgeId) || string.IsNullOrEmpty(apiKey))
        {
            return null;
        }

        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT e.tenant_id, e.api_key_hash FROM edges e JOIN tenants t ON t.tenant_id = e.tenant_id
            WHERE e.edge_id=$1 AND e.revoked_at IS NULL AND t.disabled_at IS NULL
            """, conn);
        cmd.Parameters.AddWithValue(edgeId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.IsDBNull(1))
        {
            return null;
        }

        return Secrets.FixedEquals(Secrets.HashToken(apiKey), r.GetString(1)) ? new EdgeIdentity(edgeId, r.GetString(0), "api-key") : null;
    }

    /// <summary>Yapılandırmadaki Edge'leri kaydeder (geliştirme/test). Firma yoksa oluşturulur.</summary>
    public async Task SeedEdgesAsync(CancellationToken ct)
    {
        foreach (var e in _o.Edges)
        {
            await CreateTenantAsync(e.TenantId, e.TenantId, ct);
            await RegisterEdgeAsync(new RegisterEdgeRequest(e.EdgeId, e.TenantId, e.Name,
                e.CertificatePath is null ? null : await File.ReadAllTextAsync(e.CertificatePath, ct)), ct);
            if (!string.IsNullOrEmpty(e.ApiKey))
            {
                await using var conn = await db.OpenDirectoryAsync(ct);
                await using var cmd = new NpgsqlCommand("UPDATE edges SET api_key_hash=$2 WHERE edge_id=$1", conn);
                cmd.Parameters.AddWithValue(e.EdgeId);
                cmd.Parameters.AddWithValue(Secrets.HashToken(e.ApiKey));
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
    }

    // ------------------------------------------------------------ Denetim kaydı

    /// <summary>Kim, ne zaman, hangi kapsamda ne yaptı (Master 14.1 "İndirme, kapsam, kullanıcı ve üretim anı").</summary>
    public async Task AuditAsync(string? tenantId, string actor, string action, string? target, string? detail, string? clientIp, CancellationToken ct)
    {
        if (tenantId is null)
        {
            await using var conn = await db.OpenDirectoryAsync(ct);
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO audit_log(tenant_id, actor, action, target, detail, client_ip) VALUES(NULL,$1,$2,$3,$4,$5)", conn);
            AddAudit(cmd, actor, action, target, detail, clientIp);
            await cmd.ExecuteNonQueryAsync(ct);
            return;
        }

        await using var t = await db.BeginAsync(tenantId, ct);
        await using (var cmd = t.Command("INSERT INTO audit_log(tenant_id, actor, action, target, detail, client_ip) VALUES($6,$1,$2,$3,$4,$5)"))
        {
            AddAudit(cmd, actor, action, target, detail, clientIp);
            cmd.Parameters.AddWithValue(tenantId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await t.CommitAsync(ct);
    }

    /// <summary>Firmanın denetim kaydı, yeniden eskiye. <paramref name="before"/> ile sayfalanır.</summary>
    public async Task<List<AuditEntryDto>> AuditLogAsync(string tenantId, long? before, int limit, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT id, actor, action, target, detail, client_ip, at FROM audit_log
            WHERE tenant_id = $1 AND id < $2 ORDER BY id DESC LIMIT $3
            """, tenantId, before ?? long.MaxValue, Math.Clamp(limit, 1, 500));
        var list = new List<AuditEntryDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new AuditEntryDto(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetFieldValue<DateTimeOffset>(6)));
        }

        return list;
    }

    private static void AddAudit(NpgsqlCommand cmd, string actor, string action, string? target, string? detail, string? ip)
    {
        cmd.Parameters.AddWithValue(actor);
        cmd.Parameters.AddWithValue(action);
        cmd.Parameters.AddWithValue((object?)target ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)detail ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)ip ?? DBNull.Value);
    }

    private static async Task RevokeSessionsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("UPDATE sessions SET revoked_at = now() WHERE user_id=$1 AND revoked_at IS NULL", conn, tx);
        cmd.Parameters.AddWithValue(userId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private void CheckPasswordPolicy(string password, string username)
    {
        Require(!string.IsNullOrEmpty(password) && password.Length >= _o.Sessions.MinPasswordLength,
            $"Parola en az {_o.Sessions.MinPasswordLength} karakter olmalı.");
        Require(password.Length <= 256, "Parola çok uzun.");
        Require(!password.Contains(username, StringComparison.OrdinalIgnoreCase), "Parola kullanıcı adını içeremez.");
    }

    public static bool IsSlug(string? v) =>
        !string.IsNullOrEmpty(v) && v.Length <= 64 && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new CloudRequestException(400, message);
        }
    }
}
