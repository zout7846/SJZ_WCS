using Autofac;
using Interface.Logs;
using Interface.PLC;
using Interface.Scan;
using Interface.Scheduling;
using Interface.Users;
using Microsoft.Extensions.Hosting;
using Model.PLC;
using Service.Logging;
using Service.PLC;
using Service.RGV;
using Service.Scan;
using Service.Tasks;
using Service.Users;
using SqlSugar;

namespace SJZ_WCS.Config
{
    /// <summary>
    /// Autofac 模块注册类：数据库、PLC 配置、业务服务、后台服务统一在这里注册（全部单例）。
    /// <para>
    /// PlcBackgroundService 统一启动各期 PLC、RGV、TCP 和任务调度循环。
    /// </para>
    /// </summary>
    public class AutofacModuleRegister : Module
    {
        protected override void Load(ContainerBuilder builder)
        {
            /// 1. SqlSugar：SqlSugarScope 是线程安全的单例客户端，Controller / 后台服务共用
            builder.Register(c =>
            {
                IConfiguration configuration = c.Resolve<IConfiguration>();
                return SugarConfig.GetInstance(configuration);
            }).As<ISqlSugarClient>().SingleInstance();

            /// 2. 启动时从数据库读取设备配置。修改数据库后需重启应用。
            builder.Register(c =>
            {
                ISqlSugarClient db = c.Resolve<ISqlSugarClient>();
                return DeviceConfiguration.Load(db);
            }).As<List<PlcConfig>>().SingleInstance();

            /// 3. 日志服务：直接写 SysLog 表，不再有队列/落库后台服务
            builder.RegisterType<LogService>().As<ILogService>().SingleInstance();

            /// 4. PLC 服务：连接 + 读写 + 快照 + 发送缓存 + 重连，原来 4 个接口合成这一个
            builder.RegisterType<PlcService>().As<IPlcService>().SingleInstance();
            builder.RegisterType<PhaseOperations>().SingleInstance();

            /// RGV 协议复用既有 S7 连接；单例保持每车采集/下发互斥和快照缓存。
            builder.RegisterType<RgvService>().As<IRgvService>().AsSelf().SingleInstance();

            /// 5. 任务调度服务：任务状态机推进
            builder.RegisterType<WmsTaskClient>().As<IWmsTaskClient>().SingleInstance();
            builder.RegisterType<RgvTraffic>().SingleInstance();
            builder.RegisterType<Plc1Business>().SingleInstance();
            builder.RegisterType<Plc2Business>().SingleInstance();
            builder.RegisterType<Plc3Business>().SingleInstance();
            builder.RegisterType<Plc4Business>().SingleInstance();
            builder.RegisterType<TaskScheduling>().As<ITaskSchedulingService>().AsSelf().SingleInstance();

            /// 6. 扫码上报服务：接收上位机上报的产品信息，校验后写 scanrecord 表
            builder.RegisterType<ScanRecordService>().As<IScanRecordService>().SingleInstance();

            /// 7. 系统用户服务：登录校验（库内明文密码比对），日志里的操作人来自这里
            builder.RegisterType<UserService>().As<IUserService>().SingleInstance();

            /// 8. 由同一宿主管理各期连接和任务循环的启停。
            builder.RegisterType<PlcBackgroundService>().As<IHostedService>().SingleInstance();
            builder.RegisterType<RgvBackgroundService>().SingleInstance();
            builder.RegisterType<TaskSchedulingBackgroundService>().SingleInstance();

            /// 9. 国内模式扫码记录自动上报 WMS：PLC 合格已先回写，WMS 上报失败按间隔自动重发。
            builder.RegisterType<WmsScanReportBackgroundService>().As<IHostedService>().SingleInstance();
        }
    }
}
