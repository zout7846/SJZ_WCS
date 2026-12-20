using System.Text.Json;
using System.Text.Json.Nodes;

namespace Service.Protocol
{
    /// <summary>
    /// DB 字段描述：用于 GET /api/protocol/destacker/layout 展示协议布局（前端或调试用）。
    /// 仅作文档/展示数据，解析与序列化不再依赖这些元数据。
    /// </summary>
    /// <param name="Path">英文字段路径，如 "Station0.LeftProductType"</param>
    /// <param name="ByteOffset">在 DB 中的起始字节偏移（从 0 开始）</param>
    /// <param name="Bit">位号（Bool 为 0~7，其余类型为 null）</param>
    /// <param name="Kind">数据类型</param>
    /// <param name="Length">S7 String 的最大字符数（非字符串为 0）</param>
    public sealed record DbFieldInfo(string Path, int ByteOffset, int? Bit, DbFieldKind Kind, int Length)
    {
        /// <summary>中文字段名，供前端直接显示；Path 保留英文供程序匹配。</summary>
        public string NameCn => ChineseFieldNames.TranslatePath(Path);
    }

    /// <summary>
    /// PLC 协议字段的中文名映射。只用于接口展示，不改变模型属性名、写入报文和数据库列。
    /// </summary>
    public static class ChineseFieldNames
    {
        /// <summary>把模型序列化为中文属性名的 JSON 节点时使用的选项。</summary>
        public static readonly JsonSerializerOptions DisplayOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = new ChineseNamingPolicy(),
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>英文属性名转中文；未登记的字段保持原名。</summary>
        public static string Translate(string name)
            => Names.TryGetValue(name, out string? chinese) ? chinese : name;

        /// <summary>逐段翻译 "Outbound0.LeftIdle" 这类字段路径；整条路径有专门命名时优先使用。</summary>
        public static string TranslatePath(string path)
        {
            string[] parts = path.Split('.');
            string prefix = parts.Length > 1
                ? TranslatePath(string.Join(".", parts.Take(parts.Length - 1)))
                : "";
            string last = PathNames.TryGetValue(path, out string? chinese) ? chinese : Translate(parts[^1]);
            return prefix.Length == 0 ? last : prefix + "." + last;
        }

        /// <summary>按字段路径递归翻译模型 JSON 的属性名，供快照直接显示。</summary>
        public static JsonNode ToChinese(JsonNode node) => Rename(node, "");

        private static JsonNode Rename(JsonNode node, string path)
        {
            if (node is JsonObject obj)
            {
                JsonObject copy = new JsonObject();
                foreach (KeyValuePair<string, JsonNode?> item in obj)
                {
                    string childPath = path.Length == 0 ? item.Key : path + "." + item.Key;
                    copy[TranslateKey(childPath)] = item.Value == null ? null : Rename(item.Value, childPath);
                }
                return copy;
            }
            if (node is JsonArray array)
            {
                JsonArray copy = new JsonArray();
                foreach (JsonNode? item in array)
                {
                    copy.Add(item == null ? null : Rename(item, path));
                }
                return copy;
            }
            return node.DeepClone();
        }

        /// <summary>JSON 键只显示自身中文名；整条路径有专门命名时优先使用。</summary>
        private static string TranslateKey(string path)
        {
            if (PathNames.TryGetValue(path, out string? chinese)) return chinese;
            int index = path.LastIndexOf('.');
            return Translate(index >= 0 ? path[(index + 1)..] : path);
        }

        private sealed class ChineseNamingPolicy : JsonNamingPolicy
        {
            public override string ConvertName(string name) => Translate(name);
        }

        private static readonly Dictionary<string, string> Names = CreateMap();

