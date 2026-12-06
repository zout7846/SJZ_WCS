using System;
using System.Globalization;
using Model.PLC;
using Service.Protocol;

namespace Service.PLC
{
    /// <summary>点位值的编解码：复用 S7Codec 的字节级规则，与 TIA 布局一致。</summary>
    public static class SignalPointCodec
    {
        /// <summary>把读到的原始字节（长度 = point.Length）解码成可展示的值。</summary>
        public static string Decode(SignalPoint point, byte[] raw)
        {
            if (raw == null)
            {
                throw new ArgumentNullException(nameof(raw));
            }

            if (point.DataType.Equals("bool", StringComparison.OrdinalIgnoreCase))
            {
                return S7Codec.ReadBool(raw, 0, point.Bit) ? "true" : "false";
            }

            if (point.DataType.Equals("int", StringComparison.OrdinalIgnoreCase))
            {
                return S7Codec.ReadInt16(raw, 0).ToString(CultureInfo.InvariantCulture);
            }

            if (point.DataType.Equals("byte", StringComparison.OrdinalIgnoreCase))
            {
                return raw.Length > 0 ? raw[0].ToString(CultureInfo.InvariantCulture) : "0";
            }

            if (point.IsString)
            {
                return S7Codec.ReadString(raw, 0, point.StringMaxLength);
            }

            throw new NotSupportedException($"不支持的数据类型：{point.DataType}");
        }

        /// <summary>
        /// 把值编码成要写入 DB 的字节。bool 必须传当前同字节内容（currentByte），
        /// 否则会清掉同一字节里其余 7 个信号；非 bool 忽略该参数。
        /// </summary>
        public static byte[] Encode(SignalPoint point, string? value, byte[]? currentByte = null)
        {
            if (point.DataType.Equals("bool", StringComparison.OrdinalIgnoreCase))
            {
                byte[] data = new byte[1];
                if (currentByte != null && currentByte.Length > 0)
                {
                    data[0] = currentByte[0];
                }

                bool flag = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
                S7Codec.WriteBool(data, 0, point.Bit, flag);
                return data;
            }

            if (point.DataType.Equals("int", StringComparison.OrdinalIgnoreCase))
            {
                byte[] data = new byte[2];
                short number = short.Parse(value ?? "0", CultureInfo.InvariantCulture);
                S7Codec.WriteInt16(data, 0, number);
                return data;
            }

            if (point.DataType.Equals("byte", StringComparison.OrdinalIgnoreCase))
            {
                byte number = byte.Parse(value ?? "0", CultureInfo.InvariantCulture);
                return new[] { number };
            }

            if (point.IsString)
            {
                byte[] data = new byte[point.Length];
                S7Codec.WriteString(data, 0, value ?? "", point.StringMaxLength);
                return data;
            }

            throw new NotSupportedException($"不支持的数据类型：{point.DataType}");
        }
    }
}
