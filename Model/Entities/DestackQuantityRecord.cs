using SqlSugar;

namespace Model.Entities
{
    /// <summary>
    /// 拆垛数量台账：按托盘记录计划数量、PLC 已拆垛数量和扫码器已复核数量。
    /// 扫码时累加已复核数量；计划、已拆、已扫一致后由 WCS 上报 WMS 数量，
    /// 上报成功后把 wmsreportsuccess 置 1 保留记录，供追溯和扫码归属判断。
    /// </summary>
    [SugarTable("destackquantity")]
    [SugarIndex("idx_destackquantity_palletno", nameof(palletno), OrderByType.Asc)]
    public class DestackQuantityRecord
    {
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
        public long id { get; set; }

        /// <summary>托盘号。</summary>
        [SugarColumn(Length = 10)]
        public string palletno { get; set; } = "";

        /// <summary>拆垛工位号。</summary>
        public int stationno { get; set; }

        /// <summary>当前拆垛检验任务主键。</summary>
        public long taskid { get; set; }

        /// <summary>WMS 接口返回的计划拆垛数量。</summary>
        public int planquantity { get; set; }

        /// <summary>PLC 已拆垛数量。</summary>
        public int plcdestackedquantity { get; set; }

        /// <summary>扫码器已复核数量，每次扫码加一。</summary>
        public int scannedquantity { get; set; }

        /// <summary>WMS 数量上报结果：0 未上报或上报失败，1 上报成功。</summary>
        public int wmsreportsuccess { get; set; }

        /// <summary>WMS 回执的累计确认上报数量，逐箱监管码上报时持续更新。</summary>
        [SugarColumn(IsNullable = true)]
        public int? wmsconfirmedquantity { get; set; }

        /// <summary>WMS 回执的剩余数量；与计划数量一致且剩余为 0 表示全部上报完成。</summary>
        [SugarColumn(IsNullable = true)]
        public int? wmsremainingquantity { get; set; }

        /// <summary>1 表示拆垛完成时发现漏扫，台账已锁定，不再接收新扫码，等待人工补录。</summary>
        public int scanlocked { get; set; }

        /// <summary>扫码状态：正常 / 漏扫待补录。</summary>
        [SugarColumn(Length = 32, IsNullable = true)]
        public string? scanstatus { get; set; }

        public DateTime createtime { get; set; } = DateTime.Now;

        public DateTime updatetime { get; set; } = DateTime.Now;
    }
}
