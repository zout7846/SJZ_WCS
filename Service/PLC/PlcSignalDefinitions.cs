using System;
using System.Collections.Generic;

namespace Service.PLC
{
    /// <summary>单个协议点位的静态定义。</summary>
    public sealed class SignalDef
    {
        public SignalDef(int dbNumber, int stationNo, string signalName, string dataType, string offset, int length)
        {
            DbNumber = dbNumber;
            StationNo = stationNo;
            SignalName = signalName;
            DataType = dataType;
            Offset = offset;
            Length = length;

            string[] parts = offset.Split('.');
            ByteOffset = int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
            Bit = parts.Length > 1 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
        }

        // DB 块号：500 = WCS→PLC 写入块，600 = PLC→WCS 只读块
        public int DbNumber { get; }

        // 工位编号（基准段 61xx / 62xx）
        public int StationNo { get; }

        // 信号名称（与协议表「名称」列一致）
        public string SignalName { get; }

        // 数据类型：bool / int / string[N]
        public string DataType { get; }

        // 偏移量（起始位），格式「字节.位」，如 64.1
        public string Offset { get; }

        // 该点位占用的字节数（bool 为 1 字节，位号在 Bit）
        public int Length { get; }

        // 偏移量整数部分：DB 内起始字节
        public int ByteOffset { get; }

        // 偏移量小数部分：bool 在该字节内的位号（0~7），非 bool 恒为 0
        public int Bit { get; }
    }

    /// <summary>
    /// 2026-12-15 拆垛协议点位。
    /// 四台拆垛 PLC 使用完全相同的 DB500 / DB600 偏移，只有工位号按设备序号增加 200
    /// （PLC1 61xx/62xx，PLC2 63xx/64xx，PLC3 65xx/66xx，PLC4 67xx）。
    /// DB500 完整长度 306 字节，DB600 完整长度 794 字节。
    /// 无工位的心跳、扫码信息和拆垛完成确认用 stationno=0，并以名称区分分组。
    /// </summary>
    public static class PlcSignalDefinitions
    {
        // DB500 完整长度 306；业务自动写入拆垛位信息（2～241）、拆垛完成确认（242～257）和扫码信息（258～269）。
        public const int Db500Length = 306;
        public const int Db500BusinessWriteLength = 270;

        // DB600 完整长度 794；786～793 为安全门状态和状态标志位。
        public const int Db600Length = 794;

        // 工位实时托盘号从 642 开始，最后一个 6206 位于 774，占 12 字节。
        public const int StationPalletStart = 642;

        public static IReadOnlyList<SignalDef> BasePoints { get; } = BuildBasePoints();

