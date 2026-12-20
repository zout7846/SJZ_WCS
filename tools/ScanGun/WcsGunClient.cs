using System.Net.Http.Json;
using System.Text.Json;

namespace ScanGun;

/// <summary>WCS 扫码枪接口客户端：模式查询 + 补发/补箱提交。</summary>
internal sealed class WcsGunClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;

    public WcsGunClient(string baseUrl)
    {
        _http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl, UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task<GunConfigResponse> GetConfigAsync(int stationGroup, CancellationToken token)
    {
        using HttpResponseMessage response = await _http.GetAsync(
            $"/api/scan/gun/config?stationGroup={stationGroup}", token);
        (GunConfigResponse? value, string raw) = await ReadAsync<GunConfigResponse>(response);
        return value ?? new GunConfigResponse
        {
            Success = false,
            Code = (int)response.StatusCode,
            Message = string.IsNullOrWhiteSpace(raw) ? "接口返回内容为空" : raw
        };
    }

    public async Task<GunReportResponse> ReportAsync(int stationGroup, string code, CancellationToken token)
    {
        var body = new { stationGroup, code };
        using HttpResponseMessage response = await _http.PostAsJsonAsync(
            "/api/scan/gun/report", body, JsonOptions, token);
        (GunReportResponse? value, string raw) = await ReadAsync<GunReportResponse>(response);
        return value ?? new GunReportResponse
        {
            Success = false,
            Code = (int)response.StatusCode,
            Message = string.IsNullOrWhiteSpace(raw) ? "接口返回内容为空" : raw
        };
    }

    private static async Task<(T? Value, string Raw)> ReadAsync<T>(HttpResponseMessage response)
    {
        string raw = await response.Content.ReadAsStringAsync();
        try
        {
            return (JsonSerializer.Deserialize<T>(raw, JsonOptions), raw);
        }
        catch (JsonException)
        {
            // 非 JSON 响应保留原文，便于现场排查。
            return (default, raw);
        }
    }
}
