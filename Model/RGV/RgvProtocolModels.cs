using System.ComponentModel.DataAnnotations;

namespace Model.RGV;

/// <summary>每台车的地址配置。已确认 DB21 为 WCS 下发、DB22 为 RGV 反馈；与 DB20 状态区独立。</summary>
public sealed class RgvProtocolConfig
{
    public int StatusDbNumber { get; set; } = 20;
    public int CommandDbNumber { get; set; } = 21;
    public int FeedbackDbNumber { get; set; } = 22;
    // 只有现场确认地址、下发标志复位规则后才开启；后台采集永远不主动写设备。
    public bool WriteEnabled { get; set; }
}

/// <summary>DB20 的 17 字节状态：任务号偏移 6、实时位置偏移 10、任务状态偏移 14、设备接收状态偏移 16。</summary>
public sealed record RgvStatusData(byte Alarm, byte Mode, byte GoodsState, byte RunState, byte PalletCount,
    int TaskNo, int Position, short TaskState, bool DeviceReceiveState);

/// <summary>DB22 接货/送货申请、托盘条码、避让重发申请。</summary>
public sealed record RgvFeedbackData(byte ReceiveRequest, byte DeliverRequest, string PalletNo = "", short ResendRequest = 0);

/// <summary>DB21 的 17 字节任务区。Response=1 表示报文已发布。</summary>
public sealed record RgvCommandData(short Response, short Reserved, int TaskNo, int ReceiveStation,
    int DeliverStation, int AvoidancePosition);

/// <summary>任务发送参数。车载任务号必须由调用方持久分配，原 WCS 字符串任务号不能直接传入。</summary>
public sealed class RgvDispatchRequest
{
    [Range(1, int.MaxValue, ErrorMessage = "RGV 任务号必须为 1~2147483647 的整数")]
    public int TaskNo { get; set; }
    // 只填本次阶段的目的地：接货阶段填 ReceiveStation，送货阶段填 DeliverStation，另一个留空。
    public int ReceiveStation { get; set; }
    public int DeliverStation { get; set; }
    // false=首次接货下发；true=同一任务接货后响应 PLC 的送货申请。
    public bool IsDelivery { get; set; }
    public bool IsResend { get; set; }
    // 本任务托盘号。车辆回显任务号异常时按 DB22 托盘码认定同一任务，避免整条线卡在握手。
    public string? PalletNo { get; set; }
}

/// <summary>单次完整采集结果；失败时整体替换，防止沿用上次成功的数据判定空闲。</summary>
public sealed record RgvSnapshot
{
    public string Name { get; init; } = "";
    public bool Connected { get; init; }
    public bool Success { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public int StaleAfterMs { get; init; } = 5000;
    public bool IsFresh => Success && DateTimeOffset.UtcNow - UpdatedAt < TimeSpan.FromMilliseconds(StaleAfterMs);
    public bool CanReceive => IsFresh && Connected && Status is { Alarm: 0, Mode: 1, GoodsState: 1, RunState: 0, TaskState: 0 }
        && Feedback is { DeliverRequest: 0, ResendRequest: 0 } && Command is { Response: 0 or 1 } command
        && (command.TaskNo == 0 || command.TaskNo == Status.TaskNo);
    public string Error { get; init; } = "";
    public int StatusDbNumber { get; init; }
    public int CommandDbNumber { get; init; }
    public int FeedbackDbNumber { get; init; }
    public bool WriteEnabled { get; init; }
    public RgvStatusData? Status { get; init; }
    public RgvFeedbackData? Feedback { get; init; }
    public RgvCommandData? Command { get; init; }
}

public sealed record RgvPickupCodes(string PlcCode, string TcpCode);

/// <summary>接货已完成，但是 PLC 识别或 TCP 扫码未取得有效结果。</summary>
public sealed class RgvPickupScanException(string message, string? plcCode, string? tcpCode) : IOException(message)
{
    public string? PlcCode { get; } = plcCode;
    public string? TcpCode { get; } = tcpCode;
}

/// <summary>区分参数/业务拒绝和通讯不确定，避免调用方对结果不明的下发自动重试。</summary>
public sealed record RgvDispatchResult(bool Success, string Message, bool AlreadyPublished = false, bool CommunicationFailure = false);
