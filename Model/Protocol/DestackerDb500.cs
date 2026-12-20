namespace Model.Protocol
{
    /// <summary>拆垛 DB500：WCS → PLC；业务写拆垛位信息、拆垛完成确认、扫码信息和 RGV 对比。地址来源：2026-12-15 拆垛接收上位机数据 PDF。</summary>
    public class DestackerDb500
    {
        // 拆垛位信息[0]，起始字节 2。
        public DestackerStationInfo Station0 { get; set; } = new DestackerStationInfo();

        // 拆垛位信息[1]，起始字节 122。
        public DestackerStationInfo Station1 { get; set; } = new DestackerStationInfo();

        // 拆垛完成申请信息[0]，起始字节 242。
        public DestackerCompleteConfirmInfo Complete0 { get; set; } = new DestackerCompleteConfirmInfo();

        // 拆垛完成申请信息[1]，起始字节 250。
        public DestackerCompleteConfirmInfo Complete1 { get; set; } = new DestackerCompleteConfirmInfo();

        // 扫码信息[0]，起始字节 258。
        public DestackerScanInfo Scan0 { get; set; } = new DestackerScanInfo();

        // 扫码信息[1]，起始字节 264。
        public DestackerScanInfo Scan1 { get; set; } = new DestackerScanInfo();

        // RGV对比状态[0]，起始字节 270（RGV01，IP 204）。
        public DestackerRgvCompareInfo RgvCompare0 { get; set; } = new DestackerRgvCompareInfo();

        // RGV对比状态[1]，起始字节 288（RGV02，IP 200）。
        public DestackerRgvCompareInfo RgvCompare1 { get; set; } = new DestackerRgvCompareInfo();

    }

    /// <summary>拆垛完成申请信息：左右侧确认信号和收到标志；偏移相对所属区块起点。</summary>
    public class DestackerCompleteConfirmInfo
    {
        // 左侧拆垛完成上位机确认信号，偏移 0.0；0=通用入库，1=空托盘入库，2=托盘号不一致。
        public short LeftConfirm { get; set; }

        // 左侧拆垛完成收到标志位，偏移 2.0；上位机发送为 1，PLC 接收后改为 0。
        public short LeftReceivedFlag { get; set; }

        // 右侧拆垛完成上位机确认信号，偏移 4.0。
        public short RightConfirm { get; set; }

        // 右侧拆垛完成收到标志位，偏移 6.0。
        public short RightReceivedFlag { get; set; }

    }

    /// <summary>RGV对比状态；偏移相对所属区块起点。</summary>
    public class DestackerRgvCompareInfo
    {
        // 托盘号，偏移 0.0。
        public string PalletNo { get; set; } = "";

        // 托盘异常类型，偏移 12.0。
        public short ExceptionType { get; set; }

        // 托盘异常状态，偏移 14.0；1=托盘异常，0=托盘正常。
        public short ExceptionStatus { get; set; }

        // 收到标志位，偏移 16.0；WCS 最后写 1，PLC 接收后清 0。
        public short RgvReceivedFlag { get; set; }

    }

    /// <summary>
    /// 拆垛位信息：每组左右两侧各 58 字节业务数据 + 2 字节收到标志。
    /// 偏移相对所属区块起点，Int 为 2 字节，String[10] 为 12 字节。
    /// </summary>
    public class DestackerStationInfo
    {
        // 左侧产品箱码，偏移 0.0。
        public string LeftProductBoxCode { get; set; } = "";

        // 左侧产品信息，偏移 12.0。
        public short LeftProductType { get; set; }

        // 左侧托盘箱数，偏移 14.0。
        public short LeftPalletCount { get; set; }

        // 左侧拆整盘拆零盘，偏移 16.0；1=整盘，2=零盘。
        public short LeftWholePallet { get; set; }

        // 左侧拆垛箱数，偏移 18.0。
        public short LeftBoxCount { get; set; }

        // 左侧托盘号，偏移 20.0。
        public string LeftPalletNo { get; set; } = "";

        // 左侧纸箱长，偏移 32.0。
        public short LeftCartonLength { get; set; }

        // 左侧纸箱宽，偏移 34.0。
        public short LeftCartonWidth { get; set; }

        // 左侧纸箱高，偏移 36.0。
        public short LeftCartonHeight { get; set; }

        // 左侧X轴抓取偏移量，偏移 38.0。
        public short LeftGrabOffsetX { get; set; }

        // 左侧Y轴抓取偏移量，偏移 40.0。
        public short LeftGrabOffsetY { get; set; }

        // 左侧Z轴抓取偏移量，偏移 42.0。
        public short LeftGrabOffsetZ { get; set; }

        // 左侧备用1，偏移 44.0。
        public short LeftReserved1 { get; set; }

        // 左侧备用2，偏移 46.0。
        public short LeftReserved2 { get; set; }

        // 左侧备用3，偏移 48.0。
        public short LeftReserved3 { get; set; }

        // 左侧备用4，偏移 50.0。
        public short LeftReserved4 { get; set; }

        // 左侧启用扫箱码功能，偏移 52.0。
        public short LeftEnableBoxCode { get; set; }

        // 左侧启用扫监管码功能，偏移 54.0。
        public short LeftEnableRegulatoryCode { get; set; }

        // 左侧启用扫三期功能，偏移 56.0。
        public short LeftEnableThreeDates { get; set; }

        // 左侧收到标志位，偏移 58.0；WCS 最后写 1，PLC 接收后清 0。
        public short LeftReceivedFlag { get; set; }

        // 右侧产品箱码，偏移 60.0。
        public string RightProductBoxCode { get; set; } = "";

        // 右侧产品信息，偏移 72.0。
        public short RightProductType { get; set; }

        // 右侧托盘箱数，偏移 74.0。
        public short RightPalletCount { get; set; }

        // 右侧拆整盘拆零盘，偏移 76.0；1=整盘，2=零盘。
        public short RightWholePallet { get; set; }

        // 右侧拆垛箱数，偏移 78.0。
        public short RightBoxCount { get; set; }

        // 右侧托盘号，偏移 80.0。
        public string RightPalletNo { get; set; } = "";

        // 右侧纸箱长，偏移 92.0。
        public short RightCartonLength { get; set; }

        // 右侧纸箱宽，偏移 94.0。
        public short RightCartonWidth { get; set; }

        // 右侧纸箱高，偏移 96.0。
        public short RightCartonHeight { get; set; }

        // 右侧X轴抓取偏移量，偏移 98.0。
        public short RightGrabOffsetX { get; set; }

        // 右侧Y轴抓取偏移量，偏移 100.0。
        public short RightGrabOffsetY { get; set; }

        // 右侧Z轴抓取偏移量，偏移 102.0。
        public short RightGrabOffsetZ { get; set; }

        // 右侧备用1，偏移 104.0。
        public short RightReserved1 { get; set; }

        // 右侧备用2，偏移 106.0。
        public short RightReserved2 { get; set; }

        // 右侧备用3，偏移 108.0。
        public short RightReserved3 { get; set; }

        // 右侧备用4，偏移 110.0。
        public short RightReserved4 { get; set; }

        // 右侧启用扫箱码功能，偏移 112.0。
        public short RightEnableBoxCode { get; set; }

        // 右侧启用扫监管码功能，偏移 114.0。
        public short RightEnableRegulatoryCode { get; set; }

        // 右侧启用扫三期功能，偏移 116.0。
        public short RightEnableThreeDates { get; set; }

        // 右侧收到标志位，偏移 118.0；WCS 最后写 1，PLC 接收后清 0。
        public short RightReceivedFlag { get; set; }

    }

    /// <summary>扫码信息；偏移相对所属区块起点，Int 为 2 字节。</summary>
    public class DestackerScanInfo
    {
        // 扫码信息合格不合格，偏移 0.0；1=合格，2=不合格。
        public short Result { get; set; }

        // 扫码信息收到标志位，偏移 2.0；WCS 最后写 1，PLC 接收后清 0。
        public short ReceivedFlag { get; set; }

        // 扫码信息超时报警，偏移 4.0；1=超时报警，2=补发成功，数据清零。
        public short TimeoutAlarm { get; set; }

    }

}
