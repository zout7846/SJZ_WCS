using SqlSugar;

namespace Model.Entities
{
    /// <summary>拆垛及搬运任务。保存各组的执行步骤、设备路由、PLC 下发数据和 WMS 回执。</summary>
    public class TaskInfo
    {
        /// <summary>WCS 任务表自增主键。下发 RGV 时以此值作为车载 DINT 任务号。</summary>
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
        public long id { get; set; }

        /// <summary>WCS 生成的业务任务号。用于任务追踪及生成 WMS 请求流水号。</summary>
        public string taskno { get; set; } = "";

        /// <summary>任务对应的托盘号。空托盘组任务保存底部托盘号。</summary>
        public string palletno { get; set; } = "";

        /// <summary>PLC 使用的产品编号，取自该物料对应的纸箱规格。</summary>
        public int productinfo { get; set; }

        /// <summary>任务记录的托盘类型，取值见 <see cref="Model.Tasks.PalletType"/>。</summary>
        public int pallettype { get; set; }

        /// <summary>入盘和产品回复记录托盘箱数，出盘和零拣回库记录剩余箱数。</summary>
        public int boxcount { get; set; }

        /// <summary>负责处理任务的拆垛或叠盘工位号。</summary>
        public int stationno { get; set; }

        /// <summary>执行任务的 PLC 组号，范围为 1 至 4。</summary>
        public int groupno { get; set; }

        /// <summary>负责搬运的 RGV 设备编码，例如 RGV01。</summary>
        public string rgvno { get; set; } = "";

        /// <summary>任务的执行状态，取值见 <see cref="Model.Tasks.TaskStatus"/>。</summary>
        public int status { get; set; }

        /// <summary>任务来源，例如 WMS 出库、PLC 产品申请、PLC 拆垛出盘或 PLC 空盘组入库。</summary>
        public string source { get; set; } = "";

        /// <summary>按版本解释任务步骤和点位。2026-12-04 起四组统一使用 3；旧版本任务需人工核对后处理。</summary>
        public int flowversion { get; set; }

        /// <summary>当前应执行的步骤。各组业务类根据已保存的步骤在重启后继续执行。</summary>
        public int flowstep { get; set; }

        /// <summary>设备动作确认成功后要进入的步骤。发出动作前写入，确认后清零。</summary>
        public int pendingnextstep { get; set; }

        /// <summary>当前 DB22 避让重发请求是否已经响应。PLC 将申请清零后可接受下一次请求。</summary>
        public bool resendhandled { get; set; }

        /// <summary>接货核验异常。0 表示正常，1 表示托盘码不一致，2 表示识别或 TCP 扫码异常。</summary>
        public int pickupfault { get; set; }

        /// <summary>本次接货核验从 RGV DB22 读取的托盘号。</summary>
        [SugarColumn(Length = 10, IsNullable = true)]
        public string? pickuprgvcode { get; set; }

        /// <summary>本次接货核验从本车 TCP 相机读取并按 ASCII 解码的原始托盘号。</summary>
        [SugarColumn(Length = 10, IsNullable = true)]
        public string? pickuptcpcode { get; set; }

        /// <summary>操作员核对实物后录入的 TCP 托盘号。空值表示复位后重新扫码。</summary>
        [SugarColumn(Length = 10, IsNullable = true)]
        public string? pickupcorrectedcode { get; set; }

        /// <summary>接货异常处理阶段。-1 下发 RGV 异常，-2 写 PLC 异常状态，0 等待人工，1 清 PLC 异常，2 发送 RGV 复位，3 等待 RGV 恢复。</summary>
        public int pickupresetstep { get; set; }

        /// <summary>上游 WCS 任务主键，仅用于追溯；业务推进和重发不再要求父任务存在。</summary>
        public long parenttaskid { get; set; }

        /// <summary>本次计划拆垛箱数。PLC1 取 WMS 计划量减去建单前已确认量。</summary>
        public int destackboxcount { get; set; }

        /// <summary>本次从对应拆垛工位读取的 PLC 实际拆垛箱数。</summary>
        public int actualdestackcount { get; set; }

        /// <summary>本任务去重后的视觉识别成功箱数，用于与计划和 PLC 实际箱数核对。</summary>
        public int visionscancount { get; set; }

        /// <summary>该托盘在拆垛数量台账上的 WMS 已确认上传数量，仅列表展示用，不入库。</summary>
        [SugarColumn(IsIgnore = true)]
        public int wmsuploadcount { get; set; }

