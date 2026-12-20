using System.Buffers.Binary;
using System.Text;
using Model.RGV;

namespace Service.Protocol;

/// <summary>《WCS与RGV交互确认疑点》已列字段的编解码；S7 DINT 使用大端序，未给出的字段不臆造。</summary>
public static class RgvCodec
{
    public const int StatusLength = 17;
    // 2026-12-14 确认版：DB21 偏移 16 为避让任务 DINT，占 16～19 共 4 字节。
    public const int CommandLength = 20;
    public const int FeedbackLength = 15;
    internal const int CommandResponseOffset = 0;
    internal const int CommandTaskOffset = 4;
    internal const int ReceiveStationOffset = 8;
    internal const int DeliverStationOffset = 12;
    internal const int SafePositionOffset = 16;

    /// <summary>DB20：前 5 字节状态，偏移 6 任务号 DINT、10 实时位置 DINT、14 任务状态 INT、16 设备接收状态。</summary>
    public static RgvStatusData DecodeStatus(byte[] data)
    {
        RequireLength(data, StatusLength);
        if (data[1] > 1 || data[2] > 2 || data[3] > 2)
            throw new InvalidDataException("RGV 状态枚举值不符合协议，请核对 DB 地址及偏移");
        int taskNo = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(6, 4));
        int position = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(10, 4));
        short taskState = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(14, 2));
        return new RgvStatusData(data[0], data[1], data[2], data[3], data[4], taskNo, position, taskState,
            data[16] != 0);
    }

    /// <summary>解析 RGV PLC 的 S7 DB22。托盘号始于偏移 2，重发申请为 DBB14。</summary>
    public static RgvFeedbackData DecodeFeedback(byte[] data)
    {
        RequireLength(data, FeedbackLength);
        if (data[0] > 1 || data[1] > 1)
            throw new InvalidDataException("RGV 接货/送货申请不是 0/1，请核对反馈 DB");
        byte resend = data[14];
        if (resend > 1)
            throw new InvalidDataException("RGV 避让重发申请不是 0/1，请核对 DB22.DBB14");

        // 现场空串的最大长度字节曾读到 20。实际托盘号最多取字符区 4～13 的 10 字节。
        int length = data[3];
        if (length > 10 || length > data[2])
            throw new InvalidDataException("RGV PLC DB22 托盘号实际长度超出字符区");
        ReadOnlySpan<byte> pallet = data.AsSpan(4, length);
        foreach (byte value in pallet)
            if (value is < 32 or > 126) throw new InvalidDataException("RGV PLC DB22 托盘号含非法字符");
        return new RgvFeedbackData(data[0], data[1],
            S7Codec.NormalizePalletNo(Encoding.ASCII.GetString(pallet).Trim()), resend);
    }

    /// <summary>DB21：偏移 0/2 为响应和预留 INT，任务号/接货/送货在 4/8/12，避让任务 DINT 在 16。</summary>
    public static RgvCommandData DecodeCommand(byte[] data)
    {
        RequireLength(data, CommandLength);
        short response = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(CommandResponseOffset, 2));
        if (response is < 0 or > 3) throw new InvalidDataException("RGV 下发响应值不符合协议");
        short reserved = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(2, 2));
        return new(response, reserved,
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(CommandTaskOffset, 4)),
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(ReceiveStationOffset, 4)),
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(DeliverStationOffset, 4)),
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(SafePositionOffset, 4)));
    }

    /// <summary>短报文不能补零继续解析，否则可能把断线误判为空闲。</summary>
    private static void RequireLength(byte[] data, int length)
    {
        if (data.Length != length) throw new InvalidDataException($"RGV 报文长度应为 {length}，实际为 {data.Length}");
    }
}
