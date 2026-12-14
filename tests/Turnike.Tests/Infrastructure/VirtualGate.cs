using System.Net.Http.Json;
using Turnike.Core;
using Turnike.Edge;

namespace Turnike.Tests.Infrastructure;

/// <summary>
/// Sanal adaptör: bir fiziksel hattı HTTP adaptör sözleşmesiyle taklit eder (Master 17.1). Her okutmada yeni
/// istek kimliği üretir; istenirse yanıt kaybını (aynı kimlikle tekrar), sensör dönüşünü, tekrarlı sensörü veya
/// sensörün hiç gelmemesini taklit eder. Beklenen sonuçlar testte önceden belirlenir; bu sınıf karar vermez.
/// </summary>
public sealed class VirtualGate(HttpClient http, string laneId)
{
    private long _seq;

    public string LaneId { get; } = laneId;

    public int Opened;

    public int Denied;

    public string NextRequestId() => $"{LaneId}-{Interlocked.Increment(ref _seq)}-{Guid.NewGuid():N}";

    public async Task<ScanResponse> ScanAsync(string code, string? requestId = null)
    {
        var resp = await http.PostAsJsonAsync($"/api/lanes/{LaneId}/scan", new ScanRequest(requestId ?? NextRequestId(), code), Json.Options);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{(int)resp.StatusCode}: {body}", null, resp.StatusCode);
        }

        var r = Json.Deserialize<ScanResponse>(body);
        if (r.Open)
        {
            Interlocked.Increment(ref Opened);
        }
        else
        {
            Interlocked.Increment(ref Denied);
        }

        return r;
    }

    /// <summary>Okut; izin verildiyse ve hat sensörlü ise kişinin geçtiğini bildir.</summary>
    public async Task<ScanResponse> PassAsync(string code)
    {
        var r = await ScanAsync(code);
        if (r is { Open: true, AwaitsSensor: true })
        {
            await SensorAsync(r.GrantId!);
        }

        return r;
    }

    public async Task<PassageResponse> SensorAsync(string? grantId, string? sensorEventId = null)
    {
        var resp = await http.PostAsJsonAsync($"/api/lanes/{LaneId}/passage",
            new PassageRequest(sensorEventId ?? Guid.NewGuid().ToString("N"), grantId), Json.Options);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, body);
        return Json.Deserialize<PassageResponse>(body);
    }

    public async Task<HttpResponseMessage> NotAppliedAsync(string grantId) =>
        await http.PostAsync($"/api/lanes/{LaneId}/grants/{grantId}/not-applied", null);
}

public static class SyntheticTickets
{
    /// <summary>Başında sıfır olan sabit uzunluklu kodlar: 0000000001 … Dış referans R{n}.</summary>
    public static string Code(int i) => i.ToString("D10", System.Globalization.CultureInfo.InvariantCulture);

    public static string Csv(int count, Func<int, string>? groups = null, Func<int, string>? days = null)
    {
        var sb = new System.Text.StringBuilder("ticket_ref;code;gate_groups;valid_days\n");
        for (var i = 1; i <= count; i++)
        {
            sb.Append('R').Append(i).Append(';').Append(Code(i)).Append(';')
              .Append(groups?.Invoke(i) ?? "").Append(';').Append(days?.Invoke(i) ?? "").Append('\n');
        }

        return sb.ToString();
    }
}
