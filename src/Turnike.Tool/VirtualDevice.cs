using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Protocol;
using Turnike.Edge.Devices;

namespace Turnike.Tool;

/// <summary>
/// Sanal kapı cihazı (ESP32 başvuru davranışı). Gerçek donanım gelmeden önce Edge'in gömülü aracısını uçtan uca sınar ve
/// ESP32 yazılımına örnek olur. Cihaz kuralları:
/// <list type="number">
/// <item>Kalıcı oturum açmaz (clean session), son vasiyeti <c>{"online":false}</c>.</item>
/// <item>Her okutmaya yeni istek kimliği verir; karar gelmezse aynı kimlikle bir kez tekrar sorar.</item>
/// <item>Açmayı yalnız <c>open=true</c>, <c>expiresAt</c> geçmemiş ve bu <c>grantId</c> daha önce uygulanmamışsa uygular.
/// Uygulamadığı açmayı "expired" veya "duplicate" diye teyit eder.</item>
/// <item>Geçişi sensör olay kimliğiyle QoS 1 gönderir; PUBACK gelmezse aynı kimlikle yeniden gönderir.</item>
/// </list>
/// </summary>
public static class VirtualDevice
{
    public static async Task<int> RunAsync(string host, int port, string lane, string key, IReadOnlyList<string> codes, bool sensor,
        int timeoutMs, bool tls, TextWriter output)
    {
        using var client = new MqttClientFactory().CreateMqttClient();
        var decisions = new ConcurrentDictionary<string, TaskCompletionSource<JsonElement>>(StringComparer.Ordinal);
        var applied = new HashSet<string>(StringComparer.Ordinal);
        client.ApplicationMessageReceivedAsync += e =>
        {
            var body = JsonDocument.Parse(e.ApplicationMessage.Payload.ToArray()).RootElement.Clone();
            if (body.TryGetProperty("requestId", out var r) && r.GetString() is { } rid && decisions.TryGetValue(rid, out var tcs))
            {
                tcs.TrySetResult(body);
            }

            return Task.CompletedTask;
        };

        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
            .WithClientId($"virtual-{lane}-{Environment.ProcessId}")
            .WithCredentials(lane, key)
            .WithCleanSession(true)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithWillTopic(DeviceTopics.For(lane, DeviceTopics.Status))
            .WithWillPayload("{\"online\":false}");
        if (tls)
        {
            options.WithTlsOptions(o => o.UseTls());
        }

        await client.ConnectAsync(options.Build());
        await client.SubscribeAsync(DeviceTopics.For(lane, DeviceTopics.Decision), MqttQualityOfServiceLevel.AtMostOnce);
        await Publish(client, DeviceTopics.For(lane, DeviceTopics.Status), new { online = true, firmware = "virtual-1" });
        output.WriteLine($"Bağlandı: {host}:{port}, hat {lane}");

        var n = 0;
        foreach (var code in codes)
        {
            var rid = $"{lane}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{++n}";
            JsonElement? decision = null;
            for (var attempt = 0; attempt < 2 && decision is null; attempt++)
            {
                var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                decisions[rid] = tcs;
                await Publish(client, DeviceTopics.For(lane, DeviceTopics.Scan), new { requestId = rid, code, timeoutMs }, MqttQualityOfServiceLevel.AtLeastOnce);
                try
                {
                    decision = await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
                }
                catch (TimeoutException)
                {
                    output.WriteLine($"{code}: karar gelmedi{(attempt == 0 ? ", aynı kimlikle tekrar soruluyor" : "")}");
                }
                finally
                {
                    decisions.TryRemove(rid, out _);
                }
            }

            if (decision is not { } d)
            {
                continue;
            }

            var open = d.GetProperty("open").GetBoolean();
            var message = d.TryGetProperty("message", out var m) ? m.GetString() : "";
            if (!open)
            {
                output.WriteLine($"{code}: KAPALI ({d.GetProperty("reason").GetString()}) {message}");
                continue;
            }

            var grantId = d.GetProperty("grantId").GetString()!;
            var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(d.GetProperty("expiresAt").GetInt64());
            string status;
            if (!applied.Add(grantId))
            {
                status = "duplicate";
            }
            else if (DateTimeOffset.UtcNow > expiresAt)
            {
                status = "expired";
            }
            else
            {
                status = "applied"; // burada röle tetiklenir
            }

            await Publish(client, DeviceTopics.For(lane, DeviceTopics.Ack), new { grantId, status }, MqttQualityOfServiceLevel.AtLeastOnce);
            output.WriteLine($"{code}: AÇIK ({status}) {message}");
            if (sensor && status == "applied")
            {
                var r = await Publish(client, DeviceTopics.For(lane, DeviceTopics.Passage),
                    new { sensorEventId = $"s-{grantId}", grantId }, MqttQualityOfServiceLevel.AtLeastOnce);
                output.WriteLine($"{code}: geçiş bildirildi ({r.ReasonCode})");
            }
        }

        await client.DisconnectAsync();
        return 0;
    }

    private static Task<MqttClientPublishResult> Publish(IMqttClient client, string topic, object payload,
        MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtLeastOnce) =>
        client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic)
            .WithPayload(JsonSerializer.SerializeToUtf8Bytes(payload, Turnike.Core.Json.Options))
            .WithQualityOfServiceLevel(qos).Build());
}
