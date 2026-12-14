using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Turnike.Cloud;
using Turnike.Cloud.Data;
using Turnike.Cloud.Security;
using Turnike.Core;
using Turnike.Core.Security;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Security;

/// <summary>
/// Firma izolasyonu: PostgreSQL satır düzeyi güvenliği (uygulama rolüyle doğrudan SQL) ve panel rolleri (HTTP).
/// Master 12.1: "Yetki bağlamı bulunmayan istek erişim alamaz", "istek gövdesindeki firma numarasına güvenilmez".
/// </summary>
public sealed class TenantIsolationTests : IAsyncLifetime
{
    private PostgresDatabase? _db;
    private CloudHost? _cloud;

    private CloudHost Cloud => _cloud ?? throw new SkipException("PostgreSQL yok (TURNIKE_TEST_PG).");

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        if (_db is not null)
        {
            _cloud = new CloudHost(_db);
            await Cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
            await Cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
            await Cloud.ImportAsync("expo-1", "ticket_ref;code\nA1;CODE-A1\nA2;CODE-A2\n");
            await Cloud.ImportAsync("expo-b", "ticket_ref;code\nB1;CODE-B1\n");
        }
    }

    public async Task DisposeAsync()
    {
        if (_cloud is not null)
        {
            await _cloud.DisposeAsync();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    private async Task<long> CountAsAppAsync(string sql, string? tenant)
    {
        await using var conn = new NpgsqlConnection(Cloud.Database.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (tenant is not null)
        {
            await using var set = new NpgsqlCommand($"SELECT set_config('{CloudDb.TenantSetting}', $1, true)", conn, tx);
            set.Parameters.AddWithValue(tenant);
            await set.ExecuteNonQueryAsync();
        }

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [SkippableFact]
    public async Task App_role_is_least_privileged()
    {
        Skip.If(Cloud.Database.AppRole is null, "Ayrı uygulama rolü oluşturulamadı (CREATEROLE yok).");
        var posture = await Cloud.Services.GetRequiredService<CloudDb>().CheckPostureAsync(CancellationToken.None);
        Assert.True(posture.LeastPrivilege, posture.ToString());
    }

    [SkippableFact]
    public async Task Without_tenant_context_no_tenant_rows_are_visible()
    {
        foreach (var table in Migrations.TenantTables)
        {
            Assert.Equal(0, await CountAsAppAsync($"SELECT count(*) FROM {table}", null));
        }

        Assert.Equal(3, await CountAsOwnerAsync("SELECT count(*) FROM tickets"));
    }

    [SkippableFact]
    public async Task Tenant_context_sees_only_its_own_rows_even_with_explicit_filters()
    {
        Assert.Equal(2, await CountAsAppAsync("SELECT count(*) FROM tickets", CloudHost.TenantA));
        Assert.Equal(0, await CountAsAppAsync("SELECT count(*) FROM tickets WHERE exhibition_id='expo-b'", CloudHost.TenantA));
        Assert.Equal(0, await CountAsAppAsync("SELECT count(*) FROM tickets WHERE tenant_id='tenant-b'", CloudHost.TenantA));
        Assert.Equal(1, await CountAsAppAsync("SELECT count(*) FROM tickets", CloudHost.TenantB));
        Assert.Equal(1, await CountAsAppAsync("SELECT count(*) FROM list_versions", CloudHost.TenantB));
    }

    [SkippableFact]
    public async Task Writing_a_row_for_another_tenant_is_refused_by_the_database()
    {
        await using var conn = new NpgsqlConnection(Cloud.Database.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand($"SELECT set_config('{CloudDb.TenantSetting}', 'tenant-a', true)", conn, tx))
        {
            await set.ExecuteNonQueryAsync();
        }

        await using var upd = new NpgsqlCommand("UPDATE tickets SET status='Revoked' WHERE exhibition_id='expo-b'", conn, tx);
        Assert.Equal(0, await upd.ExecuteNonQueryAsync()); // başka firmanın satırı görünmez, güncellenemez

        await using var ins = new NpgsqlCommand("""
            INSERT INTO tickets(tenant_id, exhibition_id, ticket_id, code, status, valid_days, gate_groups, source, updated_version)
            VALUES('tenant-b','expo-b','evil','EVIL','Active','{}','{}','List',1)
            """, conn, tx);
        var e = await Assert.ThrowsAsync<PostgresException>(() => ins.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState); // RLS WITH CHECK ihlali
    }

    [SkippableFact]
    public async Task Pooled_connection_does_not_leak_previous_tenant_context()
    {
        var db = Cloud.Services.GetRequiredService<CloudDb>();
        await using (var t = await db.BeginAsync(CloudHost.TenantA, CancellationToken.None))
        {
            Assert.Equal(2L, await t.ScalarAsync("SELECT count(*) FROM tickets", CancellationToken.None));
            await t.CommitAsync(CancellationToken.None);
        }

        // Aynı havuzdan gelen bağlantı: bağlam işlemle birlikte silinmiş olmalı.
        for (var i = 0; i < 5; i++)
        {
            await using var conn = await db.App.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM tickets", conn);
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
            await using var setting = new NpgsqlCommand($"SELECT current_setting('{CloudDb.TenantSetting}', true)", conn);
            Assert.True(string.IsNullOrEmpty(await setting.ExecuteScalarAsync() as string));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.BeginAsync("", CancellationToken.None));
    }

    [SkippableFact]
    public async Task Tenant_admin_cannot_reach_another_tenants_exhibition_or_users()
    {
        using var a = await Cloud.AsUserAsync("ayse", Roles.TenantAdmin, CloudHost.TenantA);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/exhibitions/expo-1/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/api/exhibitions/expo-b/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostAsync("/api/exhibitions/expo-b/imports", new StringContent("code\nX\n"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostAsync("/api/exhibitions/expo-b/tickets/x/revoke", null)).StatusCode);

        // Gövdedeki firma kimliğine güvenilmez.
        var foreign = await a.PostAsJsonAsync("/api/exhibitions",
            new CreateExhibitionRequest("expo-sneaky", "X", "Europe/Istanbul", ["2026-12-15"], TenantId: CloudHost.TenantB));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var foreignUser = await a.PostAsJsonAsync("/api/users", new CreateUserRequest("mallory", "M", "correct-horse-battery", Roles.Viewer, CloudHost.TenantB));
        Assert.Equal(HttpStatusCode.NotFound, foreignUser.StatusCode);

        var exhibitions = await a.GetFromJsonAsync<List<ExhibitionDto>>("/api/exhibitions", Json.Options);
        Assert.Equal(["expo-1"], exhibitions!.Select(e => e.ExhibitionId));
        var tenants = await a.GetFromJsonAsync<List<TenantDto>>("/api/tenants", Json.Options);
        Assert.Equal([CloudHost.TenantA], tenants!.Select(t => t.TenantId));

        using var b = await Cloud.AsUserAsync("bora", Roles.TenantAdmin, CloudHost.TenantB);
        var usersOfB = await b.GetFromJsonAsync<List<UserDto>>("/api/users", Json.Options);
        Assert.DoesNotContain(usersOfB!, u => u.Username == "ayse");
        var ayse = (await a.GetFromJsonAsync<List<UserDto>>("/api/users", Json.Options))!.Single(u => u.Username == "ayse");
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync($"/api/users/{ayse.UserId}/disable", null)).StatusCode);
    }

    [SkippableFact]
    public async Task Roles_limit_what_each_user_can_do()
    {
        using var viewer = await Cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        using var op = await Cloud.AsUserAsync("sorumlu", Roles.Operator, CloudHost.TenantA);
        using var admin = await Cloud.AsUserAsync("yonetici", Roles.TenantAdmin, CloudHost.TenantA);

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/exhibitions/expo-1/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/exhibitions/expo-1/imports", new StringContent("code\nX\n"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/users")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/exhibitions/expo-1/imports?dryRun=true", new StringContent("code\nX\n"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/users",
            new CreateUserRequest("yeni", "Y", "correct-horse-battery", Roles.Viewer))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/exhibitions",
            new CreateExhibitionRequest("expo-x", "X", "Europe/Istanbul", ["2026-12-15"]))).StatusCode);

        // Firma yöneticisi platform yöneticisi yaratamaz, kendinden üst rol veremez; platform uçlarına erişemez.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync("/api/users",
            new CreateUserRequest("root2", "R", "correct-horse-battery", Roles.PlatformAdmin))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync("/api/tenants", new CreateTenantRequest("t-x", "X"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync("/api/edges", new RegisterEdgeRequest("e-x", CloudHost.TenantA))).StatusCode);
        var created = await admin.PostAsJsonAsync("/api/users", new CreateUserRequest("yeni", "Yeni", "correct-horse-battery", Roles.Operator));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(CloudHost.TenantA, (await created.Content.ReadFromJsonAsync<UserDto>(Json.Options))!.TenantId);

        // Edge kimliği panel uçlarına, kullanıcı Edge uçlarına erişemez.
        using var edge = Cloud.AsEdge("edge-1");
        Assert.Equal(HttpStatusCode.Forbidden, (await edge.GetAsync("/api/exhibitions/expo-1/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/edge/exhibitions/expo-1/list")).StatusCode);
    }

    [SkippableFact]
    public async Task Login_failures_lock_the_account_and_sessions_end_on_logout_disable_and_password_change()
    {
        using var root = Cloud.Admin();
        (await root.PostAsJsonAsync("/api/users", new CreateUserRequest("deniz", "Deniz", "correct-horse-battery", Roles.Operator, CloudHost.TenantA)))
            .EnsureSuccessStatusCode();
        using var anon = Cloud.CreateClient();
        var wrong = await anon.PostAsJsonAsync("/api/auth/login", new { username = "deniz", password = "wrong-password!!" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var unknown = await anon.PostAsJsonAsync("/api/auth/login", new { username = "nobody", password = "wrong-password!!" });
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync()); // kullanıcı varlığı sızmaz

        for (var i = 0; i < 4; i++)
        {
            await anon.PostAsJsonAsync("/api/auth/login", new { username = "deniz", password = "wrong-password!!" });
        }

        var locked = await anon.PostAsJsonAsync("/api/auth/login", new { username = "deniz", password = "correct-horse-battery" });
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);

        // Yönetici parolayı sıfırlayınca kilit kalkar.
        var deniz = (await root.GetFromJsonAsync<List<UserDto>>("/api/users?tenantId=tenant-a", Json.Options))!.Single(u => u.Username == "deniz");
        Assert.NotNull(deniz.LockedUntil);
        (await root.PostAsJsonAsync($"/api/users/{deniz.UserId}/password", new { password = "another-good-password" })).EnsureSuccessStatusCode();
        using var s1 = await Cloud.LoginAsync("deniz", "another-good-password");
        using var s2 = await Cloud.LoginAsync("deniz", "another-good-password");
        Assert.Equal(HttpStatusCode.OK, (await s1.GetAsync("/api/auth/me")).StatusCode);

        (await s1.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await s1.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s2.GetAsync("/api/auth/me")).StatusCode);

        // Kendi parolasını değiştirmek diğer oturumları kapatır.
        using var s3 = await Cloud.LoginAsync("deniz", "another-good-password");
        var change = await s2.PostAsJsonAsync("/api/auth/password", new ChangePasswordRequest("another-good-password", "third-good-password"));
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await s3.GetAsync("/api/auth/me")).StatusCode);

        // Hesap kapatılınca mevcut oturum da düşer.
        using var s4 = await Cloud.LoginAsync("deniz", "third-good-password");
        (await root.PostAsync($"/api/users/{deniz.UserId}/disable", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await s4.GetAsync("/api/exhibitions/expo-1/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.PostAsJsonAsync("/api/auth/login", new { username = "deniz", password = "third-good-password" })).StatusCode);
    }

    [SkippableFact]
    public async Task Weak_passwords_are_refused()
    {
        using var root = Cloud.Admin();
        var shortPw = await root.PostAsJsonAsync("/api/users", new CreateUserRequest("kisa", "K", "123", Roles.Viewer, CloudHost.TenantA));
        Assert.Equal(HttpStatusCode.BadRequest, shortPw.StatusCode);
        var containsName = await root.PostAsJsonAsync("/api/users", new CreateUserRequest("mehmet", "M", "mehmet-1234567", Roles.Viewer, CloudHost.TenantA));
        Assert.Equal(HttpStatusCode.BadRequest, containsName.StatusCode);
    }

    [SkippableFact]
    public async Task Audit_log_records_who_did_what_within_tenant_scope()
    {
        using var op = await Cloud.AsUserAsync("kayitci", Roles.Operator, CloudHost.TenantA);
        (await op.PostAsync("/api/exhibitions/expo-1/imports", new StringContent("ticket_ref;code\nA3;CODE-A3\n"))).EnsureSuccessStatusCode();
        Assert.Equal(1, await CountAsAppAsync("SELECT count(*) FROM audit_log WHERE action='list_imported' AND actor='kayitci'", CloudHost.TenantA));
        Assert.Equal(0, await CountAsAppAsync("SELECT count(*) FROM audit_log WHERE actor='kayitci'", CloudHost.TenantB));
    }

    [SkippableFact]
    public async Task Empty_admin_key_disables_the_key_path_and_bootstrap_creates_the_first_platform_admin()
    {
        await using var host = new CloudHost(Cloud.Database, new Dictionary<string, string?>
        {
            ["Cloud:AdminKey"] = "",
            ["Cloud:Bootstrap:AdminUsername"] = "root",
            ["Cloud:Bootstrap:AdminPassword"] = "initial-admin-secret",
        });
        using var keyless = host.CreateClient();
        keyless.DefaultRequestHeaders.Add("X-Admin-Key", "");
        Assert.Equal(HttpStatusCode.Unauthorized, (await keyless.PostAsJsonAsync("/api/tenants", new CreateTenantRequest("t-z", "Z"))).StatusCode);

        using var root = await host.LoginAsync("root", "initial-admin-secret");
        Assert.Equal(HttpStatusCode.OK, (await root.PostAsJsonAsync("/api/tenants", new CreateTenantRequest("t-z", "Z"))).StatusCode);
        // Platform yöneticisi firma verisine yalnız açık hedefle erişir; firmasız liste isteği reddedilir.
        Assert.Equal(HttpStatusCode.BadRequest, (await root.GetAsync("/api/exhibitions")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await root.GetAsync("/api/exhibitions?tenantId=tenant-a")).StatusCode);
    }

    private async Task<long> CountAsOwnerAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Cloud.Database.OwnerConnectionString);
        await conn.OpenAsync();
        // Sahip rol de FORCE RLS altında; sayım için bağlamı A ve B için toplarız.
        long total = 0;
        foreach (var tenant in new[] { CloudHost.TenantA, CloudHost.TenantB })
        {
            await using var tx = await conn.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand($"SELECT set_config('{CloudDb.TenantSetting}', $1, true)", conn, tx))
            {
                set.Parameters.AddWithValue(tenant);
                await set.ExecuteNonQueryAsync();
            }

            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            total += (long)(await cmd.ExecuteScalarAsync())!;
            await tx.RollbackAsync();
        }

        return total;
    }
}
