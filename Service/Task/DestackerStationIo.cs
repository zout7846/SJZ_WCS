using System.Collections.Concurrent;
using Interface.Logs;
using Interface.PLC;
using Model.Logs;
using Model.PLC;
using Model.Tasks;
using Service.Protocol;

namespace Service.Tasks
{
    /// <summary>
    /// 单工位协议访问。读取本工位 DB600 入盘状态，只清已受理的本侧入盘申请标志，避免覆盖邻位。
    /// DB号来自设备数据库，偏移由各组代码按协议给定，不按名称推算地址。
    /// </summary>
    public class DestackerStationIo
    {
        private readonly IPlcService _plc;
        public string PlcCode { get; }
        public int StationNo { get; }
        public int ReadOffset { get; }

        public DestackerStationIo(IPlcService plc, string plcCode, int stationNo, int readOffset)
        {
            _plc = plc;
            PlcCode = plcCode;
            StationNo = stationNo;
            ReadOffset = readOffset;
        }

        /// <summary>一次读取本侧 16 字节。2026-12-04 起不再有允许进盘/进盘完成位。</summary>
        public async Task<DestackerStationState> ReadAsync(CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            PlcReadResult read = await _plc.ReadDbAsync(PlcCode, config.ReadDbNumber, ReadOffset, 16, token, false);
            RequireRead(read, 16);
            DestackerStationState state = new DestackerStationState();
            state.Idle = S7Codec.ReadBool(read.Data, 0, 0);             // +0.0 本侧空闲
            state.RequestOutToRgv = S7Codec.ReadBool(read.Data, 0, 1);  // +0.1 顶升位请求出至拆垛位，仅供RGV/PLC交互，WCS不判定
            state.LiftPalletNo = S7Codec.ReadPalletNo(read.Data, 2);     // +2 顶升位托盘号 String[10]
            state.RequestFlag = S7Codec.ReadInt16(read.Data, 14);       // +14 入盘申请 Int，1 表示申请
            return state;
        }

        /// <summary>Step8仅清本工位DB600申请Int；不整块回写、不修改邻侧申请。</summary>
        public async Task ClearRequestAsync(CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            await WriteAsync(config.ReadDbNumber, ReadOffset + 14, new byte[] { 0, 0 }, token);
        }

        /// <summary>RGV 任务下发成功后，把本侧 DB600 申请任务标志位（+14 Int）置1。</summary>
        public async Task SetRequestFlagAsync(CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            byte[] value = new byte[2];
            S7Codec.WriteInt16(value, 0, 1);
            await WriteAsync(config.ReadDbNumber, ReadOffset + 14, value, token);
        }

        /// <summary>
        /// 编码一侧产品业务区（不含产品箱码和收到标志）：Int 大端 2 字节、String[10] 含 2 字节头，总长 46。
        /// 箱码/监管码/三期三个开关先取工位设置；监管码在 StoreProduct 中按 WMS 扫码要求覆盖（国内需扫、国外关闭）。
        /// </summary>
        public static byte[] BuildPayload(WmsPalletResponse p, DestackerStationSetting setting)
        {
            if (p.ProductType == null || p.PalletBoxCount == null || p.WholePallet == null || p.DestackBoxCount == null
                || p.CartonLength == null || p.CartonWidth == null || p.CartonHeight == null)
            {
                throw new InvalidOperationException("WMS托盘信息缺少拆垛必需字段");
            }
            if (p.ProductType <= 0 || p.PalletBoxCount <= 0 || p.DestackBoxCount <= 0
                || p.DestackBoxCount > p.PalletBoxCount || (p.WholePallet != 1 && p.WholePallet != 2)
                || p.CartonLength <= 0 || p.CartonWidth <= 0 || p.CartonHeight <= 0)
            {
                throw new InvalidOperationException("WMS产品、箱数、整拆模式或纸箱尺寸不合法");
            }
            if (string.IsNullOrEmpty(p.PalletCode) || p.PalletCode.Length > 10)
            {
                throw new InvalidOperationException("托盘号必须为1~10个ASCII字符，不允许截断");
            }
            foreach (char character in p.PalletCode)
            {
                if (character > 127) throw new InvalidOperationException("PLC托盘号只支持ASCII字符");
            }
            byte[] data = new byte[46];
            S7Codec.WriteInt16(data, 0, p.ProductType.Value); // 产品信息
            S7Codec.WriteInt16(data, 2, p.PalletBoxCount.Value); // 托盘箱数
            S7Codec.WriteInt16(data, 4, p.WholePallet.Value); // 整拆1/零拆2
            S7Codec.WriteInt16(data, 6, p.DestackBoxCount.Value); // 本次拆垛箱数
            S7Codec.WriteString(data, 8, p.PalletCode, 10); // 托盘号
            S7Codec.WriteInt16(data, 20, p.CartonLength.Value); // 纸箱长
            S7Codec.WriteInt16(data, 22, p.CartonWidth.Value); // 纸箱宽
            S7Codec.WriteInt16(data, 24, p.CartonHeight.Value); // 纸箱高
            // 抓取偏移量暂未标定，默认给 PLC 发 0。
            S7Codec.WriteInt16(data, 26, 0); // X轴抓取偏移
            S7Codec.WriteInt16(data, 28, 0); // Y轴抓取偏移
            S7Codec.WriteInt16(data, 30, 0); // Z轴抓取偏移
            S7Codec.WriteInt16(data, 32, p.Reserved1); // 备用1
            S7Codec.WriteInt16(data, 34, p.Reserved2); // 备用2
            S7Codec.WriteInt16(data, 36, p.Reserved3); // 备用3
            S7Codec.WriteInt16(data, 38, p.Reserved4); // 备用4
            short box = 0;
            short regulatory = 0;
            short dates = 0;
            if (setting.EnableBoxCode) box = 1;
            if (setting.EnableRegulatoryCode) regulatory = 1;
            if (setting.EnableThreeDates) dates = 1;
            S7Codec.WriteInt16(data, 40, box);
            S7Codec.WriteInt16(data, 42, regulatory);
            S7Codec.WriteInt16(data, 44, dates);
            return data;
        }

