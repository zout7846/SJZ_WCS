using Microsoft.AspNetCore.Mvc;
using Model.PLC;
using SqlSugar;

namespace SJZ_WCS.Controllers
{
    /// <summary>从数据库工位表读取最近一次成功保存的工位数据。</summary>
    [ApiController]
    [Route("api/stationview")]
    public class StationViewController : ControllerBase
    {
        private readonly ISqlSugarClient _db;

        public StationViewController(ISqlSugarClient db)
        {
            _db = db;
        }

        [HttpGet]
        public async Task<ActionResult> GetAll()
        {
            List<StationView> items = await _db.Queryable<StationView>()
                .OrderBy(x => x.StationNo).ToListAsync();
            return Ok(new { items });
        }
    }
}
