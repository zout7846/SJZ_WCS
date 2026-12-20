using Model.Protocol;
using Service.PLC;
using System.Text.Json.Nodes;

namespace Service.Protocol
{
    /// <summary>DB500 编解码：WCS → PLC；按 2026-12-15 地址逐字段读写。</summary>
    public static class PLCDb500Codec
    {
        public const int Length = PlcSignalDefinitions.Db500Length;

        /// <summary>解析 DB500 缓冲区；地址空隙不作为业务字段。</summary>
        public static DestackerDb500 Parse(byte[] data)
        {
            if (data.Length < Length)
            {
                throw new ArgumentException("DB500 数据不足，需要 " + Length + " 字节。", nameof(data));
            }
            DestackerDb500 model = new DestackerDb500();
            model.Station0 = ParseDestackerStationInfo(data, 2); // 拆垛位信息[0]
            model.Station1 = ParseDestackerStationInfo(data, 122); // 拆垛位信息[1]
            model.Complete0 = ParseCompleteConfirmInfo(data, 242); // 拆垛完成申请信息[0]
            model.Complete1 = ParseCompleteConfirmInfo(data, 250); // 拆垛完成申请信息[1]
            model.Scan0 = ParseDestackerScanInfo(data, 258); // 扫码信息[0]
            model.Scan1 = ParseDestackerScanInfo(data, 264); // 扫码信息[1]
            model.RgvCompare0 = ParseDestackerRgvCompareInfo(data, 270); // RGV对比状态[0]
            model.RgvCompare1 = ParseDestackerRgvCompareInfo(data, 288); // RGV对比状态[1]
            return model;
        }

        /// <summary>编码业务字段；DB500 下发须按点位切片，不能把本缓冲区作为整块覆盖。</summary>
        public static byte[] ToBytes(DestackerDb500 model)
        {
            byte[] data = new byte[Length];
            WriteDestackerStationInfo(data, 2, model.Station0);
            WriteDestackerStationInfo(data, 122, model.Station1);
            WriteCompleteConfirmInfo(data, 242, model.Complete0);
            WriteCompleteConfirmInfo(data, 250, model.Complete1);
            WriteDestackerScanInfo(data, 258, model.Scan0);
            WriteDestackerScanInfo(data, 264, model.Scan1);
            WriteDestackerRgvCompareInfo(data, 270, model.RgvCompare0);
            WriteDestackerRgvCompareInfo(data, 288, model.RgvCompare1);
            return data;
        }

        /// <summary>返回本版协议字段布局。</summary>
        public static List<DbFieldInfo> Layout()
        {
            List<DbFieldInfo> fields = new List<DbFieldInfo>();
            AddDestackerStationInfoLayout(fields, 2, "Station0");
            AddDestackerStationInfoLayout(fields, 122, "Station1");
            AddCompleteConfirmInfoLayout(fields, 242, "Complete0");
            AddCompleteConfirmInfoLayout(fields, 250, "Complete1");
            AddDestackerScanInfoLayout(fields, 258, "Scan0");
            AddDestackerScanInfoLayout(fields, 264, "Scan1");
            AddDestackerRgvCompareInfoLayout(fields, 270, "RgvCompare0");
            AddDestackerRgvCompareInfoLayout(fields, 288, "RgvCompare1");
            return fields;
        }

        /// <summary>返回中文属性名的模型副本，供接口直接显示；不参与写入。</summary>
        public static JsonNode ToChineseModel(DestackerDb500 model)
            => ChineseFieldNames.ToChinese(System.Text.Json.JsonSerializer.SerializeToNode(model)!);

