using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Interface.Logs;
using Model.Logs;

namespace SJZ_WCS.Middleware
{
    /// <summary>
    /// 接口日志中间件：统一记录与前端（及外部系统）的接口交互。
    /// <para>
    /// 分类规则：GET/HEAD/OPTIONS 等读请求 → 系统日志（<see cref="LogCategory.System"/>）；
    /// POST/PUT/PATCH/DELETE 等写请求 → 用户操作日志（<see cref="LogCategory.UserOperation"/>）。
    /// </para>
    /// <para>
    /// 风险等级：2xx/3xx → 低；4xx → 中；5xx 或抛出未处理异常 → 高。
    /// 请求体只记录前 <c>LogSettings:MaxBodyLength</c> 个字符（默认 2000），避免大报文撑爆日志表；
    /// <c>LogSettings:SkipPaths</c> 里的路径前缀（默认 /openapi、/scalar、/api/logs）不记录，防止文档轮询和日志查询本身刷屏。
    /// </para>
    /// <para>
    /// 写日志走 <see cref="ILogService"/>（同步写 SysLog 表，写失败只记进程日志，不影响接口响应）；
    /// 即使日志落库失败也不会影响业务请求。
    /// </para>
    /// </summary>
    public sealed class ApiLogMiddleware
    {
        // 默认不记录的路径前缀：OpenAPI 文档、Scalar 页面、日志查询接口本身
        private static readonly string[] DefaultSkipPaths = new[] { "/openapi", "/scalar", "/api/logs" };
        private static readonly JsonSerializerOptions LogJson = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        // 请求体里 password 字段的掩码正则：日志里绝不落明文密码
        private static readonly Regex PasswordPattern = new Regex(
            "\"password\"\\s*:\\s*\"[^\"]*\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly RequestDelegate _next;
        private readonly ILogService _logService;
        private readonly bool _enabled;
        private readonly int _maxBodyLength;
        private readonly string[] _skipPaths;
        private readonly bool _logSuccessfulReads;

        /// <summary>
        /// 构造中间件（由 UseMiddleware&lt;ApiLogMiddleware&gt;() 通过 DI 创建）。
        /// </summary>
        /// <param name="next">下一个中间件</param>
        /// <param name="logService">日志服务</param>
        /// <param name="configuration">配置：LogSettings:Enabled / MaxBodyLength / SkipPaths / LogSuccessfulReads</param>
        public ApiLogMiddleware(RequestDelegate next, ILogService logService,
            IConfiguration configuration)
        {
            _next = next;
            _logService = logService;
            _enabled = configuration.GetValue("LogSettings:Enabled", true);
            _maxBodyLength = Math.Max(0, configuration.GetValue("LogSettings:MaxBodyLength", 2000));
            _skipPaths = configuration.GetSection("LogSettings:SkipPaths").Get<string[]>() ?? DefaultSkipPaths;
            // 前端轮询（GET）成功时默认不写日志：调试期把页面刷新提到 1 秒后，
            // 每秒一次的读接口会把 syslog 刷满并拖慢 MySQL。写操作和失败请求照常记录。
            _logSuccessfulReads = configuration.GetValue("LogSettings:LogSuccessfulReads", false);
        }

        /// <summary>
        /// 中间件入口：记录请求开始/结束、状态码、耗时、请求体与异常，然后按分类写日志。
        /// </summary>
        /// <param name="context">HTTP 上下文</param>
        public async Task InvokeAsync(HttpContext context)
        {
            // 扫码上报和人工补发都保存实际请求、响应 JSON，方便核对转发处理结果。
            string path = context.Request.Path.Value?.TrimEnd('/') ?? "";
            bool isScanReport = HttpMethods.IsPost(context.Request.Method)
                && string.Equals(path, "/api/scan/report", StringComparison.OrdinalIgnoreCase);
            bool isScanResend = HttpMethods.IsPost(context.Request.Method)
                && path.StartsWith("/api/scan/records/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/resend", StringComparison.OrdinalIgnoreCase);
            bool captureScanJson = isScanReport || isScanResend;
            if (!_enabled || (!captureScanJson && ShouldSkip(context.Request.Path)))
            {
                await _next(context);
                return;
            }

            Stopwatch stopwatch = Stopwatch.StartNew();
            bool isWrite = IsWriteMethod(context.Request.Method);

            // 先读出请求体（随后把流复位，保证 Controller 还能正常绑定）
            string body = await ReadRequestBodyAsync(context.Request);
            Exception? caught = null;
            string responseBody = "";

            try
            {
                if (captureScanJson)
                    responseBody = await CaptureResponseAsync(context);
                else
                    await _next(context);
            }
            catch (Exception ex)
            {
                caught = ex;
                throw;
            }
            finally
            {
                stopwatch.Stop();
                try
                {
                    WriteLog(context, isWrite, body, caught, stopwatch.ElapsedMilliseconds, captureScanJson, responseBody);
                }
                catch (Exception logEx)
                {
                    /// 日志记录失败绝不影响业务请求
                    _logService.WriteException(LogCategory.System, LogRiskLevel.High, "API", "Error",
                    "接口日志记录失败：" + context.Request.Method + " " + context.Request.Path, logEx);
                }
            }
        }

        /// <summary>在扫码接口执行完成后读取实际响应正文，再把原始字节交给客户端。</summary>
        private async Task<string> CaptureResponseAsync(HttpContext context)
        {
            Stream original = context.Response.Body;
            using MemoryStream buffer = new MemoryStream();
            context.Response.Body = buffer;
            try
            {
                await _next(context);
            }
            finally
            {
                context.Response.Body = original;
            }

            buffer.Position = 0;
            await buffer.CopyToAsync(original, context.RequestAborted);
            return LimitBody(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
        }

        /// <summary>按配置的路径前缀跳过记录（前缀不区分大小写）。</summary>
        private bool ShouldSkip(PathString path)
        {
            if (!path.HasValue)
            {
                return false;
            }

            string value = path.Value!;
            foreach (string prefix in _skipPaths)
            {
                if (!string.IsNullOrWhiteSpace(prefix)
                    && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>是否为写操作（有副作用的请求记录为用户操作日志）。</summary>
        private static bool IsWriteMethod(string method)
        {
            return HttpMethods.IsPost(method)
                || HttpMethods.IsPut(method)
                || HttpMethods.IsPatch(method)
                || HttpMethods.IsDelete(method);
        }

        /// <summary>
        /// 读取请求体文本（最多 MaxBodyLength 字符）；读之前 EnableBuffering 并读完复位，
        /// 让后续模型绑定仍能读取同一份请求体。
        /// </summary>
        private async Task<string> ReadRequestBodyAsync(HttpRequest request)
        {
            if (!request.Body.CanRead || request.ContentLength == 0)
            {
                return "";
            }

            request.EnableBuffering();
            request.Body.Position = 0;

            using StreamReader reader = new StreamReader(
                request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            string text = await reader.ReadToEndAsync();
            request.Body.Position = 0;
            return LimitBody(text);
        }

        private string LimitBody(string text)
        {
            if (_maxBodyLength > 0 && text.Length > _maxBodyLength)
            {
                text = text.Substring(0, _maxBodyLength) + "…（已截断）";
            }

            return text;
        }

        /// <summary>按请求分类、风险等级构造并写入日志。</summary>
        private void WriteLog(HttpContext context, bool isWrite, string body, Exception? caught, long elapsedMs,
            bool isScanReport, string responseBody)
        {
            HttpRequest request = context.Request;
            int statusCode = context.Response.StatusCode;
            if (caught != null)
            {
                statusCode = StatusCodes.Status500InternalServerError;
            }

            bool success = caught == null && statusCode < 400;

            // 轮询用的成功读请求不落库：写操作、失败请求和扫码报文仍然完整记录。
            if (!isWrite && success && !isScanReport && !_logSuccessfulReads)
            {
                return;
            }

            LogRiskLevel riskLevel;
            if (caught != null || statusCode >= 500)
            {
                riskLevel = LogRiskLevel.High;
            }
            else if (statusCode >= 400)
            {
                riskLevel = LogRiskLevel.Medium;
            }
            else
            {
                riskLevel = LogRiskLevel.Low;
            }

            string action = $"{request.Method} {request.Path}{request.QueryString}";
            string content;
            if (success)
            {
                content = "接口调用成功";
            }
            else
            {
                content = "接口调用失败";
            }

            content = content + $"（HTTP {statusCode}）";

            string ip = context.Connection.RemoteIpAddress?.ToString() ?? "";
            if (isScanReport)
            {
                string requestText = FormatJson(body, out _);
                string responseText = FormatJson(responseBody, out string message);
                string scanDetail = "请求正文" + Environment.NewLine + requestText
                    + Environment.NewLine + Environment.NewLine + "响应正文" + Environment.NewLine + responseText;
                if (message.Length > 0 && !success) content = content + " " + message;
                if (caught != null) scanDetail = scanDetail + Environment.NewLine + "异常 " + caught.Message;
                _logService.WriteSystem(riskLevel, "扫码信息交互", action, content, scanDetail,
                    target: request.Path.ToString(), ipAddress: ip, success: success, elapsedMs: elapsedMs);
                return;
            }

            // 操作人：前端登录后把用户信息放在请求头里带过来（登录接口本身没有这个头，就留空）
            string userId = request.Headers["X-User-Id"].ToString();
            string userName = request.Headers["X-User-Name"].ToString();
            if (userName.Length == 0)
            {
                userName = context.User?.Identity?.Name ?? "";
            }

            string detail;
            if (caught == null)
            {
                /// 请求体里的密码做掩码处理，避免把明文密码写进日志表
                detail = $"请求体：{MaskSensitive(body)}";
            }
            else
            {
                detail = $"异常：{caught.GetType().Name}: {caught.Message}{Environment.NewLine}{caught.StackTrace}";
            }

            if (isWrite)
            {
                _logService.WriteUserOperation(riskLevel, "API", action, content, detail,
                    target: request.Path.ToString(), userId: userId, userName: userName,
                    ipAddress: ip, success: success, elapsedMs: elapsedMs);
            }
            else
            {
                _logService.WriteSystem(riskLevel, "API", action, content, detail,
                    target: request.Path.ToString(), success: success, elapsedMs: elapsedMs, ipAddress: ip);
            }
        }

        /// <summary>将有效 JSON 缩进显示。无效或已截断的报文保留原文供排查。</summary>
        private static string FormatJson(string text, out string message)
        {
            message = "";
            text = MaskSensitive(text);
            if (string.IsNullOrWhiteSpace(text)) return "（无正文）";
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                JsonElement root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out JsonElement value)
                    && value.ValueKind == JsonValueKind.String)
                    message = value.GetString() ?? "";
                return JsonSerializer.Serialize(root, LogJson);
            }
            catch (JsonException)
            {
                return text;
            }
        }
        /// <summary>把请求体里的 password 值替换为 ***（防明文密码落日志）。</summary>
        /// <param name="text">原始请求体</param>
        /// <returns>掩码后的文本</returns>
        private static string MaskSensitive(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            return PasswordPattern.Replace(text, "\"password\":\"***\"");
        }
    }
}