        private PlcConfig RequireConfig()
        {
            PlcConfig? config = _plc.GetConfig(PlcCode);
            if (config == null || config.ReadDbNumber <= 0 || config.WriteDbNumber <= 0)
                throw new InvalidOperationException("未配置PLC及读写DB：" + PlcCode);
            return config;
        }

        private async Task WriteAsync(int db, int offset, byte[] data, CancellationToken token)
        {
            PlcWriteResult result = await _plc.WriteDbAsync(PlcCode, db, offset, data, token);
            if (result.Success == false) throw new IOException(result.ErrorMessage);
        }

        private static void RequireRead(PlcReadResult result, int expectedLength)
        {
            if (result.Success == false) throw new IOException(result.ErrorMessage);
            if (result.Data == null || result.Data.Length != expectedLength) throw new IOException("PLC返回长度不正确");
        }
    }

    /// <summary>本侧 DB600 产品信息申请区。读取托盘号及申请，PLC 收到回复后清申请。</summary>
    public sealed class DestackerProductRequestIo
    {
        private readonly IPlcService _plc;
        private readonly ILogService _logs;
        private readonly string _plcCode;
        private readonly int _offset;

        public DestackerProductRequestIo(IPlcService plc, string plcCode, int offset, ILogService logs)
        {
            _plc = plc;
            _plcCode = plcCode;
            _offset = offset;
            _logs = logs;
        }

        /// <summary>只读取本侧产品申请14字节：托盘String[10]在+0，申请Int在+12。</summary>
        public async Task<DestackerProductRequest> ReadProductRequestAsync(CancellationToken token)
        {
            PlcConfig config = _plc.GetConfig(_plcCode) ?? throw new InvalidOperationException("未配置PLC：" + _plcCode);
            PlcReadResult read = await _plc.ReadDbAsync(_plcCode, config.ReadDbNumber,
                _offset, 14, token, false);
            if (!read.Success || read.Data.Length != 14) throw new IOException("读取产品信息申请失败：" + read.ErrorMessage);
            DestackerProductRequest request = new DestackerProductRequest();
            request.PalletNo = S7Codec.ReadPalletNo(read.Data, 0);
            request.RequestFlag = S7Codec.ReadInt16(read.Data, 12);
            return request;
        }

        /// <summary>发送信息前核对申请仍属于当前托盘，避免把旧托盘信息交给新请求。</summary>
        public async Task CheckProductRequestAsync(string palletNo, CancellationToken token)
        {
            DestackerProductRequest request = await ReadProductRequestAsync(token);
            if (request.RequestFlag != 1 || request.PalletNo != palletNo)
                throw new InvalidOperationException("产品信息申请已变化，禁止发送旧托盘信息");
        }