        /// <summary>拆垛检验结果。0 表示待判定，1 表示合格，2 表示不合格。</summary>
        public short inspectionresult { get; set; }

        /// <summary>拆垛检验结单后是否已向 DB500 写拆垛完成上位机确认信号和收到标志。0 未写，1 已写。</summary>
        public int completeconfirmed { get; set; }

        /// <summary>零拆空托确认状态。0 为未报警，1 为等待人工核对，2 为人工已恢复并允许按空托处理。</summary>
        public int zeroremainderstate { get; set; }

        /// <summary>WMS 托盘查询返回的出库任务 ID，用于出库实绩上报和零拣余货回库。</summary>
        public long wmsoutboundtaskid { get; set; }

        /// <summary>WMS 回执返回的入库任务 ID。0 表示尚未取得入库任务号。</summary>
        public long wmsinboundtaskid { get; set; }

        /// <summary>建单时 WMS 已确认的累计箱数，用于核对本次实绩上报后的累计数。</summary>
        public int wmsconfirmedquantity { get; set; }

        /// <summary>WMS 是否要求逐个监管码上报。无监管码要求时按本次实际数量上报。</summary>
        public bool wmsscanrequired { get; set; }

        /// <summary>WMS 出库任务的计量单位，零拣回库和数量上报沿用此值。</summary>
        [SugarColumn(Length = 32, IsNullable = true)]
        public string? wmsunit { get; set; }

        /// <summary>与目标拣选口对应的 WMS 入库口编码。任务保存后，回库重试继续使用此值。</summary>
        [SugarColumn(Length = 64, IsNullable = true)]
        public string? wmsinboundport { get; set; }

        /// <summary>首次发送前保存的监管码 JSON 数组。重试沿用相同内容和顺序。</summary>
        [SugarColumn(ColumnDataType = "text", IsNullable = true)]
        public string? wmsreportcodes { get; set; }

        /// <summary>WCS 开始接收本次拆垛视觉数据的时间。产品信息发布前记录。</summary>
        [SugarColumn(IsNullable = true)]
        public DateTime? destackingstartedat { get; set; }

        /// <summary>业务类型。1 为入盘或主动产品申请，2 为拆垛出盘，3 为空托盘组入库，4 为一期拆垛检验，5 为入盘产品回复。</summary>
        public int businesstype { get; set; } = 1;

        /// <summary>拆垛方式。1 为整拆，2 为零拆，0 表示业务未设置此值。</summary>
        public int wholepallet { get; set; }

        /// <summary>PLC 申报的空托盘组实际张数，用于与托盘清单核对和申请入库。</summary>
        public int palletcount { get; set; }

        /// <summary>RGV 送货目标工位号，例如拆垛位、叠盘机、拣选口或异常口。</summary>
        public int targetstation { get; set; }

        /// <summary>本任务是否已占用车辆。人工暂停或设备动作待确认时保留占用。</summary>
        public bool vehicleassigned { get; set; }

        /// <summary>货物在拣选口完成实际交接的时间，用于记录回库作业。</summary>
        [SugarColumn(IsNullable = true)]
        public DateTime? inboundtime { get; set; }

        /// <summary>WMS 出库单据号，用于查询并追溯原业务单据。</summary>
        [SugarColumn(IsNullable = true)]
        public string orderno { get; set; } = "";

        /// <summary>RGV 接货工位号。在任务开始搬运时保存，供之后的送货或重发使用。</summary>
        public int pickupstation { get; set; }

        /// <summary>接货托盘码核对异常时，RGV 使用的安全口工位号。</summary>
        public int exceptionstation { get; set; }

        /// <summary>接货异常时发给 RGV 的安全位置命令值。1 表示去设备预设的安全位置。</summary>
        public int avoidanceposition { get; set; }

        /// <summary>按本工位协议编码的 PLC 产品业务载荷。收到标志使用独立点位。</summary>
        [SugarColumn(ColumnDataType = "varbinary", Length = 58, IsNullable = true)]
        public byte[]? plcdata { get; set; }

        /// <summary>当前步骤的等待原因或最近一次失败说明。</summary>
        public string lasterror { get; set; } = "";

        /// <summary>WCS 创建本任务的时间。</summary>
        public DateTime createtime { get; set; }

        /// <summary>WCS 最近一次保存本任务的时间。</summary>
        public DateTime updatetime { get; set; }
    }
}