        /// <summary>整条字段路径的专门命名；用于同名属性在不同区块里含义不同的情况。</summary>
        private static readonly Dictionary<string, string> PathNames = new Dictionary<string, string>
        {
            // DB600 出库顶升位申请（PDF：左侧/右侧顶升位）
            ["Outbound0.LeftRequestOutToAgv"] = "左侧顶升位请求出盘至RGV",
            ["Outbound0.LeftPalletNo"] = "左侧顶升位托盘号",
            ["Outbound0.LeftRequestFlag"] = "左侧顶升位申请任务标志位",
            ["Outbound0.RightRequestOutToAgv"] = "右侧顶升位请求出盘至RGV",
            ["Outbound0.RightPalletNo"] = "右侧顶升位托盘号",
            ["Outbound0.RightRequestFlag"] = "右侧顶升位申请任务标志位",
            ["Outbound1.LeftRequestOutToAgv"] = "左侧顶升位请求出盘至RGV",
            ["Outbound1.LeftPalletNo"] = "左侧顶升位托盘号",
            ["Outbound1.LeftRequestFlag"] = "左侧顶升位申请任务标志位",
            ["Outbound1.RightRequestOutToAgv"] = "右侧顶升位请求出盘至RGV",
            ["Outbound1.RightPalletNo"] = "右侧顶升位托盘号",
            ["Outbound1.RightRequestFlag"] = "右侧顶升位申请任务标志位",

            // DB600 拆垛位产品信息申请
            ["ProductRequest0.LeftRequestFlag"] = "左侧拆垛位产品信息申请标志位",
            ["ProductRequest0.RightRequestFlag"] = "右侧拆垛位产品信息申请标志位",
            ["ProductRequest1.LeftRequestFlag"] = "左侧拆垛位产品信息申请标志位",
            ["ProductRequest1.RightRequestFlag"] = "右侧拆垛位产品信息申请标志位",

            // DB600 拆垛完成申请（原先显示为英文 UnstackRequest）
            ["UnstackRequest0"] = "拆垛完成申请[0]",
            ["UnstackRequest1"] = "拆垛完成申请[1]",
            ["UnstackRequest0.LeftPalletNo"] = "左侧拆垛完成托盘号",
            ["UnstackRequest0.LeftRequestFlag"] = "左侧拆垛完成申请标志位",
            ["UnstackRequest0.RightPalletNo"] = "右侧拆垛完成托盘号",
            ["UnstackRequest0.RightRequestFlag"] = "右侧拆垛完成申请标志位",
            ["UnstackRequest1.LeftPalletNo"] = "左侧拆垛完成托盘号",
            ["UnstackRequest1.LeftRequestFlag"] = "左侧拆垛完成申请标志位",
            ["UnstackRequest1.RightPalletNo"] = "右侧拆垛完成托盘号",
            ["UnstackRequest1.RightRequestFlag"] = "右侧拆垛完成申请标志位",

            // DB600 拆垛完成托盘出申请
            ["UnstackDone0.LeftBoxCount"] = "左侧托盘抓取箱数",
            ["UnstackDone0.LeftRequestFlag"] = "左侧拆垛完成申请任务标志位",
            ["UnstackDone0.RightBoxCount"] = "右侧托盘抓取箱数",
            ["UnstackDone0.RightRequestFlag"] = "右侧拆垛完成申请任务标志位",
            ["UnstackDone1.LeftBoxCount"] = "左侧托盘抓取箱数",
            ["UnstackDone1.LeftRequestFlag"] = "左侧拆垛完成申请任务标志位",
            ["UnstackDone1.RightBoxCount"] = "右侧托盘抓取箱数",
            ["UnstackDone1.RightRequestFlag"] = "右侧拆垛完成申请任务标志位",

            // DB500 拆垛完成申请信息
            ["Complete0"] = "拆垛完成申请信息[0]",
            ["Complete1"] = "拆垛完成申请信息[1]",
            ["Complete0.LeftConfirm"] = "左侧拆垛完成上位机确认信号",
            ["Complete0.LeftReceivedFlag"] = "左侧拆垛完成收到标志位",
            ["Complete0.RightConfirm"] = "右侧拆垛完成上位机确认信号",
            ["Complete0.RightReceivedFlag"] = "右侧拆垛完成收到标志位",
            ["Complete1.LeftConfirm"] = "左侧拆垛完成上位机确认信号",
            ["Complete1.LeftReceivedFlag"] = "左侧拆垛完成收到标志位",
            ["Complete1.RightConfirm"] = "右侧拆垛完成上位机确认信号",
            ["Complete1.RightReceivedFlag"] = "右侧拆垛完成收到标志位",
        };