        /// <summary>PLC接收信息后，仅清本侧申请Int；写失败可重试清0，不重复置收到标志。</summary>
        public async Task ClearProductRequestAsync(string palletNo, CancellationToken token)
        {
            DestackerProductRequest request = await ReadProductRequestAsync(token);
            if (request.RequestFlag == 0) return;
            // 托盘号已被 PLC 清空时仍允许清除滞留申请；仅当申请已切换到其他托盘时才拒绝。
            if (!string.IsNullOrWhiteSpace(request.PalletNo) && request.PalletNo != palletNo)
                throw new InvalidOperationException("产品信息申请已变化，禁止清除其他托盘申请");
            PlcConfig config = _plc.GetConfig(_plcCode) ?? throw new InvalidOperationException("未配置PLC：" + _plcCode);
            PlcWriteResult write = await _plc.WriteDbAsync(_plcCode, config.ReadDbNumber, _offset + 12, new byte[] { 0, 0 }, token);
            if (!write.Success) throw new IOException("清除产品信息申请失败：" + write.ErrorMessage);
            _logs.WritePlc(LogRiskLevel.Low, "PLC/" + _plcCode, "产品申请",
                $"清产品信息申请标志=0，托盘号={palletNo}",
                detail: $"DB{config.ReadDbNumber} 偏移{_offset + 12}：申请标志 1→0；托盘号='{palletNo}'（ASCII）",
                target: palletNo);
        }

    }

    /// <summary>本侧 DB500 产品区。先写数据并读回，最后单独置收到标志。</summary>
    public sealed class DestackerProductWriter
    {
        private readonly IPlcService _plc;
        private readonly ILogService _logs;
        private readonly string PlcCode;
        private readonly int WriteOffset;
        private readonly int _payloadLength;

        public DestackerProductWriter(IPlcService plc, string plcCode, int writeOffset, int payloadLength,
            ILogService logs)
        {
            _plc = plc;
            _logs = logs;
            PlcCode = plcCode;
            WriteOffset = writeOffset;
            _payloadLength = payloadLength;
        }

        /// <summary>旧收到标志必须为0。业务字节发送成功后读回核对，失败不能进入置标志步骤。</summary>
        public async Task WritePayloadAsync(byte[] payload, CancellationToken token)
        {
            if (payload.Length != _payloadLength) throw new ArgumentException("本侧业务区长度应为" + _payloadLength);
            PlcConfig config = RequireConfig();
            if (await ReadReceiptAsync(token) != 0)
            {
                throw new InvalidOperationException("上一份拆垛信息尚未被PLC接收，等待收到标志清0");
            }
            await WriteAsync(config.WriteDbNumber, WriteOffset, payload, token);
            await VerifyPayloadAsync(payload, token);
            string payloadPalletNo = payload.Length >= 58 ? S7Codec.ReadString(payload, 20, 10) : "";
            _logs.WritePlc(LogRiskLevel.Low, "PLC/" + PlcCode, "产品信息",
                $"写入产品信息并读回一致（DB{config.WriteDbNumber} 偏移{WriteOffset}）",
                detail: DescribePayload(payload),
                target: string.IsNullOrWhiteSpace(payloadPalletNo) ? PlcCode : payloadPalletNo);
        }

        /// <summary>Step8写后、Step9提交前都核对同一份数据，防止重连后把被改写的数据提交给PLC。</summary>
        public async Task VerifyPayloadAsync(byte[] payload, CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            PlcReadResult read = await _plc.ReadDbAsync(PlcCode, config.WriteDbNumber, WriteOffset, payload.Length, token, false);
            RequireRead(read, payload.Length);
            for (int i = 0; i < payload.Length; i++)
            {
                if (read.Data[i] != payload[i]) throw new IOException("业务数据读回不一致，禁止置收到标志");
            }
        }

        /// <summary>各标志位上次写入时间：同一标志位 2 秒内只允许写一次。</summary>
        private static readonly ConcurrentDictionary<string, DateTime> LastFlagWrites = new();
        private const int FlagDedupMilliseconds = 2000;

        /// <summary>Step9最后单独写本侧收到标志 Int=1；PLC收到后自行清0。同一标志位2秒内只写一次。</summary>
        public async Task PublishAsync(string? palletNo, CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            int flagOffset = WriteOffset + _payloadLength;
            string flagKey = PlcCode + ":" + config.WriteDbNumber + ":" + flagOffset;
            DateTime now = DateTime.UtcNow;
            if (LastFlagWrites.TryGetValue(flagKey, out DateTime last)
                && (now - last).TotalMilliseconds < FlagDedupMilliseconds)
            {
                _logs.WritePlc(LogRiskLevel.Low, "PLC/" + PlcCode, "产品信息",
                    $"2秒内重复置收到标志，已跳过（DB{config.WriteDbNumber} 偏移{flagOffset}"
                    + (string.IsNullOrWhiteSpace(palletNo) ? "" : "，托盘 " + palletNo) + "）",
                    detail: $"DB{config.WriteDbNumber}：收到标志（Int）=1；距上次写入 "
                        + (now - last).TotalMilliseconds.ToString("0") + "ms，未重复下发",
                    target: string.IsNullOrWhiteSpace(palletNo) ? PlcCode : palletNo);
                return;
            }

            await WriteAsync(config.WriteDbNumber, flagOffset, new byte[] { 0, 1 }, token);
            LastFlagWrites[flagKey] = now;
            _logs.WritePlc(LogRiskLevel.Low, "PLC/" + PlcCode, "产品信息",
                $"置收到标志=1（DB{config.WriteDbNumber} 偏移{flagOffset}"
                + (string.IsNullOrWhiteSpace(palletNo) ? "" : "，托盘 " + palletNo) + "）",
                detail: $"DB{config.WriteDbNumber}：收到标志（Int）=1；产品区起始={WriteOffset}；长度={_payloadLength}",
                target: string.IsNullOrWhiteSpace(palletNo) ? PlcCode : palletNo);
        }

