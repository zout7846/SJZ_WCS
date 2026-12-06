using Model.Logs;

namespace Interface.Logs
{
    /// 日志服务：5 类日志（系统 / WMS / RGV / PLC / 用户操作）统一入口，3 级风险（低 / 中 / 高）。
    /// 设计：接口只负责"记什么"，落库由实现层直接写 SysLog 表（同步、简单、好排查），
    /// 不再分扩展方法文件、也不再走队列/后台服务。调用方按分类选对应方法即可：
    /// _logService.WritePlc(...)、_logService.WriteSystem(...) 等。
    /// 新增日志分类：在  枚举加值，然后决定复用某个现成方法或加一个同名快捷方法，不用改表结构。
    public interface ILogService
    {
        /// <summary>
        /// 写入一条日志（最底层方法，其余分类方法内部都调它）。
        /// </summary>
        /// <param name="entry">日志内容</param>
        void Write(LogEntry entry);

        /// 写系统日志（接口调用、后台服务启动停止、数据库初始化等）。
        /// 风险等级
        /// 功能模块，如 "API"、"任务调度"
        /// 动作名称，如 "POST /api/task"
        /// 日志摘要
        /// 详细信息（报文/参数/堆栈），可为空
        /// 操作对象，可为空
        /// 是否成功
        /// 耗时（毫秒）
        /// 客户端/设备 IP（可为空）
        void WriteSystem(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, bool success = true, long elapsedMs = 0,
            string? ipAddress = null);

        /// 写 WMS 交互日志（WMS 接口未确定，先建分类占位，接入后直接调这个方法）。
        /// 风险等级
        /// 功能模块
        /// 动作名称
        /// 日志摘要
        /// 详细信息，可为空
        /// 操作对象，可为空
        /// 是否成功
        /// 耗时（毫秒）
        /// 客户端/设备 IP（可为空）
        void WriteWms(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, bool success = true, long elapsedMs = 0,
            string? ipAddress = null);

        /// 写 RGV 设备交互日志（连 RGV、读写 RGV 数据、下发搬运任务等）。
        /// 风险等级
        /// 功能模块，如 "RGV/RGV01"
        /// 动作名称，如 "Connect"、"WriteDb"
        /// 日志摘要
        /// 详细信息，可为空
        /// 操作对象，可为空
        /// 是否成功
        /// 耗时（毫秒）
        /// 设备 IP（可为空）
        void WriteRgv(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, bool success = true, long elapsedMs = 0,
            string? ipAddress = null);

        /// 写 PLC 设备交互日志（连 PLC、读 DB600、写 DB500、发送缓存下发等）。
        /// 风险等级
        /// 功能模块，如 "PLC/PLC1"
        /// 动作名称，如 "Connect"、"ReadDb"
        /// 日志摘要
        /// 详细信息（报文 hex），可为空
        /// 操作对象，可为空
        /// 是否成功
        /// 耗时（毫秒）
        /// 设备 IP（可为空）
        void WritePlc(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, bool success = true, long elapsedMs = 0,
            string? ipAddress = null);

        /// 写用户操作日志（前端调用写接口时由中间件自动记录，也可手工调用）。
        /// 风险等级
        /// 功能模块
        /// 动作名称，如 "POST /api/task"
        /// 日志摘要
        /// 请求体等详细信息，可为空
        /// 操作对象，可为空
        /// 用户编号，未接登录时为空
        /// 用户名
        /// 客户端 IP
        /// 是否成功
        /// 耗时（毫秒）
        void WriteUserOperation(LogRiskLevel riskLevel, string module, string action, string content,
            string? detail = null, string? target = null, string? userId = null, string? userName = null,
            string? ipAddress = null, bool success = true, long elapsedMs = 0);

        /// 写异常日志：摘要取异常信息，详细信息带完整堆栈，适合 catch 块里一行调用。
        /// 日志分类
        /// 风险等级
        /// 功能模块
        /// 动作名称
        /// 日志摘要
        /// 异常对象（ToString() 的结果会写进 detail）
        /// 操作对象，可为空
        void WriteException(LogCategory category, LogRiskLevel riskLevel, string module, string action,
            string content, Exception exception, string? target = null);
    }
}
