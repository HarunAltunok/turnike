using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Turnike.Core.Security;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Security;

/// <summary>Yerel panel girişi WAN olmadan çalışır; roller yerel yönetim uçlarını sınırlar.</summary>
public sealed class EdgeLocalAuthTests
{
    private static readonly string OperatorHash = PasswordHasher.Hash("operator-password-1", 1000);
    private static readonly string ViewerHash = PasswordHasher.Hash("viewer-password-1", 1000);

    private static EdgeHost Start(Dictionary<string, string?>? more = null)
    {
        var extra = new Dictionary<string, string?>
        {
            ["Edge:Users:0:Username"] = "sorumlu",
            ["Edge:Users:0:Role"] = Roles.Operator,
            ["Edge:Users:0:PasswordHash"] = OperatorHash,
            ["Edge:Users:1:Username"] = "gorevli",
            ["Edge:Users:1:Role"] = Roles.Viewer,
            ["Edge:Users:1:PasswordHash"] = ViewerHash,
        };
        foreach (var (k, v) in more ?? [])
        {
            extra[k] = v;
        }

        return new EdgeHost(new EdgeConfig { Extra = extra }, TestClock.Create());
    }

    private static async Task<HttpClient> LoginAsync(EdgeHost host, string user, string password)
    {
        var c = host.CreateClient();
        var resp = await c.PostAsJsonAsync("/api/auth/login", new { username = user, password });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body!["token"].ToString());
        return c;
    }

    [Fact]
    public async Task Status_and_admin_endpoints_require_a_local_login_with_the_right_role()
    {
        await using var host = Start();
        using var anon = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/health/live")).StatusCode);

        using var viewer = await LoginAsync(host, "gorevli", "viewer-password-1");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/admin/clock/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/admin/backup", null)).StatusCode);

        using var op = await LoginAsync(host, "sorumlu", "operator-password-1");
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync("/api/admin/clock/confirm", null)).StatusCode);
        var me = await op.GetFromJsonAsync<Dictionary<string, string>>("/api/auth/me");
        Assert.Equal(("sorumlu", Roles.Operator), (me!["username"], me["role"]));

        (await op.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await op.GetAsync("/api/status")).StatusCode);

        // Kapı cihazı anahtarı panel yetkisi vermez.
        using var device = host.Device();
        Assert.Equal(HttpStatusCode.Unauthorized, (await device.GetAsync("/api/status")).StatusCode);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_local_account()
    {
        await using var host = Start();
        using var c = host.CreateClient();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await c.PostAsJsonAsync("/api/auth/login", new { username = "sorumlu", password = "nope" })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await c.PostAsJsonAsync("/api/auth/login", new { username = "sorumlu", password = "operator-password-1" })).StatusCode);
        // Başka hesap etkilenmez.
        Assert.Equal(HttpStatusCode.OK,
            (await c.PostAsJsonAsync("/api/auth/login", new { username = "gorevli", password = "viewer-password-1" })).StatusCode);
    }

    [Fact]
    public async Task Anonymous_status_can_be_enabled_explicitly_for_a_closed_staff_network()
    {
        await using var host = Start(new() { ["Edge:AllowAnonymousStatus"] = "true" });
        using var anon = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/api/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/api/admin/clock/confirm", null)).StatusCode);
    }

    [Fact]
    public void Edge_refuses_to_start_with_an_empty_device_key_unless_explicitly_allowed()
    {
        using var host = Start(new() { ["Edge:DeviceKey"] = "" });
        var e = Assert.Throws<InvalidOperationException>(() => host.CreateClient());
        Assert.Contains("RequireKeys", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Edge:DeviceKey", "DEGISTIRIN-cihaz-anahtari")]
    [InlineData("Edge:AdminKey", "short-key")]
    public void Edge_refuses_placeholder_or_short_keys_from_the_example_config(string key, string value)
    {
        using var host = Start(new() { [key] = value });
        var e = Assert.Throws<InvalidOperationException>(() => host.CreateClient());
        Assert.Contains("turnike-tool", e.Message, StringComparison.Ordinal);
    }
}
