using Interface.PLC;
using Model.PLC;
using Model.Tasks;
using Service.Protocol;

namespace Service.Tasks
{
    /// <summary>后两条业务只读本工位协议。清申请仅写对应2字节，不猜任务类型值或整块写控制位。</summary>
    public class PlcBusinessIo
    {
        private readonly IPlcService _plc;
        public string PlcCode { get; }
        public int StationNo { get; }
        public int Offset { get; }

        public PlcBusinessIo(IPlcService plc, string plcCode, int stationNo, int offset)
        {
            _plc = plc;
            PlcCode = plcCode;
            StationNo = stationNo;
            Offset = offset;
        }

        /// <summary>拆垛出盘单侧22字节：请求bit0、整拆Int+2、已拆数量+4、类型+6、托盘+8、申请+20。</summary>
        public async Task<DestackerOutRequest> ReadOutAsync(CancellationToken token)
        {
            byte[] bytes = await ReadAsync(22, token);
            DestackerOutRequest value = new DestackerOutRequest();
            value.RequestOut = S7Codec.ReadBool(bytes, 0, 0);   // +0.0 请求出盘 Bool
            value.WholePallet = S7Codec.ReadInt16(bytes, 2);    // +2 整拆/零拆 Int
            value.DestackedBoxes = S7Codec.ReadInt16(bytes, 4); // +4 已拆数量 Int（PLC 新协议）
            value.PalletType = S7Codec.ReadInt16(bytes, 6);     // +6 托盘类型 Int
            value.PalletNo = S7Codec.ReadPalletNo(bytes, 8);    // +8 托盘号 String[10]
            value.RequestFlag = S7Codec.ReadInt16(bytes, 20);   // +20 出盘申请标志 Int
            return value;
        }

        /// <summary>垒盘申请单组186字节。保留15个槽位，不排序、不去重、不拿首号冒充底盘。</summary>
        public async Task<StackerState> ReadStackAsync(CancellationToken token)
        {
            byte[] bytes = await ReadAsync(186, token);
            StackerState value = new StackerState();
            value.InAllowed = S7Codec.ReadBool(bytes, 0, 0);
            value.InDone = S7Codec.ReadBool(bytes, 0, 1);
            value.PickStationIdle = S7Codec.ReadBool(bytes, 0, 2);
            value.RequestOut = S7Codec.ReadBool(bytes, 0, 3);
            // +1 空盘组任务类型不读：20261213 版点位已取消拣选口入库信息握手，入库类型不再回写 DB500。
            value.PalletCount = S7Codec.ReadInt16(bytes, 2);     // +2 托盘数量 Int
            // +4 起连续 15 个 S7 String[10]，每槽含 2 字节字符串头和 10 字节字符区。
            for (int i = 0; i < 15; i++) value.PalletNos[i] = S7Codec.ReadPalletNo(bytes, 4 + i * 12);
            value.RequestFlag = S7Codec.ReadInt16(bytes, 184);   // +184 空盘组回库申请标志 Int
            return value;
        }

        public async Task ClearOutAsync(string palletNo, CancellationToken token)
        {
            DestackerOutRequest value = await ReadOutAsync(token);
            if (value.RequestFlag == 0) return;
            if (value.PalletNo != palletNo || value.RequestFlag != 1)
                throw new InvalidOperationException("出盘申请已变化，不清其他托盘申请");
            await ClearAsync(20, token);
        }

        public async Task ClearStackAsync(string bottomPallet, CancellationToken token)
        {
            StackerState value = await ReadStackAsync(token);
            if (value.RequestFlag == 0) return;
            // 最底层托盘槽号等于托盘数量：7 个托盘取第 7 槽，15 个取第 15 槽。
            int bottomSlot = value.PalletCount - 1;
            if (bottomSlot < 0 || bottomSlot >= 15 || value.PalletNos[bottomSlot] != bottomPallet
                || value.RequestFlag != 1)
                throw new InvalidOperationException("空盘组底盘或申请已变化，禁止误清");
            await ClearAsync(184, token);
        }

        private async Task<byte[]> ReadAsync(int length, CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            PlcReadResult read = await _plc.ReadDbAsync(PlcCode, config.ReadDbNumber, Offset, length, token, false);
            if (read.Success == false || read.Data.Length != length) throw new IOException("读取业务申请失败：" + read.ErrorMessage);
            return read.Data;
        }

        private async Task ClearAsync(int relativeOffset, CancellationToken token)
        {
            PlcConfig config = RequireConfig();
            PlcWriteResult write = await _plc.WriteDbAsync(PlcCode, config.ReadDbNumber,
                Offset + relativeOffset, new byte[] { 0, 0 }, token);
            if (write.Success == false) throw new IOException(write.ErrorMessage);
        }

        private PlcConfig RequireConfig()
        {
            PlcConfig? config = _plc.GetConfig(PlcCode);
            if (config == null) throw new InvalidOperationException("未配置PLC：" + PlcCode);
            return config;
        }

    }
}
