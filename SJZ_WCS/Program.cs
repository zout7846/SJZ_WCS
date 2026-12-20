using Autofac;
using Autofac.Extensions.DependencyInjection;
using Interface.Logs;
using Microsoft.Extensions.Hosting;
using Model.Logs;
using Scalar.AspNetCore;
using SJZ_WCS.Config;
using SJZ_WCS.Middleware;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// 业务日志直接调用 ILogService；框架日志由适配器转入同一套自定义日志。
builder.Logging.ClearProviders();
builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider, Service.Logging.CustomLoggerProvider>();

/// 控制器 + OpenAPI 文档。接口直接输出中文，不转成 \uXXXX 转义。
builder.Services.AddControllers()
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
builder.Services.AddOpenApi();
builder.Services.AddHttpClient("GuolongWms", client =>
    client.Timeout = TimeSpan.FromSeconds(Math.Clamp(builder.Configuration.GetValue("Wms:TimeoutSeconds", 10), 1, 60)));

/// 跨域：前端 dist 独立部署（如 5173 / 其他机器）时允许跨域调用。
/// 默认允许全部来源；如要收紧，在 appsettings 里配置 Cors:AllowedOrigins: ["http://ip:port"]。
string[]? corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (corsOrigins != null && corsOrigins.Length > 0)
        {
            policy.WithOrigins(corsOrigins);
        }
        else
        {
            policy.AllowAnyOrigin();
        }

        policy.AllowAnyHeader();
        policy.AllowAnyMethod();
    });
});

/// 后台服务（PLC 连接监视）异常时只记日志，不让整个应用退出
builder.Services.Configure<HostOptions>(options =>
{
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});

/// 用 Autofac 接管依赖注入：单例服务、SqlSugar、PLC 配置都在 AutofacModuleRegister 里注册
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
{
    containerBuilder.RegisterModule(new AutofacModuleRegister());
});

WebApplication app = builder.Build();

/// 跨域必须放在接口日志中间件之前
app.UseCors();

/// 接口日志：GET 请求记系统日志、写请求记用户操作日志（同步落库，失败不影响接口）
app.UseMiddleware<ApiLogMiddleware>();

// 日志服务（单例）。启动阶段的日志也走它，直接写入 SysLog 表。
ILogService logService = app.Services.GetRequiredService<ILogService>();

// 拆垛数量台账数量变更日志出口（静态服务），用于追溯数量被哪一步抬高。
Service.Tasks.DestackQuantityStore.Logger = logService;

/// 初始化数据库；设备配置从数据库读取，初始化失败时不能启动设备服务。
try
{
    SugarConfig.InitDatabase(app.Services);
    logService.WriteSystem(LogRiskLevel.Low, "启动", "InitDatabase",
        "数据库初始化完成", target: "sjz_wcs");
}
catch (Exception ex)
{
    logService.WriteException(LogCategory.System, LogRiskLevel.High, "启动", "InitDatabase",
        "数据库初始化失败，应用无法启动", ex, "sjz_wcs");
    throw;
}

logService.WriteSystem(LogRiskLevel.Low, "启动", "Startup",
    $"应用启动成功，环境 {app.Environment.EnvironmentName}", target: string.Join(";", app.Urls));

/// OpenAPI 文档和 Scalar 调试界面：不限制开发环境，发布后同样可用。
/// 内网部署默认开放；如需在生产关闭，可在 appsettings 配置 OpenApi:Enabled=false。
if (builder.Configuration.GetValue("OpenApi:Enabled", true))
{
    /// OpenAPI 文档：/openapi/v1.json
    app.MapOpenApi();

    /// Scalar 调试界面：/scalar/v1
    app.MapScalarApiReference(options =>
    {
        options.WithLocalization(new ScalarLocalizationOptions { Locale = "zh-CN" });

        options.WithTitle("SJZ WCS 接口文档");
        options.WithProxy(null!);
    });
}

/// 内网 WCS 接口走 HTTP 直连，不做 HTTPS 跳转
app.MapControllers();

app.Run();
