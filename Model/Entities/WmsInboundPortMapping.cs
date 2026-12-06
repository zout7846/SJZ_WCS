using SqlSugar;

namespace Model.Entities
{
    /// <summary>WCS 现场工位到 WMS 入库口的映射。</summary>
    [SugarTable("wmsinboundportmapping")]
    [SugarIndex("uk_wmsinboundportmapping_wmsport", nameof(WmsInboundPort), OrderByType.Asc, IsUnique = true)]
    public class WmsInboundPortMapping
    {
        /// <summary>WCS 送达工位号，例如 6101。</summary>
        [SugarColumn(IsPrimaryKey = true)]
        public int WcsStationNo { get; set; }

        /// <summary>发送给 WMS 的入库口编码。使用字符串保留前导零。</summary>
        [SugarColumn(Length = 4)]
        public string WmsInboundPort { get; set; } = "";
    }
}
