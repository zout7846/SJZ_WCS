using System.Net.Http.Json;
using System.Text.Json;

namespace CcbScanResend;

internal sealed class WcsApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;

    public WcsApiClient(string baseUrl)
    {
        _http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl, UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task<T> GetAsync<T>(string url, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        T? value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
        return value ?? throw new InvalidOperationException("接口返回内容为空");
    }

    public async Task<ResendResult> ResendAsync(long recordId, long wmsTaskId, string traceCode, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            stationGroup = 61,
            wmsTaskId,
            requestId = $"WCS-MANUAL-SCAN-{recordId}",
            traceCode
        };

        using HttpResponseMessage response = await _http.PostAsJsonAsync(
            $"/api/scan/records/{recordId}/resend", body, JsonOptions, cancellationToken);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);

        try
        {
            ResendResult? result = JsonSerializer.Deserialize<ResendResult>(text, JsonOptions);
            if (result != null) return result;
        }
        catch (JsonException)
        {
            // 非 JSON 响应按失败返回，保留原文便于现场排查。
        }

        return new ResendResult
        {
            Success = false,
            Code = (int)response.StatusCode,
            Message = text
        };
    }
}
