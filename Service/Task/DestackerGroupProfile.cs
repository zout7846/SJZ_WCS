using System;

namespace Service.Tasks
{
    /// <summary>
    /// 2026-12-15 点位下每台拆垛 PLC 的工位归属。
    /// 四台 PLC 的 DB500 / DB600 偏移完全相同，只有工位号和 RGV 不同：
    /// PLC1 = 61xx/62xx（车1/车2），PLC2 = 63xx/64xx（车3/车4），
    /// PLC3 = 65xx/66xx（车5/车6），PLC4 = 67xx（车7，只用第一组）。
    /// </summary>
    public sealed class DestackerGroupProfile
    {
        private DestackerGroupProfile(int groupNo, string plcCode, int[] stationBases, string[] rgvCodes)
        {
            GroupNo = groupNo;
            PlcCode = plcCode;
            StationBases = stationBases;
            RgvCodes = rgvCodes;
        }

        public int GroupNo { get; }

        public string PlcCode { get; }

        // 本站群百位号，数组顺序就是 PLC 内 DB 块顺序：第一组用 DB 块 0，第二组用 DB 块 1。
        public int[] StationBases { get; }

        // 与 StationBases 一一对应的 RGV 编码。
        public string[] RgvCodes { get; }

        public int BlockCount => StationBases.Length;

        public static DestackerGroupProfile For(int groupNo)
        {
            switch (groupNo)
            {
                case 1:
                    return new DestackerGroupProfile(1, "PLC1", new[] { 61, 62 }, new[] { "RGV01", "RGV02" });
                case 2:
                    return new DestackerGroupProfile(2, "PLC2", new[] { 63, 64 }, new[] { "RGV03", "RGV04" });
                case 3:
                    return new DestackerGroupProfile(3, "PLC3", new[] { 65, 66 }, new[] { "RGV05", "RGV06" });
                case 4:
                    return new DestackerGroupProfile(4, "PLC4", new[] { 67 }, new[] { "RGV07" });
                default:
                    throw new InvalidOperationException("未定义的拆垛组：" + groupNo);
            }
        }

        /// <summary>工位号 → PLC 内 DB 块序号（0 或 1）。</summary>
        public int BlockIndexForStation(int stationNo)
        {
            int stationGroup = stationNo / 100;
            int index = stationGroup - StationBases[0];
            if (index < 0 || index >= StationBases.Length || StationBases[index] != stationGroup)
                throw new InvalidOperationException("工位 " + stationNo + " 不属于 " + PlcCode);
            return index;
        }

        /// <summary>RGV 编码 → PLC 内序号，用于异常状态点定位。</summary>
        public int RgvIndex(string rgvNo)
        {
            int index = Array.IndexOf(RgvCodes, rgvNo);
            if (index < 0) throw new InvalidOperationException(PlcCode + " 未配置该车：" + rgvNo);
            return index;
        }

        /// <summary>拆垛位尾号：5=左侧，6=右侧。</summary>
        public static bool IsRightSide(int stationNo) => stationNo % 100 == 6;

        // DB600 出库顶升位申请块：每块 32 字节，左右各 16 字节。
        public static int InboundBlockStart(int blockIndex) => 2 + blockIndex * 32;

        public static int InboundSideOffset(int blockIndex, bool right) => InboundBlockStart(blockIndex) + (right ? 16 : 0);

        // DB600 拆垛完成托盘出申请块：每块 46 字节，左右各 22 字节。
        public static int OutBlockStart(int blockIndex) => 178 + blockIndex * 46;

        public static int OutSideOffset(int blockIndex, bool right) => OutBlockStart(blockIndex) + (right ? 22 : 0);

        // DB600 垒盘空托盘入库申请：每台 186 字节。
        public static int StackBlockStart(int stackIndex) => 270 + stackIndex * 186;

        // DB600 拆垛位产品信息申请：每块 28 字节，左右各 14 字节。
        public static int ProductRequestBlockStart(int blockIndex) => 66 + blockIndex * 28;

        public static int ProductRequestSideOffset(int blockIndex, bool right)
            => ProductRequestBlockStart(blockIndex) + (right ? 14 : 0);

        // DB500 拆垛位信息：每块 120 字节，左右各 60 字节。
        public static int ProductWriteBlockStart(int blockIndex) => 2 + blockIndex * 120;

        public static int ProductWriteSideOffset(int blockIndex, bool right)
            => ProductWriteBlockStart(blockIndex) + (right ? 60 : 0);

        // DB600 拆垛数量（托盘抓取箱数）：2026-12-15 版点位，位于拆垛完成托盘出申请块内，
        // 6105/6106/6205/6206 = 182/204/228/250，表示当前拆垛托盘的已拆（抓取）数量。
        public static int DestackCountOffset(int blockIndex, bool right) => 182 + blockIndex * 46 + (right ? 22 : 0);

        // DB600 拣选口空闲位：第一组 222，第二组 268（拆垛完成托盘出申请块尾）。
        public static int PickIdleOffset(int blockIndex) => 178 + blockIndex * 46 + 44;

        // DB600 工位托盘号：2026-12-15 版从 642 起每工位 12 字节，
        // 顺序为 6101/6102/6103/6105/6106/6107/6108（第二组对应 62xx）。
        // 拣选口 6101/6201 = 642/726；接货顶升位 6102/6202 = 654/738，
        // 6102+6103 连续 24 字节正好覆盖本站群两个顶升位。
        public static int PickPalletOffset(int blockIndex) => 642 + blockIndex * 84;

        public static int PickupPalletOffset(int blockIndex) => 654 + blockIndex * 84;

        // DB500 RGV 异常状态：第一台车 284，第二台车 302。
        public static int RgvFaultOffset(int rgvIndex) => 284 + rgvIndex * 18;

        // DB500 RGV 对比状态：每台车 18 字节，第一台 270，第二台 288。
        public static int RgvCompareOffset(int rgvIndex) => 270 + rgvIndex * 18;

        // DB500 扫码信息：每组 6 字节（结果、收到标志、超时报警），第一组 258，第二组 264。
        public static int ScanOffset(int blockIndex) => 258 + blockIndex * 6;

        // DB600 拆垛完成申请：每组 28 字节，左右各 14 字节（托盘号 String[10] + 申请标志 Int）。
        public static int CompleteRequestSideOffset(int blockIndex, bool right)
            => 122 + blockIndex * 28 + (right ? 14 : 0);

        // DB500 拆垛完成申请信息：每组 8 字节，左右各 4 字节（上位机确认信号 + 收到标志位）。
        public static int CompleteConfirmOffset(int blockIndex, bool right)
            => 242 + blockIndex * 8 + (right ? 4 : 0);

        // DB600 安全门状态：门1（61站群）786，门2（62站群）790；1=打开，0=关闭。
        public static int SafetyDoorStatusOffset(int blockIndex) => 786 + blockIndex * 4;

        // DB600 安全门状态标志位：门1 788，门2 792；异常恢复时由 WCS 清0。
        public static int SafetyDoorFlagOffset(int blockIndex) => 788 + blockIndex * 4;
    }
}
