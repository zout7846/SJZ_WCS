using Interface.Logs;
using Microsoft.Extensions.Logging;
using Model.Logs;

namespace Service.Logging
{
    /// <summary>仅用于把 ASP.NET Core 等框架的 ILogger 日志送入自定义日志。</summary>
    public sealed class CustomLoggerProvider : ILoggerProvider
    {
        private readonly ILogService _logService;

        public CustomLoggerProvider(ILogService logService)
        {
            _logService = logService;
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new FrameworkLogger(_logService, categoryName);
        }

        public void Dispose()
        {
        }

        private sealed class FrameworkLogger : ILogger
        {
            private readonly ILogService _logService;
            private readonly string _categoryName;

            public FrameworkLogger(ILogService logService, string categoryName)
            {
                _logService = logService;
                _categoryName = categoryName;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                // HttpClient 工厂的传输日志（Start/Sending/Received/End processing）噪音大，
                // WMS/RGV 交互已由业务层单独记录，这里直接丢弃，避免刷屏淹没有效日志。
                if (_categoryName.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal))
                {
                    return false;
                }

                return logLevel != LogLevel.None;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel) == false)
                {
                    return;
                }

                LogRiskLevel riskLevel = LogRiskLevel.Low;
                if (logLevel == LogLevel.Warning)
                {
                    riskLevel = LogRiskLevel.Medium;
                }
                else if (logLevel >= LogLevel.Error)
                {
                    riskLevel = LogRiskLevel.High;
                }

                string content = formatter(state, exception);
                string action = logLevel.ToString();
                if (exception != null)
                {
                    _logService.WriteException(LogCategory.System, riskLevel,
                        _categoryName, action, content, exception);
                    return;
                }

                bool success = logLevel < LogLevel.Warning;
                _logService.WriteSystem(riskLevel, _categoryName, action, content, success: success);
            }
        }
    }
}
