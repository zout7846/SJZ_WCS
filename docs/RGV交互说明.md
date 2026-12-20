# RGV 任务下发与调用说明

## 当前接货核验的数据来源

- RGV PLC 通过西门子 S7 通信。WCS 从 DB20 采集状态、向 DB21 下发指令、从 DB22 读取接送货反馈和 PLC 托盘号。
- 每台 RGV 上的相机有独立的 TCP 地址和端口。接货核验时短连本车相机，发送 `BRC_?` 的五个 ASCII 字节 `42 52 43 5F 3F`，将相机回包按 ASCII 解码后存入 `taskinfo.pickuptcpcode`。PLC 托盘号存入 `taskinfo.pickuprgvcode`。

依据《WCS与RGV交互确认.md》（2025-12 确认版）。位置坐标为 DINT，接货/送货目的地为工位号。

## 地址表

DB20，WCS 只读，共 17 字节：

| 偏移 | 类型 | 内容 |
| --- | --- | --- |
| 0 | BYTE | 报警 |
| 1 | BYTE | 运行模式：0 手动、1 自动 |
| 2 | BYTE | 货物状态：0 默认、1 无货、2 有货 |
| 3 | BYTE | 运行状态 |
| 4 | BYTE | 叠托数量 |
| 6 | DINT | 当前任务号 |
| 10 | DINT | 实时位置 |
| 14 | INT | 任务状态：0 无任务、1 进行中 |
| 16 | BOOL | 小车设备接收状态 |

DB21，WCS 读写，共 17 字节：

| 偏移 | 类型 | 内容 |
| --- | --- | --- |
| 0 | INT | 下发响应：0 无响应、1 下发完成、2 异常、3 复位 |
| 2 | INT | 预留 |
| 4 | DINT | 任务号 |
| 8 | DINT | 接货地 |
| 12 | DINT | 送货地 |
| 16 | DINT | 避让任务，默认下发 1（2026-12-14 确认版，占 16～19） |

DB22，WCS 只读，共 15 字节：

| 偏移 | 类型 | 内容 |
| --- | --- | --- |
| 0 | BYTE | 接货申请 |
| 1 | BYTE | 送货申请 |
| 2～13 | S7 String[10] | 托盘条码（偏移 2、3 为最大长度和实际长度，4～13 为字符区） |
| 14 | BYTE | 避让完成后请求重发，`DB22.DBB14 = 1` |

S7 DINT 为大端 32 位有符号整数，INT 为大端 16 位有符号整数。

## 在哪里调用

已有接口入口为 SJZ_WCS/Controllers/RgvController.cs 的 Dispatch，实际方法为 Service/RGV/RgvService.cs 的 DispatchAsync，接口为 IRgvService。Autofac 已注册，可直接通过构造函数注入使用。

前端入口：设备监控 → 对应 RGV 行 → 下发任务。填写整数任务号、本次阶段的目的地、接货或送货阶段。

```http
POST /api/rgv/RGV01/tasks
Content-Type: application/json
```

```json
{
  "taskNo": 2001,
  "receiveStation": 6203,
  "isDelivery": false
}
```

一次只下发一个阶段：接货只填 `receiveStation`，送货只填 `deliverStation`，另一个留 0，代码不会写入另一阶段的地址。

业务代码通过注入的 IRgvService 调用：

```csharp
RgvDispatchRequest request = new RgvDispatchRequest();
request.TaskNo = rgvTaskNo;                     // 已分配并持久保存的整数任务号
if (delivery)
{
    request.DeliverStation = deliverStation;    // 送货阶段只填送货地
}
else
{
    request.ReceiveStation = receiveStation;    // 接货阶段只填接货地
}
request.IsDelivery = delivery;                  // false=接货，true=送货，沿用同一任务号

RgvDispatchResult result = await _rgvService.DispatchAsync(rgvName, request, cancellationToken);
if (!result.Success)
{
    // 按 result.Message 记录或显示原因；通讯不确定时先核对设备。
    return;
}
// 这里只表示任务报文已发布，不能把搬运任务标记为完成。
```

自动调度计划接入位置是 Service/Task/TaskScheduling.cs 的 ExecuteReturnTrayAndPickAsync，目前仍为占位。

## 下发流程

1. 检查车号、数据库写入开关 `writeenabled` 和各区 DB 配置。
2. 检查任务号及本阶段目的地为正 DINT。
3. 实时读取 DB20/21/22；同车采集和下发共用一把锁。
4. 首次接货要求：无报警、自动模式、输送停止、货物状态=1（无货）、任务状态=0、送货申请=0、重发申请=0、DB21.0 为 0 或 1、DB21 任务号为 0 或等于 DB20 任务号。
5. 送货阶段要求：无报警、自动、输送停止、货物状态=2（有货）、送货申请=1、DB21.0 为 0 或 1、DB20 任务号与本次任务相同。
6. 避让重发要求：DB22.14=1、DB21.0 为 0 或 1、DB20 任务号一致、货物状态符合本阶段。
7. 若 DB21.0 为 1，先写 0，再写任务号（偏移 4）与本阶段目的地（偏移 8 或 12），读回核对；随后单独写 DB21.0=1 发布。
8. 发布后等 DB20 回显任务号（偏移 6）或设备接收状态（偏移 16）置位；确认接收后把 DB21 的任务号、接货地、送货地一起清 0，再把 DB21.0 置 1 表示可下发下一单。2 秒内未确认则保留报文并记录日志。
9. 接货异常：先写 DB21.16=1，再写 DB21.0=2。复位只写 DB21.0=3。
10. 写入结果不确定时返回通讯错误；不自动重发、不自动标记搬运完成。

## 结果与验证

Success=true 仅表示已发布，不表示 PLC 已接收或搬运完成。AlreadyPublished=true 表示未重复写入。通讯失败或结果未知时 CommunicationFailure=true，API 返回 HTTP 502；联锁或开关未满足返回 HTTP 409，API 参数不合法返回 HTTP 400。

车载任务号为 1~2147483647 的整数，不能从 WCS 字符串任务号截断、哈希或取模得到。只由一个 WCS 实例负责同车下发，原始 DB 调试写入不能同时操作该车。

现场待确认：小车设备接收状态（DB20.16）的置位时机与含义、RGV 收到任务后的启动条件、标志清零方和时机、接收与正常完成判定、取消和故障反馈、托盘字符串格式及长度。

## 2026-11-21 拆垛任务调用

四组业务已调用接货及送货阶段接口；WMS 尚未确定，两个查询空方法返回 null，当前自动流程等待 WMS。
ReadPalletNoAsync 先实时核对任务号、有货、送货申请，再读取 DB22 偏移 2 的 S7 字符串头及实际字符，
不固定猜测条码长度。送货阶段不把下发区尚未消费的相同接货报文误认为送货已发布。
托盘不匹配默认送本站群拣选口 xx01，异常口可在工位配置修改。
具体步骤和未确认现场参数见《四组PLC业务流程.md》。
