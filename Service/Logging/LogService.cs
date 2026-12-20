using Interface.Logs;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Model.Entities;
using Model.Logs;
using SqlSugar;

namespace Service.Logging
{
    /// <summary>
    /// 自定义日志统一入口：先写每日 JSONL 文件，再写 SysLog 表。
    /// <para>
    /// 数据库写入失败后暂停尝试 30 秒，期间继续写文件；不递归调用日志服务。
    /// </para>
    /// </summary>
    public class LogService : ILogService
    {
        // 各列长度上限，和 SysLog 实体的 SugarColumn(Length=...) 保持一致，超长先截断再落库
        private const int ModuleMaxLength = 100;
        private const int ActionMaxLength = 200;
        private const int ContentMaxLength = 500;
        private const int DetailMaxLength = 8000;
        private const int TargetMaxLength = 200;
        private const int UserMaxLength = 64;
        private const int IpMaxLength = 64;

        private readonly ISqlSugarClient _db;
        private readonly object _writeLock = new object();
        private readonly string _logDirectory;
        private DateTime _nextDatabaseAttempt = DateTime.MinValue;
        private readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        // 防止数据库内部产生框架日志时，再次进入当前写入。
        [ThreadStatic]
        private static bool _isWriting;

        public string LastStorageError { get; private set; } = "";

        /// <summary>
        /// 构造日志服务。
        /// </summary>
        /// <param name="db">SqlSugar 客户端</param>
        /// <param name="environment">用于确定项目日志目录</param>
        /// <param name="configuration">LogSettings:Directory，可使用绝对路径</param>
        public LogService(ISqlSugarClient db, IHostEnvironment environment, IConfiguration configuration)
        {
            _db = db;
            string? directory = configuration["LogSettings:Directory"];
            if (string.IsNullOrWhiteSpace(directory))
            {
                directory = "logs";
            }
            _logDirectory = Path.GetFullPath(directory, environment.ContentRootPath);
        }

        /// <summary>文件、数据库写入都在此处容错，不影响业务调用结果。</summary>
        /// <param name="entry">日志内容</param>
        public void Write(LogEntry entry)
        {
            if (_isWriting)
            {
                return;
            }

            _isWriting = true;
            try
            {
                SysLog row = ToEntity(entry);
                lock (_writeLock)
                {
                    WriteFile(row);
                    if (DateTime.UtcNow < _nextDatabaseAttempt)
                    {
                        return;
                    }
                }

                // SqlSugarScope支持并发使用。日志数据库慢请求不得持有全局文件锁，
                // 否则一组设备报错时，其他组记录日志也会被同一个数据库等待拖住。
                try
                {
                    // 日志独立连接，不能关闭正在执行业务查询的组连接。
                    using ISqlSugarClient logDb = _db.CopyNew();
                    logDb.Insertable(row).ExecuteCommand();
                }
                catch (Exception ex)
                {
                    LogEntry failure = LogEntry.Create(LogCategory.System, LogRiskLevel.High,
                        "日志服务", "DatabaseWrite", "日志写库失败，30秒后再尝试；原始日志已尝试保存到本地文件");
                    failure.Detail = ex.ToString();
                    failure.Success = false;
                    lock (_writeLock)
                    {
                        _nextDatabaseAttempt = DateTime.UtcNow.AddSeconds(30);
                        LastStorageError = ex.Message;
                        WriteFile(ToEntity(failure));
                    }
                }
            }
            catch (Exception ex)
            {
                LastStorageError = ex.Message;
            }
            finally
            {
                _isWriting = false;
            }
        }

        private void WriteFile(SysLog row)
        {
            try
            {
                Directory.CreateDirectory(_logDirectory);
                string fileName = DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl";
                string path = Path.Combine(_logDirectory, fileName);
                string line = JsonSerializer.Serialize(row, _jsonOptions);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception ex)
            {
                // 文件失败时仍会尝试数据库；两处都不可写时保留错误供调试查看。
                LastStorageError = ex.Message;
            }
        }

        /// <summary>写系统日志。</summary>
        public void WriteSystem(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, bool success = true, long elapsedMs = 0,
            string? ipAddress = null)
        {
            LogEntry entry = CreateEntry(LogCategory.System, riskLevel, module, action, content);
            entry.Detail = detail ?? "";
            entry.Target = target ?? "";
            entry.IpAddress = ipAddress ?? "";
            entry.Success = success;
            entry.ElapsedMs = elapsedMs;
            Write(entry);
        }