        /// <summary>读取拆垛位信息：左右两侧各 58 字节业务数据。</summary>
        private static DestackerStationInfo ParseDestackerStationInfo(byte[] data, int start)
        {
            DestackerStationInfo info = new DestackerStationInfo();
            info.LeftProductBoxCode = S7Codec.ReadString(data, start + 0, 10); // 左侧产品箱码
            info.LeftProductType = S7Codec.ReadInt16(data, start + 12); // 左侧产品信息
            info.LeftPalletCount = S7Codec.ReadInt16(data, start + 14); // 左侧托盘箱数
            info.LeftWholePallet = S7Codec.ReadInt16(data, start + 16); // 左侧拆整盘拆零盘
            info.LeftBoxCount = S7Codec.ReadInt16(data, start + 18); // 左侧拆垛箱数
            info.LeftPalletNo = S7Codec.ReadPalletString(data, start + 20, 10); // 左侧托盘号
            info.LeftCartonLength = S7Codec.ReadInt16(data, start + 32); // 左侧纸箱长
            info.LeftCartonWidth = S7Codec.ReadInt16(data, start + 34); // 左侧纸箱宽
            info.LeftCartonHeight = S7Codec.ReadInt16(data, start + 36); // 左侧纸箱高
            info.LeftGrabOffsetX = S7Codec.ReadInt16(data, start + 38); // 左侧X轴抓取偏移量
            info.LeftGrabOffsetY = S7Codec.ReadInt16(data, start + 40); // 左侧Y轴抓取偏移量
            info.LeftGrabOffsetZ = S7Codec.ReadInt16(data, start + 42); // 左侧Z轴抓取偏移量
            info.LeftReserved1 = S7Codec.ReadInt16(data, start + 44); // 左侧备用1
            info.LeftReserved2 = S7Codec.ReadInt16(data, start + 46); // 左侧备用2
            info.LeftReserved3 = S7Codec.ReadInt16(data, start + 48); // 左侧备用3
            info.LeftReserved4 = S7Codec.ReadInt16(data, start + 50); // 左侧备用4
            info.LeftEnableBoxCode = S7Codec.ReadInt16(data, start + 52); // 左侧启用扫箱码功能
            info.LeftEnableRegulatoryCode = S7Codec.ReadInt16(data, start + 54); // 左侧启用扫监管码功能
            info.LeftEnableThreeDates = S7Codec.ReadInt16(data, start + 56); // 左侧启用扫三期功能
            info.LeftReceivedFlag = S7Codec.ReadInt16(data, start + 58); // 左侧收到标志位
            info.RightProductBoxCode = S7Codec.ReadString(data, start + 60, 10); // 右侧产品箱码
            info.RightProductType = S7Codec.ReadInt16(data, start + 72); // 右侧产品信息
            info.RightPalletCount = S7Codec.ReadInt16(data, start + 74); // 右侧托盘箱数
            info.RightWholePallet = S7Codec.ReadInt16(data, start + 76); // 右侧拆整盘拆零盘
            info.RightBoxCount = S7Codec.ReadInt16(data, start + 78); // 右侧拆垛箱数
            info.RightPalletNo = S7Codec.ReadPalletString(data, start + 80, 10); // 右侧托盘号
            info.RightCartonLength = S7Codec.ReadInt16(data, start + 92); // 右侧纸箱长
            info.RightCartonWidth = S7Codec.ReadInt16(data, start + 94); // 右侧纸箱宽
            info.RightCartonHeight = S7Codec.ReadInt16(data, start + 96); // 右侧纸箱高
            info.RightGrabOffsetX = S7Codec.ReadInt16(data, start + 98); // 右侧X轴抓取偏移量
            info.RightGrabOffsetY = S7Codec.ReadInt16(data, start + 100); // 右侧Y轴抓取偏移量
            info.RightGrabOffsetZ = S7Codec.ReadInt16(data, start + 102); // 右侧Z轴抓取偏移量
            info.RightReserved1 = S7Codec.ReadInt16(data, start + 104); // 右侧备用1
            info.RightReserved2 = S7Codec.ReadInt16(data, start + 106); // 右侧备用2
            info.RightReserved3 = S7Codec.ReadInt16(data, start + 108); // 右侧备用3
            info.RightReserved4 = S7Codec.ReadInt16(data, start + 110); // 右侧备用4
            info.RightEnableBoxCode = S7Codec.ReadInt16(data, start + 112); // 右侧启用扫箱码功能
            info.RightEnableRegulatoryCode = S7Codec.ReadInt16(data, start + 114); // 右侧启用扫监管码功能
            info.RightEnableThreeDates = S7Codec.ReadInt16(data, start + 116); // 右侧启用扫三期功能
            info.RightReceivedFlag = S7Codec.ReadInt16(data, start + 118); // 右侧收到标志位
            return info;
        }

