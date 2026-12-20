using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Interface.Logs;
using Interface.Scheduling;
using Microsoft.Extensions.Configuration;
using Model.Dtos;
using Model.Entities;
using Model.Logs;
using Model.Tasks;
using SqlSugar;

namespace Service.Tasks;

/// <summary>国龙 WMS HTTP 接口及其与 WCS 任务字段的转换。</summary>
public sealed class WmsTaskClient(IHttpClientFactory clients, IConfiguration configuration, ISqlSugarClient database,
    ILogService logs) : IWmsTaskClient
{
    private const string Api = "api/guolong/wcs/";
    // 单条交互日志最多记录这么长的请求/响应正文，避免大报文撑爆日志表。
    private const int MaxLogBodyLength = 2000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<WmsOrderResponse?> QueryOrderAsync(string orderNo, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(orderNo)) return null;
        JsonElement? progress = await QueryProgressAsync(orderNo, token);
        if (progress == null) return null;
        if (progress.Value.GetProperty("orderNo").GetString() != orderNo)
            throw new InvalidOperationException("WMS 出库进度返回了其他单据");

        // 原有 PLC 组只执行当前仍有待拣托盘的订单。
        if (!progress.Value.TryGetProperty("activePalletCount", out JsonElement active)
            || !active.TryGetInt32(out int activeCount) || activeCount <= 0) return null;
        return new WmsOrderResponse { Code = "0", OrderNo = orderNo, OrderStatus = "WAITING" };
    }

    /// <summary>传单据号查整单进度，省略时传空对象查全部出库口。</summary>
    public async Task<JsonElement?> QueryProgressAsync(string? orderNo, CancellationToken token)
    {
        if (orderNo?.Length > 64) throw new ArgumentException("WMS 单据号最多 64 字符");
        JsonElement? data = await PostAsync<JsonElement?>("outbound/orders/progress",
            new { orderNo = BlankToNull(orderNo) }, token);
        if (data is not JsonElement progress || progress.ValueKind != JsonValueKind.Object) return null;

        string field = string.IsNullOrWhiteSpace(orderNo) ? "portGroups" : "orderNo";
        JsonValueKind kind = field == "portGroups" ? JsonValueKind.Array : JsonValueKind.String;
        return progress.TryGetProperty(field, out JsonElement value) && value.ValueKind == kind ? progress : null;
    }

    public Task<WmsPalletResponse?> QueryPalletAsync(string orderNo, string palletNo, CancellationToken token)
        => QueryPalletAsync(orderNo, palletNo, 0, token);

    public Task<JsonElement?> QueryOutboundPalletAsync(WmsOutboundPalletQuery request, CancellationToken token)
    {
        if (request.OutPort?.Length > 64)
            throw new ArgumentException("WMS 出库口最多 64 字符");
        return QueryOutboundPalletAsync<JsonElement?>(request, token);
    }

    public async Task<WmsPalletResponse?> QueryPalletAsync(string orderNo, string palletNo, int station, CancellationToken token)
    {
        string? outPort = BlankToNull(configuration["Wms:OutboundPorts:" + station]);
        PalletQueryData? result = await QueryOutboundPalletAsync<PalletQueryData>(
            new WmsOutboundPalletQuery(palletNo, orderNo, outPort), token);
        if (result?.Task is not { } found) return null;
        if (found.TaskId <= 0 || found.PalletNo != palletNo
            || (!string.IsNullOrWhiteSpace(orderNo) && found.OrderNo != orderNo)
            || (outPort != null && found.OutPort != outPort)
            || string.IsNullOrWhiteSpace(found.OrderNo) || string.IsNullOrWhiteSpace(found.MaterialCode))
            throw new InvalidOperationException("WMS 返回的托盘任务标识不完整或与查询条件不一致");
        if (found.WorkState == "COMPLETED") return null;
        if (found.WorkState is not ("WAITING" or "PICKING") || found.ScanRequired == null)
            throw new InvalidOperationException("WMS 托盘任务缺少有效的作业状态或扫码要求");

        short whole = found.PickMode switch
        {
            "整盘" => 1,
            "拣选" => 2,
            _ => throw new InvalidOperationException("未知 WMS 拣选方式 " + found.PickMode)
        };

        // PLC 以整箱计数。WMS 单位允许通过 Wms:BoxUnits 扩展（例如箱/件），
        // 未配置时仍只认 BoxUnit，避免把不同口径的件数直接当作箱数下发。
        string boxUnit = configuration["Wms:BoxUnit"] ?? "箱";
        string[]? configuredUnits = configuration.GetSection("Wms:BoxUnits").Get<string[]>();
        HashSet<string> allowedUnits = new(StringComparer.Ordinal);
        if (configuredUnits != null)
        {
            foreach (string unit in configuredUnits)
            {
                if (!string.IsNullOrWhiteSpace(unit)) allowedUnits.Add(unit.Trim());
            }
        }
        if (allowedUnits.Count == 0) allowedUnits.Add(boxUnit);
        if (found.Unit == null || !allowedUnits.Contains(found.Unit))
            throw new InvalidOperationException("等待 WMS 任务单位与 PLC 箱数口径一致："
                + (found.Unit ?? "空") + "（允许：" + string.Join("/", allowedUnits) + "）");
        if (found.PalletQuantity == null || found.PlannedQuantity == null || found.ConfirmedQuantity == null
            || found.ConfirmedQuantity < 0 || found.PlannedQuantity > found.PalletQuantity
            || found.ConfirmedQuantity > found.PlannedQuantity)
            throw new InvalidOperationException("WMS 原托量、计划量或累计确认量不合法");
        short palletBoxes = ToPlcCount(found.PalletQuantity.Value - found.ConfirmedQuantity.Value);
        short destackBoxes = ToPlcCount(found.PlannedQuantity.Value - found.ConfirmedQuantity.Value);
        decimal confirmedQuantity = found.ConfirmedQuantity.Value;
        if (confirmedQuantity > int.MaxValue || confirmedQuantity != decimal.Truncate(confirmedQuantity))
            throw new InvalidOperationException("WMS 累计确认量与整箱口径不一致");

        Boxinfo box = await FindBoxAsync(found.MaterialCode);
        return new WmsPalletResponse
        {
            Code = "0",
            WmsTaskId = found.TaskId,
            PalletCode = found.PalletNo,
            OrderNo = found.OrderNo,
            ProductName = found.MaterialName ?? "",
            Unit = found.Unit,
            ScanRequired = found.ScanRequired,
            ConfirmedQuantity = decimal.ToInt32(found.ConfirmedQuantity.Value),
            ProductType = box.PlcProductType,
            ProductBoxCode = box.ProductBoxCode ?? "",
            WholePallet = whole,
            PalletBoxCount = palletBoxes,
            DestackBoxCount = destackBoxes,
            CartonLength = checked((short)box.BoxLength),
            CartonWidth = checked((short)box.BoxWidth),
            CartonHeight = checked((short)box.BoxHeight),
            GrabOffsetX = checked((short)box.XOffset),
            GrabOffsetY = checked((short)box.YOffset),
            GrabOffsetZ = checked((short)box.ZOffset)
        };
    }

    private Task<T?> QueryOutboundPalletAsync<T>(WmsOutboundPalletQuery request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.PalletNo) || request.PalletNo.Length > 64 || request.OrderNo?.Length > 64)
            throw new ArgumentException("请提供有效的托盘号和可选的 WMS 单据号");

        return PostAsync<T>("outbound/pallets/query",
            request with
            {
                OrderNo = BlankToNull(request.OrderNo),
                OutPort = BlankToNull(request.OutPort),
                LineNo = BlankToNull(request.LineNo),
                MaterialCode = BlankToNull(request.MaterialCode)
            }, token);
    }

    private async Task<Boxinfo> FindBoxAsync(string materialCode)
    {
        using ISqlSugarClient db = database.CopyNew();
        // 物料代码对应唯一规格。名称和工位仅用于维护和展示。
        Boxinfo? box = await db.Queryable<Boxinfo>().FirstAsync(x => x.MaterialCode == materialCode);
        if (box == null || box.PlcProductType is not > 0)
            throw new InvalidOperationException("等待维护 boxinfo 物料 " + materialCode + " 的纸箱规格和 PLC 产品编号");
        return box;
    }

    public async Task<bool?> ConfirmDestackAsync(TaskInfo task, CancellationToken token)
    {
        // 出盘可由 PLC 独立发起。缺少 WMS 任务号时按托盘和工位重查，不要求前置入盘任务。
        await EnsureOutboundTaskAsync(task, requirePicking: false, token);
        // 一期国内模式按实际扫码箱数上报；国外模式按拆垛完成时固化的已拆垛数量上报。
        int reportQuantity;
        if (task.groupno == 1 && task.wmsscanrequired) reportQuantity = task.visionscancount;
        else reportQuantity = task.actualdestackcount > 0 ? task.actualdestackcount : task.destackboxcount;
        if (task.wmsoutboundtaskid <= 0 || reportQuantity <= 0)
            throw new InvalidOperationException("等待已核对的 WMS 出库任务号和实绩数量");

        string workstation = task.stationno.ToString(System.Globalization.CultureInfo.InvariantCulture);
        int expectedConfirmed = task.wmsconfirmedquantity + reportQuantity;
        if (!task.wmsscanrequired)
        {
            // 按数量的回告使用任务号固定流水。轮询重试和进程重启都发送相同参数。
            string requestId = task.taskno + ":quantity";
            WmsOperationReceipt? receipt = await SendOutboundReportAsync(
                new WmsOutboundReportRequest(requestId, task.wmsoutboundtaskid, task.palletno,
                    Quantity: reportQuantity, Unit: task.wmsunit, Workstation: workstation), token);
            return CheckReport(receipt, requestId, reportQuantity, expectedConfirmed);
        }

        // 监管码从首次发送前落库的 JSON 取值。每个码的序号在重启后保持一致。
        string[] codes = JsonSerializer.Deserialize<string[]>(task.wmsreportcodes ?? "[]") ?? [];
        if (codes.Length == 0) throw new InvalidOperationException("WMS 实绩缺少已保存的监管码");
        decimal applied = 0;
        WmsOperationReceipt? last = null;
        for (int i = 0; i < codes.Length; i++)
        {
            string requestId = task.taskno + ":scan:" + (i + 1);
            WmsOperationReceipt? receipt = await SendOutboundReportAsync(
                new WmsOutboundReportRequest(requestId, task.wmsoutboundtaskid, task.palletno, codes[i],
                    Workstation: workstation), token);
            if (receipt == null || receipt.RequestId != requestId || receipt.InboundTaskId != null
                || receipt.AppliedQuantity is not > 0) return null;
            applied += receipt.AppliedQuantity.Value;
            last = receipt;
        }
        return applied == task.destackboxcount && last?.ConfirmedQuantity == expectedConfirmed && last.RemainingQuantity == 0
            ? true : null;
    }

    public async Task<WmsOperationReceipt?> ReportOutboundAsync(WmsOutboundReportRequest request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId) || request.TaskId <= 0
            || string.IsNullOrWhiteSpace(request.PalletNo) || request.PalletNo.Length > 64)
            throw new ArgumentException("请填写请求流水、有效的 WMS 出库任务号和托盘号");

        string? code = BlankToNull(request.RegulatoryCode);
        if (code == null)
        {
            if (request.Quantity is not > 0 || string.IsNullOrWhiteSpace(request.Unit))
                throw new ArgumentException("按数量回报时，请填写大于 0 的数量和单位");
        }
        else if (code.Length > 128 || request.Quantity.HasValue)
        {
            throw new ArgumentException("请填写不超过 128 字符的监管码，或改用数量回报");
        }

        WmsOperationReceipt? receipt = await SendOutboundReportAsync(request with
        {
            RegulatoryCode = code,
            Unit = code == null ? request.Unit : null,
            Workstation = BlankToNull(request.Workstation)
        }, token);
        return receipt?.RequestId == request.RequestId && receipt.InboundTaskId == null && receipt.AppliedQuantity > 0
            && (request.Quantity == null || receipt.AppliedQuantity == request.Quantity)
            ? receipt : null;
    }

    private Task<WmsOperationReceipt?> SendOutboundReportAsync(WmsOutboundReportRequest request, CancellationToken token)
        => PostAsync<WmsOperationReceipt>("outbound/reports", request, token);

    private static bool? CheckReport(WmsOperationReceipt? receipt, string requestId, int quantity, int cumulative)
    {
        if (receipt == null || receipt.RequestId != requestId || receipt.InboundTaskId != null) return null;
        return receipt.AppliedQuantity == quantity && receipt.ConfirmedQuantity == cumulative && receipt.RemainingQuantity == 0
            ? true : null;
    }

    public string? GetInboundPort(int station)
    {
        using ISqlSugarClient db = database.CopyNew();
        WmsInboundPortMapping? mapping = db.Queryable<WmsInboundPortMapping>().InSingle(station);
        return BlankToNull(mapping?.WmsInboundPort);
    }

    public async Task<bool?> RequestReturnAsync(TaskInfo task, CancellationToken token)
    {
        if (task.wmsoutboundtaskid <= 0 || string.IsNullOrWhiteSpace(task.wmsunit))
            throw new InvalidOperationException("等待 WMS 原出库任务号及单位，核对后才能申请零拣回库");
        string port = RequireInboundPort(task);
        string requestId = task.taskno + ":pick-return";
        // 同一托盘回库。原托盘号与实回托盘号分别按 WMS 字段传递。
        WmsOperationReceipt? receipt = await SendPickReturnAsync(new WmsPickReturnRequest(requestId,
            task.wmsoutboundtaskid, task.palletno, task.palletno, task.boxcount, task.wmsunit, port), token);
        return SaveInboundReceipt(task, receipt, requestId);
    }

    public async Task<bool?> RequestStackInboundAsync(TaskInfo task, string[] palletNos, CancellationToken token)
    {
        // 最底层托盘槽号等于托盘数量：7 个托盘取第 7 槽，15 个取第 15 槽。
        int bottomSlot = task.palletcount - 1;
        if (palletNos.Length != 15 || bottomSlot < 0 || bottomSlot >= 15
            || palletNos[bottomSlot] != task.palletno)
            throw new InvalidOperationException("空托盘组的底盘号或数量与原申请清单不一致");
        string port = RequireInboundPort(task);
        string requestId = task.taskno + ":empty-pallets";
        WmsOperationReceipt? receipt = await SendEmptyPalletsAsync(
            new WmsEmptyPalletsRequest(requestId, task.palletno, task.palletcount, port), token);
        return SaveInboundReceipt(task, receipt, requestId);
    }

    public async Task<WmsOperationReceipt?> RequestPickReturnAsync(WmsPickReturnRequest request, CancellationToken token)
    {
        ValidateInbound(request.RequestId, request.InboundPort, request.ReturnPalletNo);
        if (request.TaskId <= 0 || string.IsNullOrWhiteSpace(request.OriginalPalletNo) || request.OriginalPalletNo.Length > 64
            || request.RemainingQuantity <= 0 || string.IsNullOrWhiteSpace(request.Unit))
            throw new ArgumentException("请填写有效的 WMS 出库任务号、原托盘号、余量和单位");

        WmsOperationReceipt? receipt = await SendPickReturnAsync(request, token);
        return IsInboundReceipt(receipt, request.RequestId) ? receipt : null;
    }

    public async Task<WmsOperationReceipt?> RequestEmptyPalletsAsync(WmsEmptyPalletsRequest request, CancellationToken token)
    {
        ValidateInbound(request.RequestId, request.InboundPort, request.BottomPalletNo);
        if (request.PalletCount <= 0) throw new ArgumentException("托盘数量必须大于 0");

        WmsOperationReceipt? receipt = await SendEmptyPalletsAsync(request, token);
        return IsInboundReceipt(receipt, request.RequestId) ? receipt : null;
    }

    private static void ValidateInbound(string requestId, string inboundPort, string palletNo)
    {
        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(inboundPort) || inboundPort.Length > 64
            || string.IsNullOrWhiteSpace(palletNo) || palletNo.Length > 64)
            throw new ArgumentException("请填写请求流水、有效的 WMS 入库口和托盘号");
    }

    private Task<WmsOperationReceipt?> SendPickReturnAsync(WmsPickReturnRequest request, CancellationToken token)
        => PostAsync<WmsOperationReceipt>("inbound/pick-returns", request, token);

    private Task<WmsOperationReceipt?> SendEmptyPalletsAsync(WmsEmptyPalletsRequest request, CancellationToken token)
        => PostAsync<WmsOperationReceipt>("inbound/empty-pallets", request, token);

    private static bool IsInboundReceipt(WmsOperationReceipt? receipt, string requestId)
        => receipt?.RequestId == requestId && receipt.InboundTaskId is > 0;

    private static bool? SaveInboundReceipt(TaskInfo task, WmsOperationReceipt? receipt, string requestId)
    {
        if (receipt?.RequestId != requestId || receipt.InboundTaskId is not > 0) return null;
        task.wmsinboundtaskid = receipt.InboundTaskId.Value;
        return true;
    }

    public async Task NotifyReturnAsync(TaskInfo task, CancellationToken token)
    {
        // 出盘可由 PLC 独立发起。缺少 WMS 身份时按托盘重查，不要求前置入盘任务。
        await EnsureOutboundTaskAsync(task, requirePicking: true, token);
        if (await RequestReturnAsync(task, token) != true)
            throw new InvalidOperationException("等待 WMS 零拣回库回执");
    }

    public async Task NotifyStackInboundAsync(TaskInfo task, string[] palletNos, CancellationToken token)
    {
        if (await RequestStackInboundAsync(task, palletNos, token) != true)
            throw new InvalidOperationException("等待 WMS 空盘组入库回执");
    }

    /// <summary>
    /// 任务缺少 WMS 出库任务号或单位时，按托盘和工位重新查询并回填。
    /// 用于父入盘任务链缺失、旧任务重发等场景；查到后后续重试沿用同一身份。
    /// </summary>
    private async Task EnsureOutboundTaskAsync(TaskInfo task, bool requirePicking, CancellationToken token)
    {
        if (task.wmsoutboundtaskid > 0 && !string.IsNullOrWhiteSpace(task.wmsunit)) return;
        string? outPort = BlankToNull(configuration["Wms:OutboundPorts:" + task.stationno]);
        PalletQueryData? result = await QueryOutboundPalletAsync<PalletQueryData>(
            new WmsOutboundPalletQuery(task.palletno, task.orderno, outPort), token);
        if (result?.Task is not { TaskId: > 0 } outbound
            || outbound.PalletNo != task.palletno || string.IsNullOrWhiteSpace(outbound.Unit)
            || (outPort != null && outbound.OutPort != outPort)
            || (!string.IsNullOrWhiteSpace(task.orderno) && task.orderno != outbound.OrderNo))
            throw new InvalidOperationException("等待 WMS 按工位和托盘返回原出库任务");
        if (requirePicking && outbound.PickMode != "拣选")
            throw new InvalidOperationException("等待 WMS 按工位和托盘返回原零拣出库任务");
        task.wmsoutboundtaskid = outbound.TaskId;
        task.wmsunit = outbound.Unit;
    }

    private string RequireInboundPort(TaskInfo task)
    {
        // 沿用任务已记录的入库口，使同一个 WMS 请求流水重试时仍提交相同参数。
        if (string.IsNullOrWhiteSpace(task.wmsinboundport))
            task.wmsinboundport = GetInboundPort(task.targetstation);
        if (string.IsNullOrWhiteSpace(task.wmsinboundport) || task.wmsinboundport.Length > 64)
            throw new InvalidOperationException("等待配置 WMS 入库口，工位 " + task.targetstation);
        return task.wmsinboundport;
    }

    private async Task<T?> PostAsync<T>(string endpoint, object body, CancellationToken token)
    {
        string? address = configuration["Wms:BaseUrl"];
        if (!Uri.TryCreate(address?.TrimEnd('/') + "/", UriKind.Absolute, out Uri? baseUri)
            || baseUri.Scheme is not ("http" or "https"))
            return default;

        bool fullBody = endpoint == "outbound/orders/progress";
        string rawRequest = JsonSerializer.Serialize(body, JsonOptions);
        string requestText = fullBody ? rawRequest : LimitBody(rawRequest);
        Stopwatch stopwatch = Stopwatch.StartNew();
        bool logged = false;
        using HttpClient client = clients.CreateClient("GuolongWms");
        try
        {
            using HttpResponseMessage response = await SendAsync(client, new Uri(baseUri, Api + endpoint), body, token);
            // 完整正文用于解析；截断只用于日志，避免大报文撑爆日志表。
            string responseBody = await response.Content.ReadAsStringAsync(token);
            string responseText = fullBody ? responseBody : LimitBody(responseBody);
            stopwatch.Stop();

            // 查询类 404 是“无结果”，属于正常业务返回。
            if (response.StatusCode == HttpStatusCode.NotFound && endpoint.EndsWith("/query", StringComparison.Ordinal))
            {
                WriteWmsLog(LogRiskLevel.Low, endpoint, "WMS 查询无结果（HTTP 404）",
                    requestText, responseText, true, stopwatch.ElapsedMilliseconds);
                logged = true;
                return default;
            }

            // 400/404/409 是明确的业务或参数回绝；5xx、超时视为结果待核对，原流水允许重试。
            if (!response.IsSuccessStatusCode)
            {
                string message = "WMS " + endpoint + " 返回 HTTP " + (int)response.StatusCode;
                LogRiskLevel level = (int)response.StatusCode >= 500
                    || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    ? LogRiskLevel.High : LogRiskLevel.Medium;
                WriteWmsLog(level, endpoint, message, requestText, responseText, false,
                    stopwatch.ElapsedMilliseconds);
                logged = true;

                if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
                    throw new IOException("等待 " + message);
                if (endpoint == "outbound/reports" && response.StatusCode is
                    (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict
                        or HttpStatusCode.UnprocessableEntity))
                    throw new WmsReportRejectedException(message);
                if (response.StatusCode == HttpStatusCode.Conflict && endpoint.StartsWith("inbound/", StringComparison.Ordinal))
                    throw new WmsInboundConflictException(message);
                throw new InvalidOperationException(message);
            }

            try
            {
                using JsonDocument json = JsonDocument.Parse(responseBody);
                JsonElement root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || (root.TryGetProperty("success", out JsonElement success) && success.ValueKind == JsonValueKind.False)
                    || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                    throw new IOException("等待 WMS " + endpoint + " 返回有效的 data 对象");
                T? result = data.Deserialize<T>(JsonOptions);
                WriteWmsLog(LogRiskLevel.Low, endpoint, "WMS 调用成功（HTTP " + (int)response.StatusCode + "）",
                    requestText, responseText, true, stopwatch.ElapsedMilliseconds);
                logged = true;
                return result;
            }
            catch (JsonException ex)
            {
                throw new IOException("等待 WMS " + endpoint + " 返回可解析的 JSON", ex);
            }
        }
        catch (Exception ex)
        {
            // 上面已经按 HTTP 状态记录过的不重复记录；通讯超时/解析失败在这里补一条。
            if (!logged)
            {
                stopwatch.Stop();
                WriteWmsLog(LogRiskLevel.High, endpoint, "WMS 调用失败：" + ex.Message,
                    requestText, "", false, stopwatch.ElapsedMilliseconds);
            }
            throw;
        }
    }

    /// <summary>WMS 出站交互日志：记录接口、请求正文、响应正文、耗时和结果。</summary>
    private void WriteWmsLog(LogRiskLevel level, string endpoint, string content,
        string requestText, string responseText, bool success, long elapsedMs)
    {
        string detail = "请求" + Environment.NewLine + requestText;
        if (responseText.Length > 0)
            detail += Environment.NewLine + Environment.NewLine + "响应" + Environment.NewLine + responseText;
        logs.WriteWms(level, "WMS", endpoint, content, detail, target: endpoint,
            success: success, elapsedMs: elapsedMs);
    }

    private static string LimitBody(string text)
        => text.Length > MaxLogBodyLength ? text.Substring(0, MaxLogBodyLength) + "…（已截断）" : text;

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri uri, object body, CancellationToken token)
    {
        try { return await client.PostAsJsonAsync(uri, body, JsonOptions, token); }
        catch (HttpRequestException ex) { throw new IOException("等待 WMS HTTP 服务恢复：" + ex.Message, ex); }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new IOException("等待 WMS 响应超时后核对回执", ex);
        }
    }

    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static short ToPlcCount(decimal count)
    {
        if (count is <= 0 or > short.MaxValue || count != decimal.Truncate(count))
            throw new InvalidOperationException("WMS 箱数超出 PLC 正整数范围");
        return decimal.ToInt16(count);
    }

    private sealed record PalletQueryData(OutboundPallet? Task);
    private sealed record OutboundPallet(long TaskId, string PalletNo, string OrderNo, string MaterialCode, string? MaterialName,
        string? PickMode, string? WorkState, string? OutPort, string? Unit, decimal? PalletQuantity, decimal? PlannedQuantity,
        decimal? ConfirmedQuantity, bool? ScanRequired);
}
