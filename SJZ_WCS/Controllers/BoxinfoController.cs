using Microsoft.AspNetCore.Mvc;
using Model.Dtos;
using Model.Entities;
using SqlSugar;
using SJZ_WCS.Config;

namespace SJZ_WCS.Controllers;

/// <summary>纸箱信息新增、修改、删除与分页查询。</summary>
[ApiController]
[Route("api/boxinfo")]
public class BoxinfoController(ISqlSugarClient db) : ControllerBase
{
    /// <summary>新增纸箱规格，名称允许重复，物料代码去除首尾空格后全库唯一，ID、创建时间和 PLC 产品编号由服务端生成。</summary>
    [HttpPost]
    public async Task<ActionResult> Create([FromBody] BoxinfoCreateRequest request)
    {
        var name = request.BoxSpecName?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(new { message = "请输入纸箱规格名称" });
        var materialCode = string.IsNullOrWhiteSpace(request.MaterialCode) ? null : request.MaterialCode.Trim();

        // 启动时数据库初始化失败后也不能绕过唯一约束继续写入。
        try
        {
            SugarConfig.EnsureBoxMaterialCodeUniqueIndex(db);
        }
        catch (Exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "物料代码唯一约束未就绪，请检查数据库索引及历史重复物料代码" });
        }

        if (materialCode != null
            && await db.Queryable<Boxinfo>().AnyAsync(x => x.MaterialCode == materialCode))
            return Conflict(new { message = "物料代码已存在，请使用其他物料代码" });

        short plcProductType;
        try
        {
            plcProductType = await NextPlcProductTypeAsync();
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }

        var record = MapRequest(request, name, materialCode);
        record.PlcProductType = plcProductType;
        record.CreateTime = DateTime.Now;
        try
        {
            record.Id = await db.Insertable(record).ExecuteReturnIdentityAsync();
        }
        catch (Exception ex) when (IsDuplicate(ex))
        {
            return Conflict(new { message = "物料代码已存在，请使用其他物料代码" });
        }
        return Ok(new { success = true, message = "纸箱信息保存成功", data = record });
    }

    /// <summary>按 ID 修改纸箱规格；名称允许重复，物料代码不可与其他记录重复，保留原创建时间。</summary>
    [HttpPut("{id:int:min(1)}")]
    public async Task<ActionResult> Update(int id, [FromBody] BoxinfoCreateRequest request)
    {
        var name = request.BoxSpecName?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(new { message = "请输入纸箱规格名称" });
        var materialCode = string.IsNullOrWhiteSpace(request.MaterialCode) ? null : request.MaterialCode.Trim();
        Boxinfo? existing = await db.Queryable<Boxinfo>().InSingleAsync(id);
        if (existing == null)
            return NotFound(new { message = "纸箱信息不存在或已被删除" });

        try
        {
            SugarConfig.EnsureBoxMaterialCodeUniqueIndex(db);
        }
        catch (Exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "物料代码唯一约束未就绪，请检查数据库索引及历史重复物料代码" });
        }
        // 排除自身，允许只修改尺寸、偏移量等字段而保持物料代码不变。
        if (materialCode != null
            && await db.Queryable<Boxinfo>().AnyAsync(x => x.Id != id && x.MaterialCode == materialCode))
            return Conflict(new { message = "物料代码已存在，请使用其他物料代码" });

        var record = MapRequest(request, name, materialCode);
        record.Id = id;
        // PLC 产品编号由服务端自增，修改时保持原值；产品箱码/工位号/拆垛位置已停用，保留历史值不覆盖。
        record.PlcProductType = existing.PlcProductType;
        try
        {
            var affected = await db.Updateable(record)
                .IgnoreColumns(x => new { x.CreateTime, x.StationId, x.ProductBoxCode, x.UnloadingPosition })
                .ExecuteCommandAsync();
            // MySQL 对内容未变的更新可能返回 0；重新查询以区分未修改和并发删除。
            if (affected == 0 && !await db.Queryable<Boxinfo>().AnyAsync(x => x.Id == id))
                return NotFound(new { message = "纸箱信息不存在或已被删除" });
        }
        catch (Exception ex) when (IsDuplicate(ex))
        {
            return Conflict(new { message = "物料代码已存在，请使用其他物料代码" });
        }
        return Ok(new { success = true, message = "纸箱信息修改成功" });
    }

    /// <summary>按 ID 物理删除纸箱信息；记录不存在时返回 404。</summary>
    [HttpDelete("{id:int:min(1)}")]
    public async Task<ActionResult> Delete(int id)
    {
        var affected = await db.Deleteable<Boxinfo>().Where(x => x.Id == id).ExecuteCommandAsync();
        if (affected == 0)
            return NotFound(new { message = "纸箱信息不存在或已被删除" });
        return Ok(new { success = true, message = "纸箱信息删除成功" });
    }

    /// <summary>新增、修改共用的字段映射；仅接收可编辑字段，主键、创建时间和 PLC 产品编号由调用方处理。</summary>
    private static Boxinfo MapRequest(BoxinfoCreateRequest request, string name, string? materialCode) =>
        new Boxinfo
        {
            BoxSpecName = name,
            MaterialCode = materialCode,
            BoxLength = request.BoxLength,
            BoxWidth = request.BoxWidth,
            BoxHeight = request.BoxHeight,
            XOffset = request.XOffset,
            YOffset = request.YOffset,
            ZOffset = request.ZOffset,
            BackupField1 = request.BackupField1,
            BackupField2 = request.BackupField2,
            BackupField3 = request.BackupField3,
            BackupField4 = request.BackupField4
        };

    /// <summary>PLC 产品编号自动生成：取现有最大值 +1，范围 1～32767，避免人工输入重复。</summary>
    private async Task<short> NextPlcProductTypeAsync()
    {
        List<short?> used = await db.Queryable<Boxinfo>()
            .Where(x => x.PlcProductType != null)
            .Select(x => x.PlcProductType)
            .ToListAsync();
        int next = used.Count == 0 ? 1 : used.Max(value => value ?? 0) + 1;
        if (next is < 1 or > short.MaxValue)
            throw new InvalidOperationException("PLC 产品编号已用尽（1～32767），请先清理历史纸箱规格");
        return (short)next;
    }

    /// <summary>沿内部异常识别唯一键冲突，将并发写入产生的重名转换为业务提示。</summary>
    private static bool IsDuplicate(Exception exception)
    {
        // MySQL 唯一索引冲突异常号 1062，或异常消息包含 "Duplicate entry" + 索引名。
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is MySqlConnector.MySqlException mysql && mysql.Number == 1062)
                return true;
            if (current.Message.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase)
                && current.Message.Contains("uk_boxinfo_materialcode", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>按物料代码可选筛选并分页查询，按 ID 倒序展示最新记录。</summary>
    /// <param name="materialCode">物料代码（模糊匹配）</param>
    [HttpGet]
    public ActionResult GetPage([FromQuery] string? materialCode = null,
        [FromQuery] int page = 1, [FromQuery] int size = 20)
    {
        if (page < 1 || size < 1 || size > 100)
            return BadRequest(new { message = "page 必须大于等于 1，size 范围为 1~100" });

        var query = db.Queryable<Boxinfo>();
        if (!string.IsNullOrWhiteSpace(materialCode))
        {
            var code = materialCode.Trim();
            query = query.Where(x => x.MaterialCode != null && x.MaterialCode.Contains(code));
        }
        int total = 0;
        var items = query.OrderByDescending(x => x.Id).ToPageList(page, size, ref total);
        return Ok(new { success = true, total, page, size, items });
    }
}
