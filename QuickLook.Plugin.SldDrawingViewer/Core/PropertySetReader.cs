using System;
using System.Collections.Generic;
using System.Text;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>
    /// 解析 OLE 属性集流。旧式容器里,摘要信息(\x05SummaryInformation)和
    /// SolidWorks 自己的信息(ISolidWorksInformation)都是这种格式。
    /// </summary>
    internal static class PropertySetReader
    {
        private const int TypeMask = 0x0FFF;

        /// <summary>读出全部节里的属性,键是属性 ID;同一 ID 出现在多节时取先出现的。无法解析时返回空表。</summary>
        public static Dictionary<int, object> Read(byte[] data)
        {
            var result = new Dictionary<int, object>();
            try
            {
                ReadInto(data, result);
            }
            catch (Exception)
            {
                // 文件内容不可信,任何位置都可能截断;读到多少算多少
            }
            return result;
        }

        private static void ReadInto(byte[] data, Dictionary<int, object> result)
        {
            if (data == null || data.Length < 28 || ReadU16(data, 0) != 0xFFFE)
                return;

            int sectionCount = ReadI32(data, 24);
            if (sectionCount <= 0 || sectionCount > 1024)
                return;

            for (int s = 0; s < sectionCount; s++)
            {
                int entry = 28 + s * 20;
                if (entry + 20 > data.Length)
                    break;

                int section = ReadI32(data, entry + 16);
                if (section <= 0 || section + 8 > data.Length)
                    continue;

                int size = ReadI32(data, section);
                int count = ReadI32(data, section + 4);
                if (size < 8 || section + size > data.Length || count < 0 || count > 65536)
                    continue;

                for (int i = 0; i < count; i++)
                {
                    int p = section + 8 + i * 8;
                    if (p + 8 > section + size)
                        break;

                    int id = ReadI32(data, p);
                    int valueOffset = ReadI32(data, p + 4);
                    if (id == 0 || result.ContainsKey(id))
                        continue; // ID 0 是属性名字典,用不上

                    object value;
                    try
                    {
                        value = ReadValue(data, section, section + size, valueOffset);
                    }
                    catch (Exception)
                    {
                        value = null; // 单个属性值坏掉不影响其余属性
                    }
                    if (value != null)
                        result[id] = value;
                }
            }
        }

        private static object ReadValue(byte[] data, int sectionStart, int sectionEnd, int valueOffset)
        {
            int p = sectionStart + valueOffset;
            if (valueOffset < 0 || p < sectionStart || p + 4 > sectionEnd)
                return null;

            int rawType = ReadU16(data, p);
            if ((rawType & ~TypeMask) != 0)
                return null; // 带向量/数组/引用标志的类型不是标量,按标量读会把元素个数当成值
            int type = rawType & TypeMask;
            p += 4; // 类型 u16 + 填充 u16

            switch (type)
            {
                case 2:  // VT_I2
                    return p + 2 <= sectionEnd ? (short)ReadU16(data, p) : (object)null;
                case 3:  // VT_I4
                    return p + 4 <= sectionEnd ? ReadI32(data, p) : (object)null;
                case 4:  // VT_R4
                    return p + 4 <= sectionEnd ? BitConverter.ToSingle(data, p) : (object)null;
                case 5:  // VT_R8
                    return p + 8 <= sectionEnd ? BitConverter.ToDouble(data, p) : (object)null;
                case 7:  // VT_DATE
                    return p + 8 <= sectionEnd ? DateTime.FromOADate(BitConverter.ToDouble(data, p)) : (object)null;
                case 11: // VT_BOOL
                    return p + 2 <= sectionEnd ? ReadU16(data, p) != 0 : (object)null;
                case 64: // VT_FILETIME
                    if (p + 8 > sectionEnd)
                        return null;
                    long fileTime = BitConverter.ToInt64(data, p);
                    return fileTime > 0 ? DateTime.FromFileTimeUtc(fileTime) : (object)null;
                case 8:  // VT_BSTR
                    return ReadLengthPrefixed(data, p, sectionEnd, Encoding.Unicode);
                case 30: // VT_LPSTR,按代码页存的窄字符串
                    return ReadLengthPrefixedAnsi(data, p, sectionEnd);
                case 31: // VT_LPWSTR
                    return ReadLengthPrefixed(data, p, sectionEnd, Encoding.Unicode);
                default:
                    // 向量、剪贴板格式等用不到的类型
                    return null;
            }
        }

        private static string ReadLengthPrefixed(byte[] data, int p, int end, Encoding encoding)
        {
            if (p + 4 > end)
                return null;
            int bytes = ReadI32(data, p);
            p += 4;
            if (bytes < 0 || bytes % 2 != 0 || p + bytes > end)
                return null;
            return encoding.GetString(data, p, bytes).TrimEnd('\0');
        }

        private static string ReadLengthPrefixedAnsi(byte[] data, int p, int end)
        {
            if (p + 4 > end)
                return null;
            int bytes = ReadI32(data, p);
            p += 4;
            if (bytes < 0 || p + bytes > end)
                return null;

            // SolidWorks 实测存的是 UTF-8;更老的文件可能是 GBK
            try
            {
                return new UTF8Encoding(false, true).GetString(data, p, bytes).TrimEnd('\0');
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(936).GetString(data, p, bytes).TrimEnd('\0');
            }
        }

        private static ushort ReadU16(byte[] d, int offset)
        {
            return (ushort)(d[offset] | (d[offset + 1] << 8));
        }

        private static int ReadI32(byte[] d, int offset)
        {
            return d[offset] | (d[offset + 1] << 8) | (d[offset + 2] << 16) | (d[offset + 3] << 24);
        }
    }
}
