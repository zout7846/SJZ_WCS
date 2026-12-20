using Model.Protocol;
using Service.PLC;
using System.Text.Json.Nodes;

namespace Service.Protocol
{
    /// <summary>DB600 编解码：PLC → WCS；完整读取协议字段。按 PDF 地址逐字段读写。</summary>
    public static class PLCDb600Codec
    {
        public const int Length = PlcSignalDefinitions.Db600Length;

        /// <summary>解析 DB600 缓冲区；地址空隙不作为业务字段。</summary>
        public static DestackerDb600 Parse(byte[] data, int deviceNo = 1)
        {
            if (data.Length < Length)
            {
                throw new ArgumentException("DB600 数据不足，需要 " + Length + " 字节。", nameof(data));
            }
            DestackerDb600 model = new DestackerDb600();
            model.Heartbeat = S7Codec.ReadBool(data, 0, 0);
            model.Outbound0 = ParseDestackerOutboundPutInfo(data, 2); // 出库顶升位申请[0]
            model.Outbound1 = ParseDestackerOutboundPutInfo(data, 34); // 出库顶升位申请[1]
            model.ProductRequest0 = ParseDestackerProductRequestInfo(data, 66); // 拆垛位产品信息申请[0]
            model.ProductRequest1 = ParseDestackerProductRequestInfo(data, 94); // 拆垛位产品信息申请[1]
            model.UnstackRequest0 = ParseDestackerProductRequestInfo(data, 122); // 拆垛完成申请[0]
            model.UnstackRequest1 = ParseDestackerProductRequestInfo(data, 150); // 拆垛完成申请[1]
            model.UnstackDone0 = ParseDestackerUnstackDonePutInfo(data, 178); // 拆垛完成托盘出申请[0]
            model.PickStationIdle0 = S7Codec.ReadBool(data, 222, 0); // 拣选口空闲状态（6101）
            model.UnstackDone1 = ParseDestackerUnstackDonePutInfo(data, 224); // 拆垛完成托盘出申请[1]
            model.PickStationIdle1 = S7Codec.ReadBool(data, 268, 0); // 拣选口空闲状态（6201）
            model.Stack0 = ParseDestackerStackPutInfo(data, 270); // 垒盘空托盘入库申请[0]
            model.Stack1 = ParseDestackerStackPutInfo(data, 456); // 垒盘空托盘入库申请[1]
            // 离线解析默认按 PLC1 的 61xx/62xx 编号。设备采集传实际设备号，DB 字节偏移不变。
            int stationDelta = (deviceNo - 1) * 200;
            foreach (SignalDef point in PlcSignalDefinitions.StationPalletPoints)
            {
                int offset = point.ByteOffset;
                string palletNo = "";
                // String[10] 的第一个字节是容量，第二个字节是当前长度。
                // 空串和格式错误都显示为空，避免把上次残留的字节显示为当前托盘号。
                if (data[offset] == 10 && data[offset + 1] <= 10)
                {
                    palletNo = S7Codec.ReadPalletString(data, offset, 10);
                }
                model.StationPalletNos.Add(point.StationNo + stationDelta, palletNo);
            }
            // 786～793：安全门1/2 的状态和状态标志位（20261215 版点位）。
            model.SafetyDoor1Status = S7Codec.ReadInt16(data, 786);
            model.SafetyDoor1Flag = S7Codec.ReadInt16(data, 788);
            model.SafetyDoor2Status = S7Codec.ReadInt16(data, 790);
            model.SafetyDoor2Flag = S7Codec.ReadInt16(data, 792);
            return model;
        }

