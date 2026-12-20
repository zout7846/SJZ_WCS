using System.Text;

namespace Service.Protocol
{
    /// <summary>
    /// S7 数据区基础读写：按 DB 字节偏移直接读写，不做对象/反射转换。
    /// <para>规则与 TIA 一致：整型为大端；Bool 是某字节里的 1 个位；S7 String 是 [最大字符数][实际字符数] + ASCII，总长 = 2 + 最大字符数。</para>
    /// <para>调用方负责保证 offset 不越界；codec 的 Parse/ToBytes 已按协议长度校验。</para>
    /// </summary>
    public static class S7Codec
    {
        /// <summary>读 1 个位（Bool）：返回 data[byteOffset] 的第 bit 位（bit 0~7），该位为 1 时返回 true。</summary>
        public static bool ReadBool(byte[] data, int byteOffset, int bit)
        {
            return (data[byteOffset] & (1 << bit)) != 0;
        }

        /// <summary>写 1 个位（Bool）：value 为 true 时把第 bit 位置 1，否则清 0（不影响同字节其它位）。</summary>
        public static void WriteBool(byte[] data, int byteOffset, int bit, bool value)
        {
            if (value)
            {
                data[byteOffset] |= (byte)(1 << bit);
            }
            else
            {
                data[byteOffset] &= (byte)~(1 << bit);
            }
        }

        /// <summary>读 Int16（TIA Int，2 字节大端）：高字节在前。</summary>
        public static short ReadInt16(byte[] data, int byteOffset)
        {
            return (short)((data[byteOffset] << 8) | data[byteOffset + 1]);
        }

        /// <summary>写 Int16（2 字节大端）。</summary>
        public static void WriteInt16(byte[] data, int byteOffset, short value)
        {
            data[byteOffset] = (byte)(value >> 8);
            data[byteOffset + 1] = (byte)value;
        }

        /// <summary>读 Int32（TIA DInt，4 字节大端）。</summary>
        public static int ReadInt32(byte[] data, int byteOffset)
        {
            return (data[byteOffset] << 24) | (data[byteOffset + 1] << 16) | (data[byteOffset + 2] << 8) | data[byteOffset + 3];
        }

        /// <summary>写 Int32（4 字节大端）。</summary>
        public static void WriteInt32(byte[] data, int byteOffset, int value)
        {
            data[byteOffset] = (byte)(value >> 24);
            data[byteOffset + 1] = (byte)(value >> 16);
            data[byteOffset + 2] = (byte)(value >> 8);
            data[byteOffset + 3] = (byte)value;
        }

        /// <summary>
        /// 读取拆垛业务的托盘号 String[10]。空槽允许未初始化，非空槽的长度必须符合字符串头。
        /// 现场 PLC 用字符区直接写托盘号、未维护实际长度字节（长度恒为 0），此时按 NUL 截断兜底。
        /// </summary>
        public static string ReadPalletNo(byte[] data, int offset)
        {
            int capacity = data[offset];
            int length = data[offset + 1];
            if (length == 0) return ReadPalletNoWithoutLength(data, offset, capacity);
            if (capacity > 10 || length > capacity)
                throw new IOException("PLC 托盘号 String[10] 长度不合法");
            return NormalizePalletNo(Encoding.ASCII.GetString(data, offset + 2, length));
        }

        /// <summary>
        /// PLC 托盘号清理：X/x 是未写入位的填充符，其他非字母数字字符也视为非法，一并去掉。
        /// </summary>
        public static string NormalizePalletNo(string value)
        {
            if (value.Length == 0) return value;
            StringBuilder builder = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (c is >= '0' and <= '9'
                    || c is >= 'A' and <= 'Z' and not 'X'
                    || c is >= 'a' and <= 'z' and not 'x')
                {
                    builder.Append(c);
                }
            }
            return builder.ToString();
        }

        /// <summary>读取 PLC 托盘号字符串，并去掉 X 填充和其他非法字符。</summary>
        public static string ReadPalletString(byte[] data, int byteOffset, int maxLength)
            => NormalizePalletNo(ReadString(data, byteOffset, maxLength));

        /// <summary>长度字节未维护时最多读取 10 个字符；出现 NUL 或非可打印 ASCII 认为整槽无效。</summary>
        private static string ReadPalletNoWithoutLength(byte[] data, int offset, int capacity)
        {
            int limit = capacity is > 0 and <= 10 ? capacity : 10;
            int length = 0;
            while (length < limit && data[offset + 2 + length] != 0) length++;
            if (length == 0) return "";
            for (int i = 0; i < length; i++)
            {
                byte value = data[offset + 2 + i];
                if (value < 0x20 || value > 0x7E) return "";
            }
            return NormalizePalletNo(Encoding.ASCII.GetString(data, offset + 2, length));
        }

        /// <summary>
        /// 读 S7 String：位置 byteOffset 起是头 2 字节（最大字符数、实际字符数），随后 ASCII。
        /// 最大长度合法时以实际长度为准（实际长度 0 表示空串，字符区残留不再读出）；
        /// 只有头字节不可信（最大长度异常或实际长度 &gt; 最大长度）才按 NUL 截断兜底。
        /// </summary>
        public static string ReadString(byte[] data, int byteOffset, int maxLength)
        {
            if (maxLength <= 0)
            {
                return "";
            }

            int declaredMax = data[byteOffset];
            int actualLength = data[byteOffset + 1];
            int length;
            if (declaredMax > 0 && declaredMax <= maxLength && actualLength <= maxLength)
            {
                length = actualLength;
            }
            else
            {
                length = 0;
                while (length < maxLength && data[byteOffset + 2 + length] != 0)
                {
                    length++;
                }
            }

            return Encoding.ASCII.GetString(data, byteOffset + 2, length).TrimEnd('\0');
        }

        /// <summary>写 S7 String：头字节写最大字符数与实际字符数，内容取 ASCII 前 maxLength 个字符，不足补 0。</summary>
        public static void WriteString(byte[] data, int byteOffset, string? value, int maxLength)
        {
            if (maxLength <= 0)
            {
                return;
            }

            byte[] bytes = Encoding.ASCII.GetBytes(value ?? "");
            int length = Math.Min(bytes.Length, maxLength);
            data[byteOffset] = (byte)maxLength;
            data[byteOffset + 1] = (byte)length;
            Array.Copy(bytes, 0, data, byteOffset + 2, length);
        }
    }
}
