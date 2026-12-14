using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Turnike.Tests.Infrastructure;

/// <summary>Gerçek HTTP üzerinden webhook alan küçük sunucu. Yanıt kodu deneme sırasına göre seçilebilir.</summary>
public sealed class WebhookReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _calls;

    public sealed record Received(string Path, Dictionary<string, string> Headers, byte[] Body, DateTimeOffset At)
    {
        public string Text => System.Text.Encoding.UTF8.GetString(Body);
    }

    private WebhookReceiver(WebApplication app) => _app = app;

    public ConcurrentQueue<Received> Requests { get; } = new();

    /// <summary>Çağrı numarasına (1'den) göre dönecek HTTP kodu. Varsayılan 200.</summary>
    public Func<int, int> Respond { get; set; } = _ => 200;

    /// <summary>Yanıttan önce bekleme (ms), çağrı numarasına göre. Varsayılan yok.</summary>
    public Func<int, int> DelayMs { get; set; } = _ => 0;

    public string Url { get; private set; } = "";

    public static async Task<WebhookReceiver> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var receiver = new WebhookReceiver(app);
        app.MapMethods("/{**path}", ["POST", "PUT", "GET"], async (HttpContext ctx) =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            var n = Interlocked.Increment(ref receiver._calls);
            receiver.Requests.Enqueue(new Received(ctx.Request.Path, ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(),
                StringComparer.OrdinalIgnoreCase), ms.ToArray(), DateTimeOffset.UtcNow));
            var delay = receiver.DelayMs(n);
            if (delay > 0)
            {
                await Task.Delay(delay);
            }

            return Results.StatusCode(receiver.Respond(n));
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        receiver.Url = address.TrimEnd('/') + "/hook";
        return receiver;
    }

    public async Task<List<Received>> WaitForAsync(Func<Received, bool> match, int count = 1, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var found = Requests.Where(match).ToList();
            if (found.Count >= count)
            {
                return found;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"{count} webhook beklendi, gelen: {Requests.Count(match)} (toplam {Requests.Count}).");
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