        /// <summary>写入拆垛位信息缓冲区。</summary>
        private static void WriteDestackerStationInfo(byte[] data, int start, DestackerStationInfo info)
        {
            S7Codec.WriteString(data, start + 0, info.LeftProductBoxCode, 10); // 左侧产品箱码
            S7Codec.WriteInt16(data, start + 12, info.LeftProductType); // 左侧产品信息
            S7Codec.WriteInt16(data, start + 14, info.LeftPalletCount); // 左侧托盘箱数
            S7Codec.WriteInt16(data, start + 16, info.LeftWholePallet); // 左侧拆整盘拆零盘
            S7Codec.WriteInt16(data, start + 18, info.LeftBoxCount); // 左侧拆垛箱数
            S7Codec.WriteString(data, start + 20, info.LeftPalletNo, 10); // 左侧托盘号
            S7Codec.WriteInt16(data, start + 32, info.LeftCartonLength); // 左侧纸箱长
            S7Codec.WriteInt16(data, start + 34, info.LeftCartonWidth); // 左侧纸箱宽
            S7Codec.WriteInt16(data, start + 36, info.LeftCartonHeight); // 左侧纸箱高
            S7Codec.WriteInt16(data, start + 38, info.LeftGrabOffsetX); // 左侧X轴抓取偏移量
            S7Codec.WriteInt16(data, start + 40, info.LeftGrabOffsetY); // 左侧Y轴抓取偏移量
            S7Codec.WriteInt16(data, start + 42, info.LeftGrabOffsetZ); // 左侧Z轴抓取偏移量
            S7Codec.WriteInt16(data, start + 44, info.LeftReserved1); // 左侧备用1
            S7Codec.WriteInt16(data, start + 46, info.LeftReserved2); // 左侧备用2
            S7Codec.WriteInt16(data, start + 48, info.LeftReserved3); // 左侧备用3
            S7Codec.WriteInt16(data, start + 50, info.LeftReserved4); // 左侧备用4
            S7Codec.WriteInt16(data, start + 52, info.LeftEnableBoxCode); // 左侧启用扫箱码功能
            S7Codec.WriteInt16(data, start + 54, info.LeftEnableRegulatoryCode); // 左侧启用扫监管码功能
            S7Codec.WriteInt16(data, start + 56, info.LeftEnableThreeDates); // 左侧启用扫三期功能
            S7Codec.WriteInt16(data, start + 58, info.LeftReceivedFlag); // 左侧收到标志位
            S7Codec.WriteString(data, start + 60, info.RightProductBoxCode, 10); // 右侧产品箱码
            S7Codec.WriteInt16(data, start + 72, info.RightProductType); // 右侧产品信息
            S7Codec.WriteInt16(data, start + 74, info.RightPalletCount); // 右侧托盘箱数
            S7Codec.WriteInt16(data, start + 76, info.RightWholePallet); // 右侧拆整盘拆零盘
            S7Codec.WriteInt16(data, start + 78, info.RightBoxCount); // 右侧拆垛箱数
            S7Codec.WriteString(data, start + 80, info.RightPalletNo, 10); // 右侧托盘号
            S7Codec.WriteInt16(data, start + 92, info.RightCartonLength); // 右侧纸箱长
            S7Codec.WriteInt16(data, start + 94, info.RightCartonWidth); // 右侧纸箱宽
            S7Codec.WriteInt16(data, start + 96, info.RightCartonHeight); // 右侧纸箱高
            S7Codec.WriteInt16(data, start + 98, info.RightGrabOffsetX); // 右侧X轴抓取偏移量
            S7Codec.WriteInt16(data, start + 100, info.RightGrabOffsetY); // 右侧Y轴抓取偏移量
            S7Codec.WriteInt16(data, start + 102, info.RightGrabOffsetZ); // 右侧Z轴抓取偏移量
            S7Codec.WriteInt16(data, start + 104, info.RightReserved1); // 右侧备用1
            S7Codec.WriteInt16(data, start + 106, info.RightReserved2); // 右侧备用2
            S7Codec.WriteInt16(data, start + 108, info.RightReserved3); // 右侧备用3
            S7Codec.WriteInt16(data, start + 110, info.RightReserved4); // 右侧备用4
            S7Codec.WriteInt16(data, start + 112, info.RightEnableBoxCode); // 右侧启用扫箱码功能
            S7Codec.WriteInt16(data, start + 114, info.RightEnableRegulatoryCode); // 右侧启用扫监管码功能
            S7Codec.WriteInt16(data, start + 116, info.RightEnableThreeDates); // 右侧启用扫三期功能
            S7Codec.WriteInt16(data, start + 118, info.RightReceivedFlag); // 右侧收到标志位
        }

