namespace Model.Protocol
{
    /// <summary>拆垛 DB600：PLC → WCS；完整读取 794 字节。地址来源：2026-12-15 拆垛 PLC 发送上位机数据 PDF。</summary>
    public class DestackerDb600
    {
        // DB600 0.0，PLC 心跳；5Hz 时钟。
        public bool Heartbeat { get; set; }

        // 出库顶升位申请[0]，起始字节 2。
        public DestackerOutboundPutInfo Outbound0 { get; set; } = new DestackerOutboundPutInfo();

        // 出库顶升位申请[1]，起始字节 34。
        public DestackerOutboundPutInfo Outbound1 { get; set; } = new DestackerOutboundPutInfo();

        // 拆垛位产品信息申请[0]，起始字节 66。
        public DestackerProductRequestInfo ProductRequest0 { get; set; } = new DestackerProductRequestInfo();

        // 拆垛位产品信息申请[1]，起始字节 94。
        public DestackerProductRequestInfo ProductRequest1 { get; set; } = new DestackerProductRequestInfo();

        // 拆垛完成申请[0]，起始字节 122；结构与产品信息申请相同（左右托盘号 + 申请标志）。
        public DestackerProductRequestInfo UnstackRequest0 { get; set; } = new DestackerProductRequestInfo();

        // 拆垛完成申请[1]，起始字节 150。
        public DestackerProductRequestInfo UnstackRequest1 { get; set; } = new DestackerProductRequestInfo();

        // 拆垛完成托盘出申请[0]，起始字节 178。
        public DestackerUnstackDonePutInfo UnstackDone0 { get; set; } = new DestackerUnstackDonePutInfo();

        // 第一组拣选口空闲状态，222.0（6101）。
        public bool PickStationIdle0 { get; set; }

        // 拆垛完成托盘出申请[1]，起始字节 224。
        public DestackerUnstackDonePutInfo UnstackDone1 { get; set; } = new DestackerUnstackDonePutInfo();

        // 第二组拣选口空闲状态，268.0（6201）。
        public bool PickStationIdle1 { get; set; }

        // 垒盘空托盘入库申请[0]，起始字节 270。
        public DestackerStackPutInfo Stack0 { get; set; } = new DestackerStackPutInfo();

        // 垒盘空托盘入库申请[1]，起始字节 456。
        public DestackerStackPutInfo Stack1 { get; set; } = new DestackerStackPutInfo();

        // 642～785 字节为 PLC 实时填充的工位托盘号，键是工位号。
        public Dictionary<int, string> StationPalletNos { get; set; } = new Dictionary<int, string>();

        // 安全门1状态，786.0（61站群）；1=打开，0=关闭。
        public short SafetyDoor1Status { get; set; }

        // 安全门1状态标志位，788.0；异常恢复时由 WCS 清0。
        public short SafetyDoor1Flag { get; set; }

        // 安全门2状态，790.0（62站群）；1=打开，0=关闭。
        public short SafetyDoor2Status { get; set; }

        // 安全门2状态标志位，792.0；异常恢复时由 WCS 清0。
        public short SafetyDoor2Flag { get; set; }

    }

    /// <summary>出库至拆垛位申请；偏移相对所属区块起点，Int 为 2 字节，String[10] 为 12 字节。</summary>
    public class DestackerOutboundPutInfo
    {
        // 左侧拆垛位空闲，偏移 0.0。
        public bool LeftIdle { get; set; }

        // 左侧请求出盘至RGV，偏移 0.1。顶升位出至拆垛位的 RGV/PLC 交互信号，WCS 不参与判定。
        // 属性名保留兼容旧接口，实际设备为RGV。
        public bool LeftRequestOutToAgv { get; set; }

        // 左侧出库申请中的托盘号，偏移 2.0。
        public string LeftPalletNo { get; set; } = "";

        // 左侧拆垛位申请任务标志位，偏移 14.0；PLC 置 1，WCS 收到后清 0。
        public short LeftRequestFlag { get; set; }

        // 右侧拆垛位空闲，偏移 16.0。
        public bool RightIdle { get; set; }

        // 右侧请求出盘至RGV，偏移 16.1。
        // 属性名保留兼容旧接口，实际设备为RGV。
        public bool RightRequestOutToAgv { get; set; }

        // 右侧出库申请中的托盘号，偏移 18.0。
        public string RightPalletNo { get; set; } = "";

        // 右侧拆垛位申请任务标志位，偏移 30.0；PLC 置 1，WCS 收到后清 0。
        public short RightRequestFlag { get; set; }

    }