        /// <summary>清除滞留的收到标志（仅在产品区托盘已无未完成任务时调用），并解除置标志去重，允许重新回复。</summary>
        public async Task ClearReceiptAsync(CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            int flagOffset = WriteOffset + _payloadLength;
            await WriteAsync(config.WriteDbNumber, flagOffset, new byte[] { 0, 0 }, token);
            LastFlagWrites.TryRemove(PlcCode + ":" + config.WriteDbNumber + ":" + flagOffset, out _);
        }

        /// <summary>把 58 字节产品区按字段渲染成可读文本，写入日志明细。</summary>
        private static string DescribePayload(byte[] payload)
        {
            if (payload.Length < 58) return "HEX=" + Convert.ToHexString(payload);
            string boxCode = S7Codec.ReadString(payload, 0, 10);
            string palletNo = S7Codec.ReadString(payload, 20, 10);
            return "产品箱码='" + boxCode + "'（ASCII）；产品信息=" + S7Codec.ReadInt16(payload, 12)
                + "；托盘箱数=" + S7Codec.ReadInt16(payload, 14)
                + "；整拆模式=" + S7Codec.ReadInt16(payload, 16) + "（1整拆/2零拆）"
                + "；拆垛箱数=" + S7Codec.ReadInt16(payload, 18)
                + "；托盘号='" + palletNo + "'（ASCII）"
                + "；纸箱尺寸=" + S7Codec.ReadInt16(payload, 32) + "x" + S7Codec.ReadInt16(payload, 34)
                + "x" + S7Codec.ReadInt16(payload, 36)
                + "；扫箱码=" + S7Codec.ReadInt16(payload, 52)
                + "；扫监管码=" + S7Codec.ReadInt16(payload, 54)
                + "；扫三期=" + S7Codec.ReadInt16(payload, 56);
        }

        public async Task<short> ReadReceiptAsync(CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            PlcReadResult read = await _plc.ReadDbAsync(PlcCode, config.WriteDbNumber, WriteOffset + _payloadLength, 2, token, false);
            RequireRead(read, 2);
            return S7Codec.ReadInt16(read.Data, 0);
        }

        /// <summary>读取 PLC 产品区当前写入的托盘号，用于确认产品信息已由 PLC 产品申请任务回复。</summary>
        public async Task<string> ReadPalletNoAsync(CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            PlcReadResult read = await _plc.ReadDbAsync(PlcCode, config.WriteDbNumber, WriteOffset + 20, 12, token, false);
            RequireRead(read, 12);
            return S7Codec.ReadString(read.Data, 0, 10);
        }

        /// <summary>读取 PLC 产品区当前托盘的整托箱数（产品区 +14，Int16）。</summary>
        public async Task<short> ReadBoxCountAsync(CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            PlcReadResult read = await _plc.ReadDbAsync(PlcCode, config.WriteDbNumber, WriteOffset + 14, 2, token, false);
            RequireRead(read, 2);
            return S7Codec.ReadInt16(read.Data, 0);
        }

        private PlcConfig RequireConfig()
        {
            PlcConfig? config = _plc.GetConfig(PlcCode);
            if (config == null || config.ReadDbNumber <= 0 || config.WriteDbNumber <= 0)
                throw new InvalidOperationException("未配置PLC及读写DB：" + PlcCode);
            return config;
        }

        private async Task WriteAsync(int db, int offset, byte[] data, CancellationToken token)
        {
            PlcWriteResult result = await _plc.WriteDbAsync(PlcCode, db, offset, data, token);
            if (result.Success == false) throw new IOException(result.ErrorMessage);
        }

        private static void RequireRead(PlcReadResult result, int expectedLength)
        {
            if (result.Success == false) throw new IOException(result.ErrorMessage);
            if (result.Data == null || result.Data.Length != expectedLength) throw new IOException("PLC返回长度不正确");
        }
    }
}