        /// <summary>加入拆垛位信息字段布局。</summary>
        private static void AddDestackerStationInfoLayout(List<DbFieldInfo> fields, int start, string prefix)
        {
            fields.Add(new DbFieldInfo(prefix + ".LeftProductBoxCode", start + 0, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".LeftProductType", start + 12, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftPalletCount", start + 14, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftWholePallet", start + 16, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftBoxCount", start + 18, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftPalletNo", start + 20, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".LeftCartonLength", start + 32, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftCartonWidth", start + 34, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftCartonHeight", start + 36, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftGrabOffsetX", start + 38, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftGrabOffsetY", start + 40, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftGrabOffsetZ", start + 42, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftReserved1", start + 44, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftReserved2", start + 46, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftReserved3", start + 48, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftReserved4", start + 50, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftEnableBoxCode", start + 52, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftEnableRegulatoryCode", start + 54, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftEnableThreeDates", start + 56, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftReceivedFlag", start + 58, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightProductBoxCode", start + 60, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".RightProductType", start + 72, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightPalletCount", start + 74, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightWholePallet", start + 76, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightBoxCount", start + 78, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightPalletNo", start + 80, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".RightCartonLength", start + 92, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightCartonWidth", start + 94, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightCartonHeight", start + 96, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightGrabOffsetX", start + 98, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightGrabOffsetY", start + 100, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightGrabOffsetZ", start + 102, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightReserved1", start + 104, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightReserved2", start + 106, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightReserved3", start + 108, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightReserved4", start + 110, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightEnableBoxCode", start + 112, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightEnableRegulatoryCode", start + 114, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightEnableThreeDates", start + 116, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightReceivedFlag", start + 118, null, DbFieldKind.Int16, 0));
        }

        /// <summary>读取拆垛完成申请信息：左右侧确认信号 + 收到标志，共 8 字节。</summary>
        private static DestackerCompleteConfirmInfo ParseCompleteConfirmInfo(byte[] data, int start)
        {
            DestackerCompleteConfirmInfo info = new DestackerCompleteConfirmInfo();
            info.LeftConfirm = S7Codec.ReadInt16(data, start + 0); // 左侧拆垛完成上位机确认信号
            info.LeftReceivedFlag = S7Codec.ReadInt16(data, start + 2); // 左侧拆垛完成收到标志位
            info.RightConfirm = S7Codec.ReadInt16(data, start + 4); // 右侧拆垛完成上位机确认信号
            info.RightReceivedFlag = S7Codec.ReadInt16(data, start + 6); // 右侧拆垛完成收到标志位
            return info;
        }

        /// <summary>写入拆垛完成申请信息缓冲区。</summary>
        private static void WriteCompleteConfirmInfo(byte[] data, int start, DestackerCompleteConfirmInfo info)
        {
            S7Codec.WriteInt16(data, start + 0, info.LeftConfirm); // 左侧拆垛完成上位机确认信号
            S7Codec.WriteInt16(data, start + 2, info.LeftReceivedFlag); // 左侧拆垛完成收到标志位
            S7Codec.WriteInt16(data, start + 4, info.RightConfirm); // 右侧拆垛完成上位机确认信号
            S7Codec.WriteInt16(data, start + 6, info.RightReceivedFlag); // 右侧拆垛完成收到标志位
        }

        /// <summary>加入拆垛完成申请信息字段布局。</summary>
        private static void AddCompleteConfirmInfoLayout(List<DbFieldInfo> fields, int start, string prefix)
        {
            fields.Add(new DbFieldInfo(prefix + ".LeftConfirm", start + 0, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftReceivedFlag", start + 2, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightConfirm", start + 4, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightReceivedFlag", start + 6, null, DbFieldKind.Int16, 0));
        }

        /// <summary>读取扫码信息。</summary>
        private static DestackerScanInfo ParseDestackerScanInfo(byte[] data, int start)
        {
            DestackerScanInfo info = new DestackerScanInfo();
            info.Result = S7Codec.ReadInt16(data, start + 0); // 扫码信息合格不合格
            info.ReceivedFlag = S7Codec.ReadInt16(data, start + 2); // 扫码信息收到标志位
            info.TimeoutAlarm = S7Codec.ReadInt16(data, start + 4); // 扫码信息超时报警
            return info;
        }

        /// <summary>写入扫码信息缓冲区。</summary>
        private static void WriteDestackerScanInfo(byte[] data, int start, DestackerScanInfo info)
        {
            S7Codec.WriteInt16(data, start + 0, info.Result); // 扫码信息合格不合格
            S7Codec.WriteInt16(data, start + 2, info.ReceivedFlag); // 扫码信息收到标志位
            S7Codec.WriteInt16(data, start + 4, info.TimeoutAlarm); // 扫码信息超时报警
        }

        /// <summary>加入扫码信息字段布局。</summary>
        private static void AddDestackerScanInfoLayout(List<DbFieldInfo> fields, int start, string prefix)
        {
            fields.Add(new DbFieldInfo(prefix + ".Result", start + 0, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".ReceivedFlag", start + 2, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".TimeoutAlarm", start + 4, null, DbFieldKind.Int16, 0));
        }

        /// <summary>读取 RGV 对比状态。</summary>
        private static DestackerRgvCompareInfo ParseDestackerRgvCompareInfo(byte[] data, int start)
        {
            DestackerRgvCompareInfo info = new DestackerRgvCompareInfo();
            info.PalletNo = S7Codec.ReadPalletString(data, start, 10); // 托盘号
            info.ExceptionType = S7Codec.ReadInt16(data, start + 12); // 托盘异常类型
            info.ExceptionStatus = S7Codec.ReadInt16(data, start + 14); // 托盘异常状态
            info.RgvReceivedFlag = S7Codec.ReadInt16(data, start + 16); // 收到标志位
            return info;
        }

        /// <summary>写入 RGV 对比状态缓冲区。</summary>
        private static void WriteDestackerRgvCompareInfo(byte[] data, int start, DestackerRgvCompareInfo info)
        {
            S7Codec.WriteString(data, start, info.PalletNo, 10); // 托盘号
            S7Codec.WriteInt16(data, start + 12, info.ExceptionType); // 托盘异常类型
            S7Codec.WriteInt16(data, start + 14, info.ExceptionStatus); // 托盘异常状态
            S7Codec.WriteInt16(data, start + 16, info.RgvReceivedFlag); // 收到标志位
        }

        /// <summary>加入 RGV 对比状态字段布局。</summary>
        private static void AddDestackerRgvCompareInfoLayout(List<DbFieldInfo> fields, int start, string prefix)
        {
            fields.Add(new DbFieldInfo(prefix + ".PalletNo", start + 0, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".ExceptionType", start + 12, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".ExceptionStatus", start + 14, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RgvReceivedFlag", start + 16, null, DbFieldKind.Int16, 0));
        }

    }
}