    /// <summary>拆垛完成托盘出申请；偏移相对所属区块起点，Int 为 2 字节，String[10] 为 12 字节。</summary>
    public class DestackerUnstackDonePutInfo
    {
        // 左侧拆垛完成托盘请求出，偏移 0.0。
        public bool LeftRequestOut { get; set; }

        // 左侧拆整盘拆零盘，偏移 2.0；1=整盘，2=零盘。
        public short LeftWholePallet { get; set; }

        // 左侧已拆数量，偏移 4.0。
        public short LeftBoxCount { get; set; }

        // 左侧托盘类型，偏移 6.0。
        public short LeftPalletType { get; set; }

        // 左侧托盘号，偏移 8.0。
        public string LeftPalletNo { get; set; } = "";

        // 左侧拆垛完成申请任务标志位，偏移 20.0；PLC 置 1，WCS 收到后清 0。
        public short LeftRequestFlag { get; set; }

        // 右侧拆垛完成托盘请求出，偏移 22.0。
        public bool RightRequestOut { get; set; }

        // 右侧拆整盘拆零盘，偏移 24.0；1=整盘，2=零盘。
        public short RightWholePallet { get; set; }

        // 右侧已拆数量，偏移 26.0。
        public short RightBoxCount { get; set; }

        // 右侧托盘类型，偏移 28.0。
        public short RightPalletType { get; set; }

        // 右侧托盘号，偏移 30.0。
        public string RightPalletNo { get; set; } = "";

        // 右侧拆垛完成申请任务标志位，偏移 42.0；PLC 置 1，WCS 收到后清 0。
        public short RightRequestFlag { get; set; }

    }

    /// <summary>垒盘空托盘入库申请；偏移相对所属区块起点，Int 为 2 字节，String[10] 为 12 字节。</summary>
    public class DestackerStackPutInfo
    {
        // 空盘允许进盘，偏移0.0。
        public bool EmptyPalletInAllowed { get; set; }

        // 空盘进盘完成，偏移0.1；本版由Int改为Bool。
        public bool EmptyPalletInDone { get; set; }

        // 拣选口空闲状态，偏移0.2；1表示空闲。
        public bool PickStationIdle { get; set; }

        // 空盘组请求入库，偏移0.3。
        public bool EmptyPalletFullRequestOut { get; set; }

        // 空盘组入库类型，偏移1.0；Byte，1=空托盘组入库。
        public short TaskType { get; set; }

        // 托盘数量，偏移2.0。
        public short PalletCount { get; set; }

        // 托盘号1，偏移4.0。
        public string PalletNo1 { get; set; } = "";

        // 托盘号2，偏移16.0。
        public string PalletNo2 { get; set; } = "";

        // 托盘号3，偏移28.0。
        public string PalletNo3 { get; set; } = "";

        // 托盘号4，偏移40.0。
        public string PalletNo4 { get; set; } = "";

        // 托盘号5，偏移52.0。
        public string PalletNo5 { get; set; } = "";

        // 托盘号6，偏移64.0。
        public string PalletNo6 { get; set; } = "";

        // 托盘号7，偏移76.0。
        public string PalletNo7 { get; set; } = "";

        // 托盘号8，偏移88.0。
        public string PalletNo8 { get; set; } = "";

        // 托盘号9，偏移100.0。
        public string PalletNo9 { get; set; } = "";

        // 托盘号10，偏移112.0。
        public string PalletNo10 { get; set; } = "";

        // 托盘号11，偏移124.0。
        public string PalletNo11 { get; set; } = "";

        // 托盘号12，偏移136.0。
        public string PalletNo12 { get; set; } = "";

        // 托盘号13，偏移148.0。
        public string PalletNo13 { get; set; } = "";

        // 托盘号14，偏移160.0。
        public string PalletNo14 { get; set; } = "";

        // 托盘号15，偏移172.0。
        public string PalletNo15 { get; set; } = "";

        // 空盘组请求入库申请标志位，偏移184.0；PLC置1，上位机处理后清0。
        public short RequestFlag { get; set; }

    }

    /// <summary>拆垛位产品信息申请；偏移相对所属区块起点，Int 为 2 字节，String[10] 为 12 字节。</summary>
    public class DestackerProductRequestInfo
    {
        // 左侧托盘号，偏移 0.0。
        public string LeftPalletNo { get; set; } = "";

        // 左侧拆垛位产品信息申请标志位，偏移 12.0；PLC 置 1，WCS 收到后清 0。
        public short LeftRequestFlag { get; set; }

        // 右侧托盘号，偏移 14.0。
        public string RightPalletNo { get; set; } = "";

        // 右侧拆垛位产品信息申请标志位，偏移 26.0；PLC 置 1，WCS 收到后清 0。
        public short RightRequestFlag { get; set; }

    }

}