        /// <summary>将 DB600 模型编码为离线调试报文；该方法不会向 PLC 写入。</summary>
        public static byte[] ToBytes(DestackerDb600 model, int deviceNo = 1)
        {
            byte[] data = new byte[Length];
            S7Codec.WriteBool(data, 0, 0, model.Heartbeat);
            WriteDestackerOutboundPutInfo(data, 2, model.Outbound0);
            WriteDestackerOutboundPutInfo(data, 34, model.Outbound1);
            WriteDestackerProductRequestInfo(data, 66, model.ProductRequest0);
            WriteDestackerProductRequestInfo(data, 94, model.ProductRequest1);
            WriteDestackerProductRequestInfo(data, 122, model.UnstackRequest0);
            WriteDestackerProductRequestInfo(data, 150, model.UnstackRequest1);
            WriteDestackerUnstackDonePutInfo(data, 178, model.UnstackDone0);
            S7Codec.WriteBool(data, 222, 0, model.PickStationIdle0);
            WriteDestackerUnstackDonePutInfo(data, 224, model.UnstackDone1);
            S7Codec.WriteBool(data, 268, 0, model.PickStationIdle1);
            WriteDestackerStackPutInfo(data, 270, model.Stack0);
            WriteDestackerStackPutInfo(data, 456, model.Stack1);
            int stationDelta = (deviceNo - 1) * 200;
            foreach (SignalDef point in PlcSignalDefinitions.StationPalletPoints)
            {
                model.StationPalletNos.TryGetValue(point.StationNo + stationDelta, out string? palletNo);
                S7Codec.WriteString(data, point.ByteOffset, palletNo, 10);
            }
            S7Codec.WriteInt16(data, 786, model.SafetyDoor1Status);
            S7Codec.WriteInt16(data, 788, model.SafetyDoor1Flag);
            S7Codec.WriteInt16(data, 790, model.SafetyDoor2Status);
            S7Codec.WriteInt16(data, 792, model.SafetyDoor2Flag);
            return data;
        }

