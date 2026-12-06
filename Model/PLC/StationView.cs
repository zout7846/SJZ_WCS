using System;
using System.Collections.Generic;
using System.Text;
using SqlSugar;

namespace Model.PLC
{
    /// <summary>保存 DB600 采集到的工位状态。</summary>
    public class StationView
    {
        ///<summary>ID</summary>
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
        public int Id { get; set; }

        ///<summary>工位号</summary>
        public string StationNo { get; set; } = "";
        ///<summary>工位名称</summary>
        public string StationName { get; set; } = "";
        ///<summary>工位类型（空闲/占用）</summary>
        public string? StationType { get; set; }
        ///<summary>DB600 实时工位托盘号。空工位存空字符串。</summary>
        public string? StationInfo { get; set; }
        ///<summary>本行数据最近一次变化时间。</summary>
        public DateTime UpdateTime { get; set; }
    }
}
