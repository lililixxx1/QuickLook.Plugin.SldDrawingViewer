using System;
using System.Collections.Generic;
using System.Text;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>
    /// SolidWorks 新式容器(.sldprt/.sldasm/.slddrw 共用),按文件头与旧式 OLE 容器区分。
    ///
    /// 文件是一串独立的压缩块,每块头部形似 ZIP 本地头:
    ///   +0   标记    6B   14 00 06 00 08 00
    ///   +6   类型    u32
    ///   +10  CRC32   u32  解压后数据的校验和
    ///   +14  压缩长  u32  raw DEFLATE 长度
    ///   +18  原长    u32
    ///   +22  名长    u16 / +24  扩展长 u16
    ///   +26  成员名[nameLen](每个字节高低半字节互换)+ 扩展[extraLen] + DEFLATE[压缩长]
    ///
    /// 文件里还夹着一种"索引格":头部布局相同、名字也相同,但长度字段是假的,解压不出合法数据。
    /// 所以同一成员名会扫出多个候选,只有"解压长度相符且 CRC 正确"的那个才是真数据。
    /// </summary>
    internal sealed class BlockContainer : SwContainer
    {
        private const int MaxMemberBytes = 64 * 1024 * 1024;
        private const int MaxNameBytes = 1024;

        private sealed class Candidate
        {
            public int Offset;
            public int CompressedSize;
            public int UncompressedSize;
            public int PayloadOffset;
            public uint Crc;
        }

        private byte[] _data;
        private readonly Dictionary<string, List<Candidate>> _members = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);

        public override string Kind => "新式块容器";

        public override IEnumerable<string> MemberNames => _members.Keys;

        public BlockContainer(byte[] data)
        {
            _data = data ?? throw new ArgumentNullException(nameof(data));
            Scan();
        }

        private void Scan()
        {
            byte[] d = _data;
            int len = d.Length;
            var nameBuf = new byte[MaxNameBytes];
            var strictUtf8 = new UTF8Encoding(false, true);
            int pos = 0;
            while (true)
            {
                pos = Array.IndexOf(d, (byte)0x14, pos);
                if (pos < 0 || pos + 26 > len)
                    break;

                int i = pos;
                pos++;
                if (d[i + 1] != 0 || d[i + 2] != 6 || d[i + 3] != 0 || d[i + 4] != 8 || d[i + 5] != 0)
                    continue;

                uint crc = ReadU32(d, i + 10);
                int compressed = (int)ReadU32(d, i + 14);
                int uncompressed = (int)ReadU32(d, i + 18);
                int nameLen = d[i + 22] | (d[i + 23] << 8);
                int extraLen = d[i + 24] | (d[i + 25] << 8);
                if (nameLen <= 0 || nameLen > MaxNameBytes || compressed <= 0 || uncompressed <= 0
                    || compressed > MaxMemberBytes || uncompressed > MaxMemberBytes)
                    continue;

                long payload = (long)i + 26 + nameLen + extraLen;
                if (payload + compressed > len)
                    continue;

                string name = DecodeName(d, i + 26, nameLen, nameBuf, strictUtf8);
                if (name == null)
                    continue;

                if (!_members.TryGetValue(name, out List<Candidate> list))
                {
                    list = new List<Candidate>();
                    _members.Add(name, list);
                }
                list.Add(new Candidate
                {
                    Offset = i,
                    CompressedSize = compressed,
                    UncompressedSize = uncompressed,
                    PayloadOffset = (int)payload,
                    Crc = crc,
                });
            }
        }

        private static string DecodeName(byte[] d, int start, int len, byte[] buf, UTF8Encoding strictUtf8)
        {
            for (int k = 0; k < len; k++)
                buf[k] = (byte)((d[start + k] >> 4) | (d[start + k] << 4));

            string name;
            try
            {
                name = strictUtf8.GetString(buf, 0, len);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }

            foreach (char ch in name)
            {
                if (ch < 0x20 || ch == 0x7F)
                    return null;
            }
            return name;
        }

        protected override bool TryGetRaw(string name, out byte[] data)
        {
            data = null;
            if (_data == null || !_members.TryGetValue(name, out List<Candidate> list))
                return false;

            foreach (Candidate c in list)
            {
                // 索引格的名字是真的、数据是假的:解压可能返回半截,也可能直接抛异常。
                // 每个候选单独兜住,坏一个不能连累排在后面的真块
                byte[] buffer;
                try
                {
                    buffer = Inflate.Raw(_data, c.PayloadOffset, c.CompressedSize, c.UncompressedSize);
                }
                catch (Exception)
                {
                    buffer = null;
                }
                if (buffer != null && Crc32.Compute(buffer) == c.Crc)
                {
                    data = buffer;
                    return true;
                }
            }
            return false;
        }

        public override void Dispose()
        {
            _data = null;
        }

        private static uint ReadU32(byte[] d, int offset)
        {
            return (uint)(d[offset] | (d[offset + 1] << 8) | (d[offset + 2] << 16) | (d[offset + 3] << 24));
        }
    }

    /// <summary>标准 CRC-32(多项式 0xEDB88320),用于校验新式容器成员。</summary>
    internal static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        public static uint Compute(byte[] data)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < data.Length; i++)
                crc = Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFF;
        }

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }
    }
}