        private static Dictionary<string, string> CreateMap()
        {
            Dictionary<string, string> map = new Dictionary<string, string>
            {
                // DB600 顶层区块
                ["Heartbeat"] = "心跳",
                ["Outbound0"] = "出库顶升位申请[0]",
                ["Outbound1"] = "出库顶升位申请[1]",
                ["UnstackDone0"] = "拆垛完成托盘出申请[0]",
                ["UnstackDone1"] = "拆垛完成托盘出申请[1]",
                ["Stack0"] = "垒盘空托盘入库申请[0]",
                ["Stack1"] = "垒盘空托盘入库申请[1]",
                ["ProductRequest0"] = "拆垛位产品信息申请[0]",
                ["ProductRequest1"] = "拆垛位产品信息申请[1]",
                ["PickStationIdle0"] = "拣选口空闲状态[0]",
                ["PickStationIdle1"] = "拣选口空闲状态[1]",
                ["StationPalletNos"] = "工位托盘号",
                ["SafetyDoor1Status"] = "安全门1状态",
                ["SafetyDoor1Flag"] = "安全门1状态标志位",
                ["SafetyDoor2Status"] = "安全门2状态",
                ["SafetyDoor2Flag"] = "安全门2状态标志位",

                // DB600 出库顶升位申请
                ["LeftIdle"] = "左侧拆垛位空闲",
                ["LeftRequestOutToAgv"] = "左侧请求出盘至RGV",
                ["LeftPalletNo"] = "左侧托盘号",
                ["LeftRequestFlag"] = "左侧申请任务标志位",
                ["RightIdle"] = "右侧拆垛位空闲",
                ["RightRequestOutToAgv"] = "右侧请求出盘至RGV",
                ["RightPalletNo"] = "右侧托盘号",
                ["RightRequestFlag"] = "右侧申请任务标志位",

                // DB600 拆垛完成托盘出申请
                ["LeftRequestOut"] = "左侧拆垛完成托盘请求出",
                ["LeftWholePallet"] = "左侧拆整盘拆零盘",
                ["LeftBoxCount"] = "左侧拆垛箱数",
                ["LeftPalletType"] = "左侧托盘类型",
                ["RightRequestOut"] = "右侧拆垛完成托盘请求出",
                ["RightWholePallet"] = "右侧拆整盘拆零盘",
                ["RightBoxCount"] = "右侧拆垛箱数",
                ["RightPalletType"] = "右侧托盘类型",

                // DB600 垒盘空托盘入库申请
                ["EmptyPalletInAllowed"] = "空盘允许进盘",
                ["EmptyPalletInDone"] = "空盘进盘完成",
                ["PickStationIdle"] = "拣选口空闲状态",
                ["EmptyPalletFullRequestOut"] = "空盘组请求入库",
                ["TaskType"] = "空盘组任务类型",
                ["PalletCount"] = "托盘数量",
                ["RequestFlag"] = "申请任务标志位",

                // DB500 拆垛位信息
                ["Station0"] = "拆垛位信息[0]",
                ["Station1"] = "拆垛位信息[1]",
                ["Scan0"] = "扫码信息[0]",
                ["Scan1"] = "扫码信息[1]",
                ["RgvCompare0"] = "RGV对比状态[0]",
                ["RgvCompare1"] = "RGV对比状态[1]",
                ["PalletNo"] = "托盘号",
                ["ExceptionType"] = "托盘异常类型",
                ["ExceptionStatus"] = "托盘异常状态",
                ["RgvReceivedFlag"] = "RGV对比收到标志位",
                ["LeftProductBoxCode"] = "左侧产品箱码",
                ["LeftProductType"] = "左侧产品信息",
                ["LeftPalletCount"] = "左侧托盘箱数",
                ["LeftCartonLength"] = "左侧纸箱长",
                ["LeftCartonWidth"] = "左侧纸箱宽",
                ["LeftCartonHeight"] = "左侧纸箱高",
                ["LeftGrabOffsetX"] = "左侧X轴抓取偏移量",
                ["LeftGrabOffsetY"] = "左侧Y轴抓取偏移量",
                ["LeftGrabOffsetZ"] = "左侧Z轴抓取偏移量",
                ["LeftEnableBoxCode"] = "左侧启用扫箱码功能",
                ["LeftEnableRegulatoryCode"] = "左侧启用扫监管码功能",
                ["LeftEnableThreeDates"] = "左侧启用扫三期功能",
                ["LeftReceivedFlag"] = "左侧收到标志位",
                ["RightProductBoxCode"] = "右侧产品箱码",
                ["RightProductType"] = "右侧产品信息",
                ["RightPalletCount"] = "右侧托盘箱数",
                ["RightCartonLength"] = "右侧纸箱长",
                ["RightCartonWidth"] = "右侧纸箱宽",
                ["RightCartonHeight"] = "右侧纸箱高",
                ["RightGrabOffsetX"] = "右侧X轴抓取偏移量",
                ["RightGrabOffsetY"] = "右侧Y轴抓取偏移量",
                ["RightGrabOffsetZ"] = "右侧Z轴抓取偏移量",
                ["RightEnableBoxCode"] = "右侧启用扫箱码功能",
                ["RightEnableRegulatoryCode"] = "右侧启用扫监管码功能",
                ["RightEnableThreeDates"] = "右侧启用扫三期功能",
                ["RightReceivedFlag"] = "右侧收到标志位",

                // DB500 扫码信息
                ["Result"] = "扫码信息合格不合格",
                ["ReceivedFlag"] = "扫码信息收到标志位",
                ["TimeoutAlarm"] = "扫码信息超时报警",
            };

            for (int i = 1; i <= 15; i++) map["PalletNo" + i] = "托盘号" + i;
            for (int i = 1; i <= 4; i++)
            {
                map["LeftReserved" + i] = "左侧备用" + i;
                map["RightReserved" + i] = "右侧备用" + i;
            }
            return map;
        }
    }

    /// <summary>DB 字段数据类型（与 TIA 类型对应；数值与旧接口返回的 kind 保持一致）。</summary>
    public enum DbFieldKind
    {
        /// <summary>位，占 1 个位（TIA Bool）。</summary>
        Bool = 0,

        /// <summary>2 字节大端有符号整数（TIA Int）。</summary>
        Int16 = 1,

        /// <summary>2 字节大端无符号整数（TIA Word / UInt）。</summary>
        UInt16 = 2,

        /// <summary>4 字节大端有符号整数（TIA DInt）。</summary>
        Int32 = 3,

        /// <summary>4 字节大端无符号整数（TIA DWord / UDInt）。</summary>
        UInt32 = 4,

        /// <summary>S7 String：2 字节头 + ASCII（TIA String[n]）。</summary>
        S7String = 5,

        /// <summary>嵌套结构体块（TIA Struct / UDT），只用于布局展示，不单独占位。</summary>
        Block = 6,

        /// <summary>1 字节无符号整数（TIA Byte）。</summary>
        Byte = 7,
    }
}
