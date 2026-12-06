using System;

namespace Service.Tasks
{
    /// <summary>
    /// 2026-12-05 点位下每台拆垛 PLC 的工位归属。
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
        public static int OutBlockStart(int blockIndex) => 66 + blockIndex * 46;

        public static int OutSideOffset(int blockIndex, bool right) => OutBlockStart(blockIndex) + (right ? 22 : 0);

        // DB600 垒盘空托盘入库申请：每台 186 字节。
        public static int StackBlockStart(int stackIndex) => 158 + stackIndex * 186;

        // DB600 拆垛位产品信息申请：每块 28 字节，左右各 14 字节。
        public static int ProductRequestBlockStart(int blockIndex) => 530 + blockIndex * 28;

        public static int ProductRequestSideOffset(int blockIndex, bool right)
            => ProductRequestBlockStart(blockIndex) + (right ? 14 : 0);

        // DB500 拆垛位信息：每块 120 字节，左右各 60 字节。
        public static int ProductWriteBlockStart(int blockIndex) => 2 + blockIndex * 120;

        public static int ProductWriteSideOffset(int blockIndex, bool right)
            => ProductWriteBlockStart(blockIndex) + (right ? 60 : 0);

        // DB600 拆垛数量：6105/6106/6205/6206 = 730/732/734/736。
        public static int DestackCountOffset(int blockIndex, bool right) => 730 + blockIndex * 4 + (right ? 2 : 0);

        // DB600 拣选口空闲位：第一组 110，第二组 156。
        public static int PickIdleOffset(int blockIndex) => 110 + blockIndex * 46;

        // DB600 工位托盘号：拣选口第一组 586、第二组 670；接货顶升位第一组 598/610、第二组 682/694。
        public static int PickPalletOffset(int blockIndex) => 586 + blockIndex * 84;

        public static int PickupPalletOffset(int blockIndex) => 598 + blockIndex * 84;

        // DB500 RGV 异常状态：第一台车 424，第二台车 442。
        public static int RgvFaultOffset(int rgvIndex) => 424 + rgvIndex * 18;

        // DB500 扫码信息：第一组 242，第二组 246。
        public static int ScanOffset(int blockIndex) => 242 + blockIndex * 4;
    }
}