        /// <summary>返回本版协议字段布局。</summary>
        public static List<DbFieldInfo> Layout()
        {
            List<DbFieldInfo> fields = new List<DbFieldInfo>();
            fields.Add(new DbFieldInfo("Heartbeat", 0, 0, DbFieldKind.Bool, 0));
            AddDestackerOutboundPutInfoLayout(fields, 2, "Outbound0");
            AddDestackerOutboundPutInfoLayout(fields, 34, "Outbound1");
            AddDestackerProductRequestInfoLayout(fields, 66, "ProductRequest0");
            AddDestackerProductRequestInfoLayout(fields, 94, "ProductRequest1");
            AddDestackerProductRequestInfoLayout(fields, 122, "UnstackRequest0");
            AddDestackerProductRequestInfoLayout(fields, 150, "UnstackRequest1");
            AddDestackerUnstackDonePutInfoLayout(fields, 178, "UnstackDone0");
            fields.Add(new DbFieldInfo("PickStationIdle0", 222, 0, DbFieldKind.Bool, 0));
            AddDestackerUnstackDonePutInfoLayout(fields, 224, "UnstackDone1");
            fields.Add(new DbFieldInfo("PickStationIdle1", 268, 0, DbFieldKind.Bool, 0));
            AddDestackerStackPutInfoLayout(fields, 270, "Stack0");
            AddDestackerStackPutInfoLayout(fields, 456, "Stack1");
            foreach (SignalDef point in PlcSignalDefinitions.StationPalletPoints)
            {
                fields.Add(new DbFieldInfo("StationPalletNos." + point.StationNo,
                    point.ByteOffset, null, DbFieldKind.S7String, 10));
            }
            fields.Add(new DbFieldInfo("SafetyDoor1Status", 786, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo("SafetyDoor1Flag", 788, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo("SafetyDoor2Status", 790, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo("SafetyDoor2Flag", 792, null, DbFieldKind.Int16, 0));
            return fields;
        }

        /// <summary>返回中文属性名的模型副本，供接口直接显示；不参与写入。</summary>
        public static JsonNode ToChineseModel(DestackerDb600 model)
            => ChineseFieldNames.ToChinese(System.Text.Json.JsonSerializer.SerializeToNode(model)!);

        /// <summary>读取出库顶升位申请。</summary>
        private static DestackerOutboundPutInfo ParseDestackerOutboundPutInfo(byte[] data, int start)
        {
            DestackerOutboundPutInfo info = new DestackerOutboundPutInfo();
            info.LeftIdle = S7Codec.ReadBool(data, start + 0, 0); // 左侧拆垛位空闲
            info.LeftRequestOutToAgv = S7Codec.ReadBool(data, start + 0, 1); // 左侧请求出盘至RGV
            info.LeftPalletNo = S7Codec.ReadPalletString(data, start + 2, 10); // 左侧出库申请托盘号
            info.LeftRequestFlag = S7Codec.ReadInt16(data, start + 14); // 左侧拆垛位申请任务标志位
            info.RightIdle = S7Codec.ReadBool(data, start + 16, 0); // 右侧拆垛位空闲
            info.RightRequestOutToAgv = S7Codec.ReadBool(data, start + 16, 1); // 右侧请求出盘至RGV
            info.RightPalletNo = S7Codec.ReadPalletString(data, start + 18, 10); // 右侧出库申请托盘号
            info.RightRequestFlag = S7Codec.ReadInt16(data, start + 30); // 右侧拆垛位申请任务标志位
            return info;
        }

        /// <summary>写入出库顶升位申请缓冲区。</summary>
        private static void WriteDestackerOutboundPutInfo(byte[] data, int start, DestackerOutboundPutInfo info)
        {
            S7Codec.WriteBool(data, start + 0, 0, info.LeftIdle); // 左侧拆垛位空闲
            S7Codec.WriteBool(data, start + 0, 1, info.LeftRequestOutToAgv); // 左侧请求出盘至RGV
            S7Codec.WriteString(data, start + 2, info.LeftPalletNo, 10); // 左侧顶升来源托盘号
            S7Codec.WriteInt16(data, start + 14, info.LeftRequestFlag); // 左侧拆垛位申请任务标志位
            S7Codec.WriteBool(data, start + 16, 0, info.RightIdle); // 右侧拆垛位空闲
            S7Codec.WriteBool(data, start + 16, 1, info.RightRequestOutToAgv); // 右侧请求出盘至RGV
            S7Codec.WriteString(data, start + 18, info.RightPalletNo, 10); // 右侧顶升来源托盘号
            S7Codec.WriteInt16(data, start + 30, info.RightRequestFlag); // 右侧拆垛位申请任务标志位
        }

        /// <summary>加入出库顶升位申请字段布局。</summary>
        private static void AddDestackerOutboundPutInfoLayout(List<DbFieldInfo> fields, int start, string prefix)
        {
            fields.Add(new DbFieldInfo(prefix + ".LeftIdle", start + 0, 0, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftRequestOutToAgv", start + 0, 1, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftPalletNo", start + 2, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".LeftRequestFlag", start + 14, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightIdle", start + 16, 0, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightRequestOutToAgv", start + 16, 1, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightPalletNo", start + 18, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".RightRequestFlag", start + 30, null, DbFieldKind.Int16, 0));
        }

        /// <summary>读取拆垛完成托盘出申请。</summary>
        private static DestackerUnstackDonePutInfo ParseDestackerUnstackDonePutInfo(byte[] data, int start)
        {
            DestackerUnstackDonePutInfo info = new DestackerUnstackDonePutInfo();
            info.LeftRequestOut = S7Codec.ReadBool(data, start + 0, 0); // 左侧拆垛完成托盘请求出
            info.LeftWholePallet = S7Codec.ReadInt16(data, start + 2); // 左侧拆整盘拆零盘
            info.LeftBoxCount = S7Codec.ReadInt16(data, start + 4); // 左侧已拆数量
            info.LeftPalletType = S7Codec.ReadInt16(data, start + 6); // 左侧托盘类型
            info.LeftPalletNo = S7Codec.ReadPalletString(data, start + 8, 10); // 左侧托盘号
            info.LeftRequestFlag = S7Codec.ReadInt16(data, start + 20); // 左侧拆垛完成申请任务标志位
            info.RightRequestOut = S7Codec.ReadBool(data, start + 22, 0); // 右侧拆垛完成托盘请求出
            info.RightWholePallet = S7Codec.ReadInt16(data, start + 24); // 右侧拆整盘拆零盘
            info.RightBoxCount = S7Codec.ReadInt16(data, start + 26); // 右侧已拆数量
            info.RightPalletType = S7Codec.ReadInt16(data, start + 28); // 右侧托盘类型
            info.RightPalletNo = S7Codec.ReadPalletString(data, start + 30, 10); // 右侧托盘号
            info.RightRequestFlag = S7Codec.ReadInt16(data, start + 42); // 右侧拆垛完成申请任务标志位
            return info;
        }

        /// <summary>写入拆垛完成托盘出申请缓冲区。</summary>
        private static void WriteDestackerUnstackDonePutInfo(byte[] data, int start, DestackerUnstackDonePutInfo info)
        {
            S7Codec.WriteBool(data, start + 0, 0, info.LeftRequestOut); // 左侧拆垛完成托盘请求出
            S7Codec.WriteInt16(data, start + 2, info.LeftWholePallet); // 左侧拆整盘拆零盘
            S7Codec.WriteInt16(data, start + 4, info.LeftBoxCount); // 左侧已拆数量
            S7Codec.WriteInt16(data, start + 6, info.LeftPalletType); // 左侧托盘类型
            S7Codec.WriteString(data, start + 8, info.LeftPalletNo, 10); // 左侧托盘号
            S7Codec.WriteInt16(data, start + 20, info.LeftRequestFlag); // 左侧拆垛完成申请任务标志位
            S7Codec.WriteBool(data, start + 22, 0, info.RightRequestOut); // 右侧拆垛完成托盘请求出
            S7Codec.WriteInt16(data, start + 24, info.RightWholePallet); // 右侧拆整盘拆零盘
            S7Codec.WriteInt16(data, start + 26, info.RightBoxCount); // 右侧已拆数量
            S7Codec.WriteInt16(data, start + 28, info.RightPalletType); // 右侧托盘类型
            S7Codec.WriteString(data, start + 30, info.RightPalletNo, 10); // 右侧托盘号
            S7Codec.WriteInt16(data, start + 42, info.RightRequestFlag); // 右侧拆垛完成申请任务标志位
        }

        /// <summary>加入拆垛完成托盘出申请字段布局。</summary>
        private static void AddDestackerUnstackDonePutInfoLayout(List<DbFieldInfo> fields, int start, string prefix)
        {
            fields.Add(new DbFieldInfo(prefix + ".LeftRequestOut", start + 0, 0, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftWholePallet", start + 2, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftBoxCount", start + 4, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftPalletType", start + 6, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".LeftPalletNo", start + 8, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".LeftRequestFlag", start + 20, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightRequestOut", start + 22, 0, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightWholePallet", start + 24, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightBoxCount", start + 26, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightPalletType", start + 28, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightPalletNo", start + 30, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".RightRequestFlag", start + 42, null, DbFieldKind.Int16, 0));
        }

        /// <summary>读取垒盘空托盘入库申请；同一字节的四个Bool必须分别按位取值。</summary>
        private static DestackerStackPutInfo ParseDestackerStackPutInfo(byte[] data, int start)
        {
            DestackerStackPutInfo info = new DestackerStackPutInfo();
            info.EmptyPalletInAllowed = S7Codec.ReadBool(data, start + 0, 0); // 空盘允许进盘
            info.EmptyPalletInDone = S7Codec.ReadBool(data, start + 0, 1); // 空盘进盘完成
            info.PickStationIdle = S7Codec.ReadBool(data, start + 0, 2); // 拣选口空闲状态
            info.EmptyPalletFullRequestOut = S7Codec.ReadBool(data, start + 0, 3); // 空盘组请求入库
            info.TaskType = data[start + 1]; // 空盘组入库类型 Byte
            info.PalletCount = S7Codec.ReadInt16(data, start + 2); // 托盘数量
            info.PalletNo1 = S7Codec.ReadPalletString(data, start + 4, 10); // 托盘号1
            info.PalletNo2 = S7Codec.ReadPalletString(data, start + 16, 10); // 托盘号2
            info.PalletNo3 = S7Codec.ReadPalletString(data, start + 28, 10); // 托盘号3
            info.PalletNo4 = S7Codec.ReadPalletString(data, start + 40, 10); // 托盘号4
            info.PalletNo5 = S7Codec.ReadPalletString(data, start + 52, 10); // 托盘号5
            info.PalletNo6 = S7Codec.ReadPalletString(data, start + 64, 10); // 托盘号6
            info.PalletNo7 = S7Codec.ReadPalletString(data, start + 76, 10); // 托盘号7
            info.PalletNo8 = S7Codec.ReadPalletString(data, start + 88, 10); // 托盘号8
            info.PalletNo9 = S7Codec.ReadPalletString(data, start + 100, 10); // 托盘号9
            info.PalletNo10 = S7Codec.ReadPalletString(data, start + 112, 10); // 托盘号10
            info.PalletNo11 = S7Codec.ReadPalletString(data, start + 124, 10); // 托盘号11
            info.PalletNo12 = S7Codec.ReadPalletString(data, start + 136, 10); // 托盘号12
            info.PalletNo13 = S7Codec.ReadPalletString(data, start + 148, 10); // 托盘号13
            info.PalletNo14 = S7Codec.ReadPalletString(data, start + 160, 10); // 托盘号14
            info.PalletNo15 = S7Codec.ReadPalletString(data, start + 172, 10); // 托盘号15
            info.RequestFlag = S7Codec.ReadInt16(data, start + 184); // 空盘组请求入库申请标志位
            return info;
        }

        /// <summary>编码离线测试报文；该方法不向真实PLC写入。</summary>
        private static void WriteDestackerStackPutInfo(byte[] data, int start, DestackerStackPutInfo info)
        {
            S7Codec.WriteBool(data, start + 0, 0, info.EmptyPalletInAllowed); // 空盘允许进盘
            S7Codec.WriteBool(data, start + 0, 1, info.EmptyPalletInDone); // 空盘进盘完成
            S7Codec.WriteBool(data, start + 0, 2, info.PickStationIdle); // 拣选口空闲状态
            S7Codec.WriteBool(data, start + 0, 3, info.EmptyPalletFullRequestOut); // 空盘组请求入库
            data[start + 1] = (byte)info.TaskType; // 空盘组入库类型 Byte
            S7Codec.WriteInt16(data, start + 2, info.PalletCount); // 托盘数量
            S7Codec.WriteString(data, start + 4, info.PalletNo1, 10); // 托盘号1
            S7Codec.WriteString(data, start + 16, info.PalletNo2, 10); // 托盘号2
            S7Codec.WriteString(data, start + 28, info.PalletNo3, 10); // 托盘号3
            S7Codec.WriteString(data, start + 40, info.PalletNo4, 10); // 托盘号4
            S7Codec.WriteString(data, start + 52, info.PalletNo5, 10); // 托盘号5
            S7Codec.WriteString(data, start + 64, info.PalletNo6, 10); // 托盘号6
            S7Codec.WriteString(data, start + 76, info.PalletNo7, 10); // 托盘号7
            S7Codec.WriteString(data, start + 88, info.PalletNo8, 10); // 托盘号8
            S7Codec.WriteString(data, start + 100, info.PalletNo9, 10); // 托盘号9
            S7Codec.WriteString(data, start + 112, info.PalletNo10, 10); // 托盘号10
            S7Codec.WriteString(data, start + 124, info.PalletNo11, 10); // 托盘号11
            S7Codec.WriteString(data, start + 136, info.PalletNo12, 10); // 托盘号12
            S7Codec.WriteString(data, start + 148, info.PalletNo13, 10); // 托盘号13
            S7Codec.WriteString(data, start + 160, info.PalletNo14, 10); // 托盘号14
            S7Codec.WriteString(data, start + 172, info.PalletNo15, 10); // 托盘号15
            S7Codec.WriteInt16(data, start + 184, info.RequestFlag); // 空盘组请求入库申请标志位
        }

        /// <summary>2026-12-06 空盘区布局，单区186字节，任务类型为 Byte。</summary>
        private static void AddDestackerStackPutInfoLayout(List<DbFieldInfo> fields, int start, string prefix)
        {
            fields.Add(new DbFieldInfo(prefix + ".EmptyPalletInAllowed", start + 0, 0, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".EmptyPalletInDone", start + 0, 1, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".PickStationIdle", start + 0, 2, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".EmptyPalletFullRequestOut", start + 0, 3, DbFieldKind.Bool, 0));
            fields.Add(new DbFieldInfo(prefix + ".TaskType", start + 1, null, DbFieldKind.Byte, 0));
            fields.Add(new DbFieldInfo(prefix + ".PalletCount", start + 2, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo1", start + 4, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo2", start + 16, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo3", start + 28, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo4", start + 40, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo5", start + 52, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo6", start + 64, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo7", start + 76, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo8", start + 88, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo9", start + 100, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo10", start + 112, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo11", start + 124, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo12", start + 136, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo13", start + 148, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo14", start + 160, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".PalletNo15", start + 172, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".RequestFlag", start + 184, null, DbFieldKind.Int16, 0));
        }

        /// <summary>读取拆垛位产品信息申请。</summary>
        private static DestackerProductRequestInfo ParseDestackerProductRequestInfo(byte[] data, int start)
        {
            DestackerProductRequestInfo info = new DestackerProductRequestInfo();
            info.LeftPalletNo = S7Codec.ReadPalletString(data, start + 0, 10); // 左侧托盘号
            info.LeftRequestFlag = S7Codec.ReadInt16(data, start + 12); // 左侧拆垛位产品信息申请标志位
            info.RightPalletNo = S7Codec.ReadPalletString(data, start + 14, 10); // 右侧托盘号
            info.RightRequestFlag = S7Codec.ReadInt16(data, start + 26); // 右侧拆垛位产品信息申请标志位
            return info;
        }

        /// <summary>写入拆垛位产品信息申请缓冲区。</summary>
        private static void WriteDestackerProductRequestInfo(byte[] data, int start, DestackerProductRequestInfo info)
        {
            S7Codec.WriteString(data, start + 0, info.LeftPalletNo, 10); // 左侧托盘号
            S7Codec.WriteInt16(data, start + 12, info.LeftRequestFlag); // 左侧拆垛位产品信息申请标志位
            S7Codec.WriteString(data, start + 14, info.RightPalletNo, 10); // 右侧托盘号
            S7Codec.WriteInt16(data, start + 26, info.RightRequestFlag); // 右侧拆垛位产品信息申请标志位
        }

        /// <summary>加入拆垛位产品信息申请字段布局。</summary>
        private static void AddDestackerProductRequestInfoLayout(List<DbFieldInfo> fields, int start, string prefix)
        {
            fields.Add(new DbFieldInfo(prefix + ".LeftPalletNo", start + 0, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".LeftRequestFlag", start + 12, null, DbFieldKind.Int16, 0));
            fields.Add(new DbFieldInfo(prefix + ".RightPalletNo", start + 14, null, DbFieldKind.S7String, 10));
            fields.Add(new DbFieldInfo(prefix + ".RightRequestFlag", start + 26, null, DbFieldKind.Int16, 0));
        }

    }
}
