using Interface.Logs;
using Model.Logs;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Model.Entities;
using Model.PLC;
using Model.Tasks;
using Service.PLC;
using SqlSugar;

namespace SJZ_WCS.Config
{
    /// SqlSugar 客户端工厂：从 appsettings.json 的 ConnectionStrings:Default 读取 MySQL 连接串
    public class SugarConfig
    {
        public static SqlSugarScope GetInstance(IConfiguration configuration)
        {
            string? connectionString = configuration.GetConnectionString("Default");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("未配置数据库连接串 ConnectionStrings:Default");
            }

            // SqlSugarScope 内部按线程/请求维护自己的连接，是官方推荐的线程安全单例用法
            SqlSugarScope db = new SqlSugarScope(
                new ConnectionConfig()
                {
                    ConnectionString = connectionString,
                    DbType = DbType.MySql,          // 数据库类型：MySQL
                    IsAutoCloseConnection = true,   // 自动释放连接
                    InitKeyType = InitKeyType.Attribute // 读取实体上的 [SugarColumn] 特性
                });

            return db;
        }

        /// <summary>
        /// 初始化数据库表、索引和点位；设备连接配置由数据库维护。
        /// </summary>
        public static void InitDatabase(IServiceProvider services)
        {
            using IServiceScope scope = services.CreateScope();
            ISqlSugarClient db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
            ILogService logService = scope.ServiceProvider.GetRequiredService<ILogService>();

            /// MySQL 下 CreateDatabase 只在库不存在时创建（本项目库名 sjz_wcs）
            db.DbMaintenance.CreateDatabase();

            // 已有任务表只补新列，不对历史列做CodeFirst结构调整。
            // 新建数据库才用完整实体建任务表。
            if (db.DbMaintenance.IsAnyTable("taskinfo", false))
            {
                EnsureTaskFlowColumns(db);
            }
            else
            {
                db.CodeFirst.InitTables<TaskInfo>();
            }

            // 已有扫码表只补新增列。历史boxcode列保留在数据库中，但新接口不再读写它。
            if (db.DbMaintenance.IsAnyTable("scanrecord", false))
            {
                if (!db.DbMaintenance.IsAnyColumn("scanrecord", "taskid", false))
                    db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN taskid BIGINT NULL");
                if (!db.DbMaintenance.IsAnyColumn("scanrecord", "stationgroup", false))
                    db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN stationgroup INT NULL");
                if (!db.DbMaintenance.IsAnyColumn("scanrecord", "palletno", false))
                    db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN palletno VARCHAR(10) NULL");
                if (!db.DbMaintenance.IsAnyColumn("scanrecord", "recognitionstatus", false))
                    db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN recognitionstatus VARCHAR(2) NULL");
                if (!db.DbMaintenance.IsAnyColumn("scanrecord", "processstatus", false))
                    db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN processstatus VARCHAR(32) NOT NULL DEFAULT '待转发'");
                if (!db.DbMaintenance.IsAnyColumn("scanrecord", "processmessage", false))
                    db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN processmessage VARCHAR(255) NULL");
                if (!db.DbMaintenance.IsAnyColumn("scanrecord", "retrycount", false))
                    db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN retrycount INT NOT NULL DEFAULT 0");
            }
            else
            {
                db.CodeFirst.InitTables<ScanRecord>();
            }

            /// 实体建表：设备信息（拆垛 PLC / RGV）+ 系统日志 + PLC 发送缓存 + 拆垛任务 + 系统用户 + 信号点位配置
            db.CodeFirst.InitTables(typeof(PLCinfo), typeof(RGVinfo), typeof(SysLog), typeof(PlcSendMsg),
                typeof(SysUser), typeof(Boxinfo), typeof(DestackerStationSetting), typeof(StackerStationSetting),
                typeof(PlcBusinessParameter), typeof(TaskPalletRecord), typeof(DestackQuantityRecord));

            /// 出库进度报文要求完整写入日志，老库 syslog.detail 的 text 列需升级为 longtext
            EnsureSysLogDetailLongText(db, logService);

            // 已有拆垛数量表只补新增列：WMS 计划数量、WMS 上报成功标记。CodeFirst 不会给已存在的表补列。
            if (db.DbMaintenance.IsAnyTable("destackquantity", false)
                && !db.DbMaintenance.IsAnyColumn("destackquantity", "planquantity", false))
                db.Ado.ExecuteCommand("ALTER TABLE destackquantity ADD COLUMN planquantity INT NOT NULL DEFAULT 0");
            if (db.DbMaintenance.IsAnyTable("destackquantity", false)
                && !db.DbMaintenance.IsAnyColumn("destackquantity", "wmsreportsuccess", false))
                db.Ado.ExecuteCommand("ALTER TABLE destackquantity ADD COLUMN wmsreportsuccess INT NOT NULL DEFAULT 0");
            if (db.DbMaintenance.IsAnyTable("destackquantity", false)
                && !db.DbMaintenance.IsAnyColumn("destackquantity", "wmsconfirmedquantity", false))
                db.Ado.ExecuteCommand("ALTER TABLE destackquantity ADD COLUMN wmsconfirmedquantity INT NULL");
            if (db.DbMaintenance.IsAnyTable("destackquantity", false)
                && !db.DbMaintenance.IsAnyColumn("destackquantity", "wmsremainingquantity", false))
                db.Ado.ExecuteCommand("ALTER TABLE destackquantity ADD COLUMN wmsremainingquantity INT NULL");

            // 扫码记录补充 WMS 回执数量：零拆回库发车前需校验确认数量与剩余数量。
            if (db.DbMaintenance.IsAnyTable("scanrecord", false)
                && !db.DbMaintenance.IsAnyColumn("scanrecord", "wmsconfirmedquantity", false))
                db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN wmsconfirmedquantity INT NULL");
            if (db.DbMaintenance.IsAnyTable("scanrecord", false)
                && !db.DbMaintenance.IsAnyColumn("scanrecord", "wmsremainingquantity", false))
                db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN wmsremainingquantity INT NULL");
            if (db.DbMaintenance.IsAnyTable("scanrecord", false)
                && !db.DbMaintenance.IsAnyColumn("scanrecord", "plcpending", false))
                db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN plcpending INT NOT NULL DEFAULT 0");
            if (db.DbMaintenance.IsAnyTable("scanrecord", false)
                && !db.DbMaintenance.IsAnyColumn("scanrecord", "plcresult", false))
                db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN plcresult INT NOT NULL DEFAULT 0");
            // 扫码来源：视觉 / 扫码枪补发 / 扫码枪上传。历史记录统一回填为视觉。
            if (db.DbMaintenance.IsAnyTable("scanrecord", false)
                && !db.DbMaintenance.IsAnyColumn("scanrecord", "scansource", false))
                db.Ado.ExecuteCommand("ALTER TABLE scanrecord ADD COLUMN scansource VARCHAR(16) NOT NULL DEFAULT '视觉'");

            // 漏扫锁定：拆垛完成发现缺口后锁定台账，后续扫码不再绑定该托盘，等待人工补录。
            if (db.DbMaintenance.IsAnyTable("destackquantity", false)
                && !db.DbMaintenance.IsAnyColumn("destackquantity", "scanlocked", false))
                db.Ado.ExecuteCommand("ALTER TABLE destackquantity ADD COLUMN scanlocked INT NOT NULL DEFAULT 0");
            if (db.DbMaintenance.IsAnyTable("destackquantity", false)
                && !db.DbMaintenance.IsAnyColumn("destackquantity", "scanstatus", false))
                db.Ado.ExecuteCommand("ALTER TABLE destackquantity ADD COLUMN scanstatus VARCHAR(32) NULL");

            if (!db.DbMaintenance.IsAnyTable("StationView", false))
            {
                db.CodeFirst.InitTables<StationView>();
            }

            EnsureDeviceConfigColumns(db);
            InitWmsInboundPorts(db);
            SeedDestackerSettings(db);
            SeedBusinessParameters(db);

            /// 任务号唯一索引兜底（见 TaskInfo.taskno 注释）
            EnsureTaskNoUniqueIndex(db, logService);

            try
            {
                EnsureBoxMaterialCodeUniqueIndex(db);
            }
            catch (Exception ex)
            {
                // 不影响设备初始化；纸箱接口会在约束就绪前拒绝新增。
                logService.WriteException(LogCategory.System, LogRiskLevel.High, "数据库初始化", "BoxIndex",
                    "纸箱物料代码唯一索引初始化失败，请检查历史重复物料代码", ex);
            }

            /// 发送缓存表补列：plcsendmsg 可能已存在，CodeFirst 不会给旧表加新列
            EnsurePlcSendMsgColumns(db, logService);

            /// 信号点位配置初始化：把协议表的点位按 4 台拆垛 PLC 展开落库

            /// 系统用户初始化：表里没有账号时建一个默认管理员（admin / 123456），方便先登录调试
            SeedSysUser(db, logService);
        }

