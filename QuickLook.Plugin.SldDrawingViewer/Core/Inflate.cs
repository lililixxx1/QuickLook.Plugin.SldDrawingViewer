using System;
using System.IO;
using System.IO.Compression;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>DEFLATE 解压与 SolidWorks __ZLB 包装的解包。</summary>
    internal static class Inflate
    {
        private const int MaxResultBytes = 64 * 1024 * 1024;

        private static readonly byte[] ZlbMagic =
        {
            0x23, 0x1D, 0xD5, 0x71, 0xDA, 0x81, 0x48, 0xA2,
            0xA8, 0x58, 0x98, 0xB2, 0x1B, 0x89, 0xEF, 0x99,
        };

        /// <summary>
        /// 解压一段不带 zlib 头尾的 raw DEFLATE,要求产出正好 expectedSize 字节。
        /// 文件内容不可信,所以长度以调用方给的 expectedSize 为准,不多解一个字节;
        /// 数据损坏时 .NET 的 DeflateStream 会抛 InvalidDataException,这里统一转成 null。
        /// </summary>
        public static byte[] Raw(byte[] data, int offset, int length, int expectedSize)
        {
            if (expectedSize < 0 || expectedSize > MaxResultBytes || offset < 0 || length <= 0 || offset + length > data.Length)
                return null;

            var buffer = new byte[expectedSize];
            try
            {
                using (var input = new MemoryStream(data, offset, length, false))
                using (var ds = new DeflateStream(input, CompressionMode.Decompress))
                {
                    int read = 0;
                    while (read < buffer.Length)
                    {
                        int n = ds.Read(buffer, read, buffer.Length - read);
                        if (n <= 0)
                            break;
                        read += n;
                    }
                    return read == buffer.Length ? buffer : null;
                }
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        /// <summary>
        /// 解开旧式容器里的 __ZLB 流:16 字节魔数 + u32 解压大小 + u32 zlib 成员大小 + zlib 流 + 8 字节尾。
        /// 输入不带这个包装时返回 null。
        /// </summary>
        public static byte[] Zlb(byte[] data)
        {
            if (data == null || data.Length < 28)
                return null;
            for (int i = 0; i < ZlbMagic.Length; i++)
            {
                if (data[i] != ZlbMagic[i])
                    return null;
            }

            int size = BitConverter.ToInt32(data, 16);
            int member = BitConverter.ToInt32(data, 20);
            if (member < 2 || 24 + member > data.Length)
                return null;

            // 跳过 zlib 的 2 字节头,尾部 4 字节 adler32 不校验
            return Raw(data, 26, member - 2, size);
        }
    }
}
