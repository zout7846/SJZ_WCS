using System.Collections.Generic;

namespace Model.Tasks
{
    /// <summary>
    /// 任务组换算工具：把「工位号 / 站群 / 组 / PLC / RGV」之间的对应关系全部集中在这里，用 switch 表达。
    /// <para>依据《小车分组》表：组1 = 61xx + 62xx → PLC1（车1、车2），组2 = 63xx + 64xx → PLC2（车3、车4），</para>
    /// <para>组3 = 65xx + 66xx → PLC3（车5、车6），组4 = 67xx → PLC4（车7，独享叠盘机 6707 / 6708）。</para>
    /// </summary>
    public static class TaskGroupHelper
    {
        // 拆垛工位尾号：拆垛机 1、拆垛机 2（如 6105 / 6106）
        public const int DestackSide1 = 5;

        // 拆垛工位尾号：拆垛机 1、拆垛机 2（如 6105 / 6106）
        public const int DestackSide2 = 6;

        /// <summary>按托盘条码首位识别类型。3、7 为川字型，其余有效条码为田字型。</summary>
        public static PalletType GetPalletType(string palletNo)
        {
            if (string.IsNullOrWhiteSpace(palletNo)) return PalletType.Unknown;
            return palletNo[0] is '3' or '7' ? PalletType.Chuan : PalletType.Tian;
        }

        /// <summary>工位号 → 任务组（按站群号百位段：61/62→组1，63/64→组2，65/66→组3，67→组4）</summary>
        /// <param name="stationNo">工位号，如 6105、6206、6705</param>
        public static TaskGroup GetGroupByStation(int stationNo)
        {
            switch (stationNo / 100)
            {
                case 61:
                case 62:
                    return TaskGroup.Group1;
                case 63:
                case 64:
                    return TaskGroup.Group2;
                case 65:
                case 66:
                    return TaskGroup.Group3;
                case 67:
                    return TaskGroup.Group4;
                default:
                    return TaskGroup.Group4;
            }
        }

        /// <summary>判断工位号是否属于拆垛工位（61xx ~ 67xx）</summary>
        /// <param name="stationNo">工位号</param>
        public static bool IsDestackStation(int stationNo)
        {
            switch (stationNo / 100)
            {
                case 61:
                case 62:
                case 63:
                case 64:
                case 65:
                case 66:
                case 67:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>任务组 → PLC 设备编码</summary>
        /// <param name="group">任务组</param>
        public static string GetPlccode(TaskGroup group)
        {
            switch (group)
            {
                case TaskGroup.Group1:
                    return "PLC1";
                case TaskGroup.Group2:
                    return "PLC2";
                case TaskGroup.Group3:
                    return "PLC3";
                case TaskGroup.Group4:
                    return "PLC4";
                default:
                    return "";
            }
        }

        /// <summary>工位号 → 所属 PLC 设备编码；非法工位返回 null</summary>
        /// <param name="stationNo">工位号</param>
        public static string? TryGetPlccodeByStation(int stationNo)
        {
            if (!IsDestackStation(stationNo))
            {
                return null;
            }

            return GetPlccode(GetGroupByStation(stationNo));
        }

        /// <summary>任务组 → 组内站群号（61xx 组1 有 61、62 两个站群；组4 只有 67 一个站群）</summary>
        /// <param name="group">任务组</param>
        public static int[] GetStationGroups(TaskGroup group)
        {
            switch (group)
            {
                case TaskGroup.Group1:
                    return new int[] { 61, 62 };
                case TaskGroup.Group2:
                    return new int[] { 63, 64 };
                case TaskGroup.Group3:
                    return new int[] { 65, 66 };
                case TaskGroup.Group4:
                    return new int[] { 67 };
                default:
                    return new int[] { };
            }
        }

        /// <summary>任务组 → 组内全部拆垛工位号（每个站群 xx05 / xx06）</summary>
        /// <param name="group">任务组</param>
        public static List<int> GetDestackStations(TaskGroup group)
        {
            List<int> stations = new List<int>();
            int[] stationGroups = GetStationGroups(group);
            foreach (int stationGroup in stationGroups)
            {
                stations.Add(stationGroup * 100 + DestackSide1);
                stations.Add(stationGroup * 100 + DestackSide2);
            }

            return stations;
        }

        /// <summary>任务组 → 组内叠盘机工位号（每台 PLC 一组叠盘机：xx07 / xx08；组1~组3 由两车共用，组4 归车7 独享）</summary>
        /// <param name="group">任务组</param>
        public static int[] GetStackerStations(TaskGroup group)
        {
            switch (group)
            {
                case TaskGroup.Group1:
                    return new int[] { 6107, 6108 };
                case TaskGroup.Group2:
                    return new int[] { 6307, 6308 };
                case TaskGroup.Group3:
                    return new int[] { 6507, 6508 };
                case TaskGroup.Group4:
                    return new int[] { 6707, 6708 };
                default:
                    return new int[] { };
            }
        }

        /// <summary>工位号 → 执行该工位的 RGV 设备编码（每个站群固定一台车：61xx→车1 … 67xx→车7）</summary>
        /// <param name="stationNo">工位号</param>
        public static string GetRgvNoByStation(int stationNo)
        {
            switch (stationNo / 100)
            {
                case 61:
                    return "RGV01";
                case 62:
                    return "RGV02";
                case 63:
                    return "RGV03";
                case 64:
                    return "RGV04";
                case 65:
                    return "RGV05";
                case 66:
                    return "RGV06";
                case 67:
                    return "RGV07";
                default:
                    return "";
            }
        }

        /// <summary>任务组 → 组内全部 RGV 设备编码（组4 只有车7）</summary>
        /// <param name="group">任务组</param>
        public static string[] GetRgvNos(TaskGroup group)
        {
            switch (group)
            {
                case TaskGroup.Group1:
                    return new string[] { "RGV01", "RGV02" };
                case TaskGroup.Group2:
                    return new string[] { "RGV03", "RGV04" };
                case TaskGroup.Group3:
                    return new string[] { "RGV05", "RGV06" };
                case TaskGroup.Group4:
                    return new string[] { "RGV07" };
                default:
                    return new string[] { };
            }
        }

        /// <summary>工位号 → 所属站群的拣选口工位号（xx01），如 6205 → 6201</summary>
        /// <param name="stationNo">工位号</param>
        public static int GetPickStationByStation(int stationNo)
        {
            return (stationNo / 100) * 100 + 1;
        }

    }
}