        /// <summary>新业务字段只补缺失列，旧任务保留flowversion=0，不擅自迁移执行中的旧流程。</summary>
        private static void EnsureTaskFlowColumns(ISqlSugarClient db)
        {
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "flowversion", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN flowversion INT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "flowstep", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN flowstep INT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "orderno", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN orderno VARCHAR(255) NULL");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "pickupstation", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN pickupstation INT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "exceptionstation", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN exceptionstation INT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "avoidanceposition", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN avoidanceposition INT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "businesstype", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN businesstype INT NOT NULL DEFAULT 1");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "wholepallet", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN wholepallet INT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "palletcount", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN palletcount INT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "targetstation", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN targetstation INT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "vehicleassigned", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN vehicleassigned TINYINT(1) NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "inboundtime", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN inboundtime DATETIME NULL");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "plcdata", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN plcdata VARBINARY(58) NULL");
            else if (db.Ado.GetInt("SELECT CHARACTER_MAXIMUM_LENGTH FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'taskinfo' AND COLUMN_NAME = 'plcdata'") < 58)
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo MODIFY COLUMN plcdata VARBINARY(58) NULL");

            foreach (string column in new[] { "pendingnextstep", "destackboxcount", "actualdestackcount", "visionscancount", "inspectionresult", "completeconfirmed", "pickupfault", "pickupresetstep", "zeroremainderstate" })
                if (!db.DbMaintenance.IsAnyColumn("taskinfo", column, false))
                    db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN " + column + " INT NOT NULL DEFAULT 0");
            foreach (string column in new[] { "pickuprgvcode", "pickuptcpcode", "pickupcorrectedcode" })
                if (!db.DbMaintenance.IsAnyColumn("taskinfo", column, false))
                    db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN " + column + " VARCHAR(10) NULL");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "resendhandled", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN resendhandled TINYINT(1) NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "parenttaskid", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN parenttaskid BIGINT NOT NULL DEFAULT 0");
            if (!db.DbMaintenance.IsAnyColumn("taskinfo", "destackingstartedat", false))
                db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN destackingstartedat DATETIME NULL");

            // 旧任务保留原执行步骤，新增列只记录 WMS 的任务号、单位和重试所需数据。
            foreach ((string column, string type) in new[]
            {
                ("wmsoutboundtaskid", "BIGINT NOT NULL DEFAULT 0"),
                ("wmsinboundtaskid", "BIGINT NOT NULL DEFAULT 0"),
                ("wmsconfirmedquantity", "INT NOT NULL DEFAULT 0"),
                ("wmsscanrequired", "TINYINT(1) NOT NULL DEFAULT 0"),
                ("wmsunit", "VARCHAR(32) NULL"),
                ("wmsinboundport", "VARCHAR(64) NULL"),
                ("wmsreportcodes", "TEXT NULL")
            })
                if (!db.DbMaintenance.IsAnyColumn("taskinfo", column, false))
                    db.Ado.ExecuteCommand("ALTER TABLE taskinfo ADD COLUMN " + column + " " + type);
        }

        /// <summary>建表后补齐确认的 WMS 入库口映射。已有工位按数据库中的映射继续使用。</summary>
        public static void InitWmsInboundPorts(ISqlSugarClient db)
        {
            if (!db.DbMaintenance.IsAnyTable("wmsinboundportmapping", false))
                db.CodeFirst.InitTables<WmsInboundPortMapping>();

            // 使用现场给出的完整对应关系。6607 独占 0016，后面的 6601～6603 从 0017 开始。
            (int Station, string Port)[] mappings =
            [
                (6101, "0001"), (6102, "0002"), (6103, "0003"),
                (6201, "0004"), (6202, "0005"), (6203, "0006"),
                (6301, "0007"), (6302, "0008"), (6303, "0009"),
                (6401, "0010"), (6402, "0011"), (6403, "0012"),
                (6501, "0013"), (6502, "0014"), (6503, "0015"),
                (6607, "0016"), (6601, "0017"), (6602, "0018"), (6603, "0019"),
                (6701, "0020"), (6702, "0021"), (6703, "0022")
            ];
            HashSet<int> existing = db.Queryable<WmsInboundPortMapping>().Select(x => x.WcsStationNo).ToList().ToHashSet();
            List<WmsInboundPortMapping> missing = mappings.Where(pair => !existing.Contains(pair.Station))
                .Select(pair => new WmsInboundPortMapping
                {
                    WcsStationNo = pair.Station,
                    WmsInboundPort = pair.Port
                }).ToList();
            if (missing.Count > 0)
                db.Insertable(missing).ExecuteCommand();
        }

        /// <summary>只初始化缺失的工位设置，不覆盖界面已保存的开关、订单或路由。</summary>
        private static void SeedDestackerSettings(ISqlSugarClient db)
        {
            TaskGroup[] groups = { TaskGroup.Group1, TaskGroup.Group2, TaskGroup.Group3, TaskGroup.Group4 };
            foreach (TaskGroup group in groups)
            {
                foreach (int station in TaskGroupHelper.GetDestackStations(group))
                {
                    if (db.Queryable<DestackerStationSetting>().Any(x => x.StationNo == station)) continue;
                    DestackerStationSetting setting = new DestackerStationSetting();
                    setting.StationNo = station;
                    setting.PlcCode = TaskGroupHelper.GetPlccode(group);
                    setting.RgvCode = TaskGroupHelper.GetRgvNoByStation(station);
                    // 用户确认：异常口暂用本站群拣选口xx01；接货工位和避让坐标没有确认值。
                    setting.ExceptionStation = station / 100 * 100 + 1;
                    // 三个扫码开关由模型默认为true。业务启用需操作员明确开启。
                    db.Insertable(setting).ExecuteCommand();
                }
            }
        }

        /// <summary>只补缺失配置。坐标与未确认的拣选口状态映射统一xxxxx，不写入猜测值。</summary>
        private static void SeedBusinessParameters(ISqlSugarClient db)
        {
            foreach (TaskGroup group in new[] { TaskGroup.Group1, TaskGroup.Group2, TaskGroup.Group3, TaskGroup.Group4 })
            {
                foreach (int station in TaskGroupHelper.GetStackerStations(group))
                {
                    if (db.Queryable<StackerStationSetting>().Any(x => x.StationNo == station) == false)
                        db.Insertable(new StackerStationSetting {
                            StationNo = station, PlcCode = TaskGroupHelper.GetPlccode(group)
                        }).ExecuteCommand();
                    AddParameter(db, "工位:" + station);
                }
                foreach (int stationGroup in TaskGroupHelper.GetStationGroups(group))
                {
                    foreach (int suffix in new[] { 1, 2, 3, 5, 6 })
                        AddParameter(db, "工位:" + (stationGroup * 100 + suffix));
                }
            }
        }

        private static void AddParameter(ISqlSugarClient db, string code)
        {
            if (db.Queryable<PlcBusinessParameter>().Any(x => x.Code == code) == false)
                db.Insertable(new PlcBusinessParameter { Code = code }).ExecuteCommand();
        }

        private static void EnsureDeviceConfigColumns(ISqlSugarClient db)
        {
            (string Table, string Column, string Definition)[] columns =
            {
                ("plcinfo", "deviceno", "INT NOT NULL DEFAULT 0"),
                ("plcinfo", "timeoutms", "INT NOT NULL DEFAULT 3000"),
                ("rgvinfo", "protocol", "VARCHAR(32) NOT NULL DEFAULT 'S7'"),
                ("rgvinfo", "deviceno", "INT NOT NULL DEFAULT 0"),
                ("rgvinfo", "timeoutms", "INT NOT NULL DEFAULT 3000"),
                ("rgvinfo", "statusdb", "INT NOT NULL DEFAULT 20"),
                ("rgvinfo", "commanddb", "INT NOT NULL DEFAULT 21"),
                ("rgvinfo", "feedbackdb", "INT NOT NULL DEFAULT 22"),
                ("rgvinfo", "writeenabled", "TINYINT(1) NOT NULL DEFAULT 0")
            };

            foreach (var column in columns)
            {
                if (!db.DbMaintenance.IsAnyColumn(column.Table, column.Column, false))
                {
                    db.Ado.ExecuteCommand($"ALTER TABLE `{column.Table}` ADD COLUMN `{column.Column}` {column.Definition}");
                }
            }
        }

        /// <summary>
        /// 保证 taskinfo.taskno 有唯一索引：CodeFirst 不会给已存在的表自动补索引，
        /// 所以每次启动显式检查并在缺失时创建，作为 taskno 全局唯一的最强兜底。
        /// </summary>
        private static void EnsureTaskNoUniqueIndex(ISqlSugarClient db, ILogService logService)
        {
            const string indexName = "uk_taskinfo_taskno";
            try
            {
                var dt = db.Ado.GetDataTable($"SHOW INDEX FROM taskinfo WHERE Key_name = '{indexName}'");
                if (dt.Rows.Count > 0)
                {
                    return;
                }

                db.Ado.ExecuteCommand($"CREATE UNIQUE INDEX {indexName} ON taskinfo (taskno);");
            }
            catch (Exception ex)
            {
                /// 其它实例已抢先建好、或表暂不可用：记录但不阻断启动（应用启动不依赖该索引）
                logService.WriteException(LogCategory.System, LogRiskLevel.Medium, "数据库初始化", "TaskIndex",
                    "创建任务号唯一索引失败", ex);
            }
        }

        /// <summary>纸箱规格名称允许重复，仅物料代码保持唯一；同时清理旧的名称唯一索引。</summary>
        public static void EnsureBoxMaterialCodeUniqueIndex(ISqlSugarClient db)
        {
            const string legacyNameIndex = "uk_boxinfo_boxspecname";
            string legacySql = "SHOW INDEX FROM boxinfo WHERE Key_name = '" + legacyNameIndex + "'";
            if (db.Ado.GetDataTable(legacySql).Rows.Count > 0)
                db.Ado.ExecuteCommand($"ALTER TABLE boxinfo DROP INDEX {legacyNameIndex}");

            const string indexName = "uk_boxinfo_materialcode";
            const string indexSql = "SHOW INDEX FROM boxinfo WHERE Key_name = '" + indexName + "' AND Non_unique = 0";
            if (db.Ado.GetDataTable(indexSql).Rows.Count > 0)
                return;

            try
            {
                db.Ado.ExecuteCommand($"CREATE UNIQUE INDEX {indexName} ON boxinfo (MaterialCode)");
            }
            catch
            {
                // 多实例同时初始化时，另一个实例可能已成功创建。
                if (db.Ado.GetDataTable(indexSql).Rows.Count == 0)
                    throw;
            }
        }

        /// <summary>
        /// 老库 syslog.detail 是 text（约 64KB），存不下完整出库进度报文；幂等升级为 longtext。
        /// </summary>
        private static void EnsureSysLogDetailLongText(ISqlSugarClient db, ILogService logService)
        {
            try
            {
                var dt = db.Ado.GetDataTable(
                    "SELECT DATA_TYPE FROM information_schema.COLUMNS " +
                    "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'syslog' AND COLUMN_NAME = 'detail'");
                if (dt.Rows.Count > 0
                    && string.Equals(Convert.ToString(dt.Rows[0][0]), "longtext", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                db.Ado.ExecuteCommand("ALTER TABLE syslog MODIFY COLUMN detail LONGTEXT NOT NULL;");
                logService.WriteSystem(LogRiskLevel.Low, "数据库初始化", "AlterColumn", "syslog.detail 已升级为 longtext");
            }
            catch (Exception ex)
            {
                // 升级失败不影响启动，但完整报文可能被列长度截断。
                logService.WriteException(LogCategory.System, LogRiskLevel.Medium, "数据库初始化", "AlterColumn",
                    "syslog.detail 升级 longtext 失败", ex);
            }
        }

        /// <summary>
        /// 给已存在的 plcsendmsg 表补齐「按点位下发」所需的列。
        /// CodeFirst.InitTables 只会建表、不会给旧表加列；这里用 information_schema 判断后幂等 ALTER。
        /// 老数据 sendmode 默认 0（整块字节数组），下发逻辑完全按原方式工作，不受影响。
        /// </summary>
        private static void EnsurePlcSendMsgColumns(ISqlSugarClient db, ILogService logService)
        {
            (string Name, string Definition)[] columns =
            {
                ("sendmode", "INT NOT NULL DEFAULT 0"),
                ("stationno", "INT NOT NULL DEFAULT 0"),
                ("signalname", "VARCHAR(128) NOT NULL DEFAULT ''"),
                ("signalvalue", "VARCHAR(512) NOT NULL DEFAULT ''")
            };

            foreach ((string name, string definition) in columns)
            {
                try
                {
                    var dt = db.Ado.GetDataTable(
                        "SELECT COLUMN_NAME FROM information_schema.COLUMNS " +
                        $"WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'plcsendmsg' AND COLUMN_NAME = '{name}'");
                    if (dt.Rows.Count > 0)
                    {
                        continue;
                    }

                    db.Ado.ExecuteCommand($"ALTER TABLE plcsendmsg ADD COLUMN {name} {definition};");
                    logService.WriteSystem(LogRiskLevel.Low, "数据库初始化", "AddColumn", "plcsendmsg 已补列 " + name);
                }
                catch (Exception ex)
                {
                    // 多实例并发补列时可能已被另一实例加上，忽略即可
                    logService.WriteException(LogCategory.System, LogRiskLevel.Medium, "数据库初始化", "AddColumn",
                        "plcsendmsg 补列失败：" + name, ex);
                }
            }
        }

        /// <summary>
        /// 将 2026-11-28 PDF 的基准点位展开到四台 PLC。DB500 有 143 点，DB600 有 113 点。
        /// 非零工位按设备序号增加 200；无工位信号保持 0。
        /// 先升级完全匹配上一版的旧点位，再补缺失点位；不覆盖现场其他自定义点位。
        /// PLC IP 来自设备表，实时值保存在内存快照中。
        /// <summary>
        /// 系统用户初始化：sysuser 表里一个账号都没有时，建一个默认管理员。
        /// 账号 admin / 密码 123456（明文，按需求），供前端先登录调试；正式账号后续直接往表里加。
        /// </summary>
        private static void SeedSysUser(ISqlSugarClient db, ILogService logService)
        {
            SysUser? first = db.Queryable<SysUser>().First(x => x.id > 0);
            if (first != null)
            {
                return;
            }

            DateTime now = DateTime.Now;
            db.Insertable(new SysUser
            {
                usercode = "admin",
                username = "管理员",
                password = "123456",
                role = "管理员",
                isactive = true,
                createtime = now,
                updatetime = now
            }).ExecuteCommand();

            logService.WriteSystem(LogRiskLevel.Low, "数据库初始化", "Seed", "系统用户初始化完成");
        }
    }
}
