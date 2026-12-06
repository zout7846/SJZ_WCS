# PLC 连接与日志流程

1. 启动时从数据库 `PLCinfo` 和 `RGVinfo` 读取设备配置；修改设备配置后重启应用；`PlcSettings:AutoReconnect` 开启时，每设备独立后台按 `ReconnectSeconds` 周期尝试连接。也可调用 `POST /api/plc/PLC1/connect` 主动连接。
2. 连接先检查 IP 并 Ping；Ping 成功或 Windows 拒绝执行 ICMP 探测时，尝试指定端口的 S7 握手。Ping 超时或报告目标不可达时结束本轮。握手成功仅表示 S7 会话建立，后台随后监测 DB 心跳。空 PLC 可以握手成功，但缺少心跳 DB 时会报告心跳失败并关闭会话。型号、IP、端口、机架和插槽应与现场一致。
3. `GET /api/plc/PLC1/status` 查看 `isConnected`、`lastPingResult`、`lastError`（连接错误）和 `lastCommunicationError`（最近一次读写错误；成功读写后清空）。`Address out of range` 通常意味着请求的 DB 不存在、长度不足或地址不匹配，应检查 DB 号、起始字节和长度及 PLC 访问配置。
4. 当前 `PlcSettings:PollEnabled` 为 `false`，关闭拆垛 PLC 的业务周期采集。DB 心跳监测独立执行，每轮后台循环检查一次，不受此开关影响。完成现场业务 DB 配置后再开启业务采集。此开关也不关闭发送队列、任务调度或 RGV 采集，它们有各自逻辑与配置。
5. 自定义日志先写内容根目录下的 `logs/日期.jsonl`，再尝试写 `SysLog`。数据库写入失败后间隔 30 秒再试，期间继续尝试写文件；该间隔内的记录不会自动补写数据库。日志写入目前是同步的，数据库首次连接超时可能延迟调用。
6. 连接参数以数据库中的设备记录为准，不根据点位表标题自动切换型号。电脑与 PLC 接通后确认实际 IP、网段、路由以及 TCP 端口可达，并核对型号和机架/插槽。状态中的“Ping 受限”表示系统拒绝了探测，请查看同一设备的 S7 和心跳结果。修改数据库配置后重启应用，再检查状态和日志。

## 连接代码与调用

连接顺序：数据库配置 → 检查 IP → Ping → S7 握手 → 后台 DB 心跳监测和回环。
每次调用只尝试一次，失败重试由后台服务控制，不在连接方法里循环。

- 底层实现：`Service/PLC/S7PlcClient.cs` 的 `ConnectAsync`。使用普通属性、显式类型、if 判断和 using 代码块，关键步骤均有注释。
- 业务调用：注入 `IPlcService` 后，调用 `await plcService.ConnectAsync("PLC1", cancellationToken)`。返回 false 时，通过 `GetStatus("PLC1").LastError` 查看原因。
- 页面手动连接：`POST /api/plc/PLC1/connect`。S7 成功返回 HTTP 200、`success=true`；失败返回 HTTP 502、`success=false` 和具体原因。
- 后台连接：`PlcBackgroundService` 为每台设备启动独立循环，调用 `MaintainDeviceAsync`；已连接设备跳过重连。自动重连与手动连接共用同一底层方法。
- 主动断开：`POST /api/plc/PLC1/disconnect`。关闭并释放连接对象，失败返回 HTTP 502。开启自动重连时，下一轮后台检查仍会重连；需要保持断开时应关闭 `AutoReconnect` 并重启应用。

连接、断开和读写使用同一个信号量，防止同一 S7 会话被多个请求同时操作。
Ping 与 S7 握手分别使用数据库中的 `Timeout`，单位为毫秒，必须大于 0；不会偷偷改成其他超时时间。
应用停止或调用方取消时释放连接并向上抛出取消异常，不记录为设备故障。
所有连接结果使用 `ILogService` 自定义日志；后台连续连接失败最多每 30 秒记录一次，最新失败原因始终可从状态接口读取。

## 与最新点位协议的关系

按2026-11-24点位：DB500完整139点、字节0～349；DB600完整101点、字节0～593。
S7 握手方法不访问 DB，每台设备的后台循环通过 `MaintainDeviceAsync` 调用客户端心跳方法。

1. 从配置的读取 DB（拆垛为 DB600）读取字节 0 的位 0，即 `DB600.DBX0.0`。
2. 原值回写配置的写入 DB（拆垛为 DB500）的位 0，即 `DB500.DBX0.0`。使用 S7 按位写入，不覆盖同字节其他位。
3. 第一次采样建立基准，状态为“等待 PLC 心跳翻转”；发现翻转且回写成功，才将 `HeartbeatHealthy` 置为 true。
4. 心跳不变达到 `PlcSettings:HeartbeatTimeoutMs`，或读取、回环失败，记录自定义失败日志，关闭连接，清除心跳正常状态，由后台按原重连配置重试。

后台每轮检查一次，循环间隔使用 `PollIntervalMs`（默认 500ms），实际间隔还包含本轮重连、采集和发送耗时。超时默认 10000ms，使用单调计时，不受电脑时间调整影响。超时必须大于循环间隔。文档未给出 PLC 翻转周期，10 秒为本次应用默认值，现场需要与 PLC 程序约定匹配，避免采样周期与翻转周期一致导致漏掉变化。
状态接口新增 `heartbeatValue`、`heartbeatHealthy`、`heartbeatError`、`lastHeartbeatChangeTime`；页面显示 DB 心跳状态。`isConnected` 表示 S7 会话状态，不等同于心跳正常。
RGV 文档未定义拆垛心跳，RGV 不参与这两个地址的读写。
业务 DB500 下发仍只包含拆垛位和扫码信息的 80 点，字节 2～201；心跳回环由专用方法维护，不经过业务发送队列。

## 离线验证

`Tests/Plc.ConnectionChecks` 使用本机回环地址、随机 TCP 端口模拟 S7 握手，不访问数据库和现场设备。
检查空 IP、Ping 成功但端口未监听、正常握手、重复连接、空 PLC 的 DB 地址越界、断开再连接、握手超时、调用方取消，以及心跳首次采样、上下沿、按位回环地址、心跳停滞、心跳 DB 缺失和重连状态清理，共 33 项。

执行：`dotnet run --project Tests/Plc.ConnectionChecks/Plc.ConnectionChecks.csproj`。
离线模拟通过不代表现场参数已确认，上线前仍需使用现场 PLC 验证。

2026-11-21补充：连接、心跳和发送队列按设备独立循环。四组业务直接实时读取各自工位，详见《四组PLC业务流程.md》。