        private static List<SignalDef> BuildBasePoints()
        {
            List<SignalDef> points = new List<SignalDef>();
            void Add(int db, int station, string name, string type, string offset, int length)
                => points.Add(new SignalDef(db, station, name, type, offset, length));
            void Int(int db, int station, string name, int offset)
                => Add(db, station, name, "int", offset + ".0", 2);
            void Bool(int db, int station, string name, int offset, int bit)
                => Add(db, station, name, "bool", offset + "." + bit, 1);
            void Str(int db, int station, string name, int offset)
                => Add(db, station, name, "string[10]", offset + ".0", 12);

            // DB500 拆垛位信息：两组，每组左右两侧各 58 字节数据 + 2 字节收到标志。
            for (int block = 0; block < 2; block++)
            {
                int start = 2 + block * 120;
                for (int side = 0; side < 2; side++)
                {
                    int b = start + side * 60;
                    int station = 6105 + block * 100 + side;
                    string prefix = side == 0 ? "左侧" : "右侧";
                    Str(500, station, prefix + "产品箱码", b + 0);
                    Int(500, station, prefix + "产品信息", b + 12);
                    Int(500, station, prefix + "托盘箱数", b + 14);
                    Int(500, station, prefix + "拆整盘拆零盘", b + 16);
                    Int(500, station, prefix + "拆垛箱数", b + 18);
                    Str(500, station, prefix + "托盘号", b + 20);
                    Int(500, station, prefix + "纸箱长", b + 32);
                    Int(500, station, prefix + "纸箱宽", b + 34);
                    Int(500, station, prefix + "纸箱高", b + 36);
                    Int(500, station, prefix + "X轴抓取偏移量", b + 38);
                    Int(500, station, prefix + "Y轴抓取偏移量", b + 40);
                    Int(500, station, prefix + "Z轴抓取偏移量", b + 42);
                    Int(500, station, prefix + "备用1", b + 44);
                    Int(500, station, prefix + "备用2", b + 46);
                    Int(500, station, prefix + "备用3", b + 48);
                    Int(500, station, prefix + "备用4", b + 50);
                    Int(500, station, prefix + "启用扫箱码功能", b + 52);
                    Int(500, station, prefix + "启用扫监管码功能", b + 54);
                    Int(500, station, prefix + "启用扫三期功能", b + 56);
                    Int(500, station, prefix + "收到标志位", b + 58);
                }
            }

            // DB500 拆垛完成申请信息：两组各 8 字节（左右侧确认信号 + 收到标志）。
            for (int block = 0; block < 2; block++)
            {
                int b = 242 + block * 8;
                Int(500, 0, "拆垛完成申请信息[" + block + "].左侧拆垛完成上位机确认信号", b + 0);
                Int(500, 0, "拆垛完成申请信息[" + block + "].左侧拆垛完成收到标志位", b + 2);
                Int(500, 0, "拆垛完成申请信息[" + block + "].右侧拆垛完成上位机确认信号", b + 4);
                Int(500, 0, "拆垛完成申请信息[" + block + "].右侧拆垛完成收到标志位", b + 6);
            }

            // DB500 扫码信息：两组各 6 字节（结果 Int + 收到标志 Int + 超时报警 Int）。
            Int(500, 0, "扫码信息[0].扫码信息合格不合格", 258);
            Int(500, 0, "扫码信息[0].扫码信息收到标志位", 260);
            Int(500, 0, "扫码信息[0].扫码信息超时报警", 262);
            Int(500, 0, "扫码信息[1].扫码信息合格不合格", 264);
            Int(500, 0, "扫码信息[1].扫码信息收到标志位", 266);
            Int(500, 0, "扫码信息[1].扫码信息超时报警", 268);

            // DB500 RGV 比对状态：仅用于人工核对和异常复位，不随业务整块下发。
            for (int block = 0; block < 2; block++)
            {
                int b = 270 + block * 18;
                int station = 6101 + block * 100;
                Str(500, station, "RGV比对托盘号", b + 0);
                Int(500, station, "RGV托盘异常类型", b + 12);
                Int(500, station, "RGV托盘异常状态", b + 14);
                Int(500, station, "RGV比对收到标志位", b + 16);
            }

            // DB600 心跳。
            Add(600, 0, "心跳", "bool", "0.0", 1);

            // DB600 出库顶升位申请：每组左右各 16 字节，只有空闲、出盘请求、托盘号和申请标志。
            for (int block = 0; block < 2; block++)
            {
                int start = 2 + block * 32;
                int left = 6105 + block * 100;
                int right = left + 1;
                Bool(600, left, "左侧拆垛位空闲", start, 0);
                Bool(600, left, "左侧请求出盘至RGV", start, 1);
                Str(600, left, "左侧拆垛位托盘号", start + 2);
                Int(600, left, "左侧拆垛位申请任务标志位", start + 14);
                Bool(600, right, "右侧拆垛位空闲", start + 16, 0);
                Bool(600, right, "右侧请求出盘至RGV", start + 16, 1);
                Str(600, right, "右侧拆垛位托盘号", start + 18);
                Int(600, right, "右侧拆垛位申请任务标志位", start + 30);
            }

            // DB600 拆垛完成申请：每组 28 字节，左右托盘号 + 申请标志（122 / 150）。
            for (int block = 0; block < 2; block++)
            {
                int start = 122 + block * 28;
                int left = 6105 + block * 100;
                int right = left + 1;
                Str(600, left, "拆垛完成申请[" + block + "].左侧拆垛完成托盘号", start + 0);
                Int(600, left, "拆垛完成申请[" + block + "].左侧拆垛完成申请标志位", start + 12);
                Str(600, right, "拆垛完成申请[" + block + "].右侧拆垛完成托盘号", start + 14);
                Int(600, right, "拆垛完成申请[" + block + "].右侧拆垛完成申请标志位", start + 26);
            }

            // DB600 拆垛完成托盘出申请：每块 46 字节，右块尾部为拣选口空闲位（222/268）。
            for (int block = 0; block < 2; block++)
            {
                int start = 178 + block * 46;
                int left = 6105 + block * 100;
                int right = left + 1;
                int pick = 6101 + block * 100;
                Bool(600, left, "左侧拆垛完成托盘请求出", start, 0);
                Int(600, left, "左侧拆整盘拆零盘", start + 2);
                Int(600, left, "左侧已拆数量", start + 4);
                Int(600, left, "左侧托盘类型", start + 6);
                Str(600, left, "左侧托盘号", start + 8);
                Int(600, left, "左侧拆垛完成申请任务标志位", start + 20);
                Bool(600, right, "右侧拆垛完成托盘请求出", start + 22, 0);
                Int(600, right, "右侧拆整盘拆零盘", start + 24);
                Int(600, right, "右侧已拆数量", start + 26);
                Int(600, right, "右侧托盘类型", start + 28);
                Str(600, right, "右侧托盘号", start + 30);
                Int(600, right, "右侧拆垛完成申请任务标志位", start + 42);
                Bool(600, pick, "拣选口空闲状态", start + 44, 0);
            }

            // DB600 垒盘空托盘入库申请：每台叠盘机 186 字节；任务类型为 Byte（271.0 / 457.0）。
            for (int block = 0; block < 2; block++)
            {
                int start = 270 + block * 186;
                int station = 6107 + block;
                Bool(600, station, "空盘允许进盘", start, 0);
                Bool(600, station, "空盘进盘完成", start, 1);
                Bool(600, station, "拣选口空闲状态", start, 2);
                Bool(600, station, "空盘组请求入库", start, 3);
                Add(600, station, "空盘组任务类型", "byte", (start + 1) + ".0", 1);
                Int(600, station, "托盘数量", start + 2);
                for (int slot = 0; slot < 15; slot++)
                    Str(600, station, "托盘号" + (slot + 1), start + 4 + slot * 12);
                Int(600, station, "空盘组请求入库申请标志位", start + 184);
            }

            // DB600 拆垛位产品信息申请：每组 28 字节，左右托盘号 + 申请标志。
            for (int block = 0; block < 2; block++)
            {
                int start = 66 + block * 28;
                int left = 6105 + block * 100;
                int right = left + 1;
                Str(600, left, "拆垛位产品信息申请[" + block + "].左侧托盘号", start + 0);
                Int(600, left, "拆垛位产品信息申请[" + block + "].左侧拆垛位产品信息申请标志位", start + 12);
                Str(600, right, "拆垛位产品信息申请[" + block + "].右侧托盘号", start + 14);
                Int(600, right, "拆垛位产品信息申请[" + block + "].右侧拆垛位产品信息申请标志位", start + 26);
            }

            // DB600 工位实时托盘号：642 起，每个工位一个 String[10]。
            int[] palletStations = { 6101, 6102, 6103, 6105, 6106, 6107, 6108, 6201, 6202, 6203, 6205, 6206 };
            for (int i = 0; i < palletStations.Length; i++)
                Str(600, palletStations[i], "工位托盘号", 642 + i * 12);

            // DB600 安全门：门1=61站群（786/788），门2=62站群（790/792）。
            // 状态：1=打开，0=关闭；状态标志位由 WCS 异常恢复时清 0。
            Int(600, 6101, "安全门1状态", 786);
            Int(600, 6101, "安全门1状态标志位", 788);
            Int(600, 6201, "安全门2状态", 790);
            Int(600, 6201, "安全门2状态标志位", 792);

            return points;
        }

        // 快照解析与代码点位使用同一份实时工位托盘号点位。
        public static IReadOnlyList<SignalDef> StationPalletPoints { get; } = GetStationPalletPoints();

        private static List<SignalDef> GetStationPalletPoints()
        {
            List<SignalDef> points = new List<SignalDef>();
            foreach (SignalDef point in BasePoints)
            {
                if (point.DbNumber == 600 && point.SignalName == "工位托盘号")
                {
                    points.Add(point);
                }
            }
            return points;
        }
    }
}