        /// <summary>写 WMS 交互日志。</summary>
        public void WriteWms(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, bool success = true, long elapsedMs = 0,
            string? ipAddress = null)
        {
            LogEntry entry = CreateEntry(LogCategory.Wms, riskLevel, module, action, content);
            entry.Detail = detail ?? "";
            entry.Target = target ?? "";
            entry.IpAddress = ipAddress ?? "";
            entry.Success = success;
            entry.ElapsedMs = elapsedMs;
            Write(entry);
        }

        /// <summary>写 RGV 设备交互日志。</summary>
        public void WriteRgv(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, bool success = true, long elapsedMs = 0,
            string? ipAddress = null)
        {
            LogEntry entry = CreateEntry(LogCategory.Rgv, riskLevel, module, action, content);
            entry.Detail = detail ?? "";
            entry.Target = target ?? "";
            entry.IpAddress = ipAddress ?? "";
            entry.Success = success;
            entry.ElapsedMs = elapsedMs;
            Write(entry);
        }

        /// <summary>写 PLC 设备交互日志。</summary>
        public void WritePlc(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, bool success = true, long elapsedMs = 0,
            string? ipAddress = null)
        {
            LogEntry entry = CreateEntry(LogCategory.Plc, riskLevel, module, action, content);
            entry.Detail = detail ?? "";
            entry.Target = target ?? "";
            entry.IpAddress = ipAddress ?? "";
            entry.Success = success;
            entry.ElapsedMs = elapsedMs;
            Write(entry);
        }

        /// <summary>写用户操作日志。</summary>
        public void WriteUserOperation(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, string? userId = null, string? userName = null,
            string? ipAddress = null, bool success = true, long elapsedMs = 0)
        {
            LogEntry entry = CreateEntry(LogCategory.UserOperation, riskLevel, module, action, content);
            entry.Detail = detail ?? "";
            entry.Target = target ?? "";
            entry.UserId = userId ?? "";
            entry.UserName = userName ?? "";
            entry.IpAddress = ipAddress ?? "";
            entry.Success = success;
            entry.ElapsedMs = elapsedMs;
            Write(entry);
        }

        /// <summary>写异常日志。</summary>
        public void WriteException(LogCategory category, LogRiskLevel riskLevel, string module, string action,
            string content, Exception exception, string? target = null)
        {
            LogEntry entry = CreateEntry(category, riskLevel, module, action, content);
            entry.Detail = exception.ToString();
            entry.Target = target ?? "";
            entry.Success = false;
            Write(entry);
        }

        /// <summary>按分类/等级/模块等固定三项创建日志对象，分类方法只补上下文。</summary>
        private static LogEntry CreateEntry(LogCategory category, LogRiskLevel riskLevel,
            string module, string action, string content)
        {
            LogEntry entry = LogEntry.Create(category, riskLevel, module, action, content);
            return entry;
        }

        /// <summary>内存日志对象转数据库实体（长度超限截断，时间取当前）。</summary>
        private static SysLog ToEntity(LogEntry entry)
        {
            SysLog row = new SysLog();
            row.logcategory = entry.Category;
            row.risklevel = entry.RiskLevel;
            row.module = Truncate(entry.Module, ModuleMaxLength);
            row.action = Truncate(entry.Action, ActionMaxLength);
            row.content = Truncate(entry.Content, ContentMaxLength);
            // 出库进度接口报文要求完整留档，不截断；其余日志仍按上限截断，避免异常堆栈等撑大日志。
            row.detail = entry.Category == LogCategory.Wms && entry.Target == "outbound/orders/progress"
                ? entry.Detail
                : Truncate(entry.Detail, DetailMaxLength);
            row.target = Truncate(entry.Target, TargetMaxLength);
            row.userid = Truncate(entry.UserId, UserMaxLength);
            row.username = Truncate(entry.UserName, UserMaxLength);
            row.ipaddress = Truncate(entry.IpAddress, IpMaxLength);
            row.success = entry.Success;
            row.elapsedms = (int)entry.ElapsedMs;
            row.createdtime = entry.CreatedTime ?? DateTime.Now;
            return row;
        }

        /// <summary>按最大长度截断字符串，null 统一变成空串。</summary>
        private static string Truncate(string? value, int maxLength)
        {
            if (value == null)
            {
                return "";
            }

            if (value.Length <= maxLength)
            {
                return value;
            }

            return value.Substring(0, maxLength);
        }
    }
}
