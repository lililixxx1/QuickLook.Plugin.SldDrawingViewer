using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>
    /// 最小只读 CFB(复合文档二进制格式,即通常说的 OLE 文件)读取器。
    /// SolidWorks 旧版保存的 .slddrw 用它做外层容器,预览图、属性、图纸名都以流的形式放在里面。
    /// 这里只实现读流需要的部分:文件头、DIFAT/FAT、目录项、MiniFAT 与 mini stream。
    /// </summary>
    internal sealed class CompoundFile : IDisposable
    {
        private const uint MaxRegularSector = 0xFFFFFFFA; // 不小于它的扇区号都是链尾/保留标记
        private const long MaxChainBytes = 256L * 1024 * 1024;
        private const long MaxStreamBytes = 256L * 1024 * 1024;

        private static readonly byte[] Signature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

        private sealed class Entry
        {
            public string Name;
            public byte Type;          // 1=storage 2=stream 5=根
            public uint LeftSibling;   // 目录项偏移 68
            public uint RightSibling;  // 目录项偏移 72
            public uint Child;         // 目录项偏移 76:storage 的第一个子项
            public uint StartSector;   // 目录项偏移 116:stream 的起始扇区(根条目这里是 mini stream 的起点)
            public long Size;
            public int Parent = -1;
            public string Path;
        }

        private byte[] _data;   // Dispose 后置空,好让整份文件字节尽早被回收
        private readonly int _sectorSize;
        private readonly int _miniSectorSize;
        private readonly long _miniCutoff;
        private readonly uint[] _fat;
        private readonly uint[] _miniFat;
        private readonly byte[] _miniStream;
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly Dictionary<string, int> _streams = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public static bool LooksLikeCompoundFile(byte[] data)
        {
            if (data == null || data.Length < Signature.Length)
                return false;
            for (int i = 0; i < Signature.Length; i++)
            {
                if (data[i] != Signature[i])
                    return false;
            }
            return true;
        }

        public CompoundFile(byte[] data)
        {
            _data = data ?? throw new ArgumentNullException(nameof(data));
            if (data.Length < 512 || !LooksLikeCompoundFile(data))
                throw new FormatException("不是复合文档");

            int major = ReadU16(26);
            int sectorShift = ReadU16(30);
            int miniSectorShift = ReadU16(32);
            if ((major != 3 && major != 4) || sectorShift < 6 || sectorShift > 12 || miniSectorShift > 16)
                throw new FormatException("不支持的复合文档版本");

            _sectorSize = 1 << sectorShift;
            _miniSectorSize = 1 << miniSectorShift;
            _miniCutoff = ReadU32(56);
            if (_miniCutoff == 0 || _miniCutoff > 65536)
                _miniCutoff = 4096;

            _fat = ReadFat(ReadU32(44), ReadU32(68));
            if (_fat.Length == 0)
                throw new FormatException("复合文档没有 FAT");

            byte[] directory = ReadChain(ReadU32(48), MaxChainBytes);
            if (directory.Length == 0)
                throw new FormatException("复合文档没有目录");
            ParseDirectory(directory, major);

            uint firstMiniFat = ReadU32(60);
            byte[] miniFatBytes = IsRegularSector(firstMiniFat) ? ReadChain(firstMiniFat, MaxChainBytes) : new byte[0];
            _miniFat = new uint[miniFatBytes.Length / 4];
            Buffer.BlockCopy(miniFatBytes, 0, _miniFat, 0, _miniFat.Length * 4);

            uint rootStart = 0;
            bool hasRoot = false;
            foreach (Entry e in _entries)
            {
                if (e.Type == 5)
                {
                    rootStart = e.StartSector;
                    hasRoot = true;
                    break;
                }
            }
            _miniStream = hasRoot && IsRegularSector(rootStart) ? ReadChain(rootStart, MaxChainBytes) : new byte[0];

            BuildTree();
        }

        /// <summary>全部流的路径,形如 "Contents/Definition"。</summary>
        public IEnumerable<string> StreamNames => _streams.Keys;

        public bool TryGetStream(string path, out byte[] data)
        {
            data = null;
            if (!_streams.TryGetValue(path, out int index))
                return false;

            Entry e = _entries[index];
            if (e.Size < 0 || e.Size > MaxStreamBytes)
                throw new InvalidDataException("流大小异常: " + e.Path);
            if (e.Size == 0)
            {
                data = new byte[0];
                return true;
            }

            byte[] raw = e.Size < _miniCutoff
                ? ReadMiniChain(e.StartSector, e.Size)
                : ReadChain(e.StartSector, e.Size);
            if (raw.Length < e.Size)
                throw new InvalidDataException("流数据不完整: " + e.Path);

            data = new byte[e.Size];
            Buffer.BlockCopy(raw, 0, data, 0, (int)e.Size);
            return true;
        }

        private uint[] ReadFat(uint numFatSectors, uint firstDifatSector)
        {
            if (numFatSectors > 65536)
                throw new FormatException("FAT 扇区数异常");

            var fatSectors = new List<uint>();
            const int difatCount = 109;
            for (int i = 0; i < difatCount && fatSectors.Count < numFatSectors; i++)
            {
                uint s = ReadU32(76 + 4 * i);
                if (!IsRegularSector(s))
                    break;
                fatSectors.Add(s);
            }

            // 文件头放不下的 FAT 地址在 DIFAT 扇区链里,每扇区末尾 4 字节是下一扇区号
            int perSector = _sectorSize / 4 - 1;
            uint next = firstDifatSector;
            int guard = 0;
            while (IsRegularSector(next) && fatSectors.Count < numFatSectors && guard++ < 65536)
            {
                int off = SectorOffset(next);
                if (off < 0)
                    break;
                for (int i = 0; i < perSector && fatSectors.Count < numFatSectors; i++)
                {
                    uint s = ReadU32(off + 4 * i);
                    if (!IsRegularSector(s))
                        break;
                    fatSectors.Add(s);
                }
                next = ReadU32(off + 4 * perSector);
            }

            var fat = new uint[fatSectors.Count * (_sectorSize / 4)];
            for (int i = 0; i < fatSectors.Count; i++)
            {
                int off = SectorOffset(fatSectors[i]);
                if (off < 0)
                    throw new FormatException("FAT 扇区越界");
                Buffer.BlockCopy(_data, off, fat, i * _sectorSize, _sectorSize);
            }
            return fat;
        }

        private bool IsRegularSector(uint sector)
        {
            return sector < MaxRegularSector && (long)(sector + 1) * _sectorSize <= _data.Length;
        }

        private int SectorOffset(uint sector)
        {
            long offset = ((long)sector + 1) * _sectorSize;
            if (offset > _data.Length - _sectorSize)
                return -1;
            return (int)offset;
        }

        /// <summary>沿 FAT 读出一个完整扇区链,最多 limit 字节。</summary>
        private byte[] ReadChain(uint start, long limit)
        {
            long total = 0;
            uint s = start;
            int steps = 0;
            while (IsRegularSector(s) && total < limit && steps++ <= _fat.Length)
            {
                total += _sectorSize;
                s = _fat[s];
            }
            if (total == 0)
                return new byte[0];

            var result = new byte[Math.Min(total, limit)];
            long copied = 0;
            s = start;
            steps = 0;
            while (IsRegularSector(s) && copied < result.Length && steps++ <= _fat.Length)
            {
                int off = SectorOffset(s);
                if (off < 0)
                    break;
                long take = Math.Min(_sectorSize, result.Length - copied);
                Buffer.BlockCopy(_data, off, result, (int)copied, (int)take);
                copied += take;
                s = _fat[s];
            }
            return result;
        }

        /// <summary>沿 MiniFAT 从 mini stream 里读出小流;链断了就返回已读到的前缀。</summary>
        private byte[] ReadMiniChain(uint start, long size)
        {
            int needed = 0;
            uint s = start;
            int steps = 0;
            while (s < _miniFat.Length && (long)s * _miniSectorSize < _miniStream.Length
                   && needed * _miniSectorSize < size && steps++ <= _miniFat.Length)
            {
                needed++;
                s = _miniFat[s];
            }

            var result = new byte[needed * _miniSectorSize];
            s = start;
            for (int i = 0; i < needed; i++)
            {
                Buffer.BlockCopy(_miniStream, (int)(s * _miniSectorSize), result, i * _miniSectorSize, _miniSectorSize);
                s = _miniFat[s];
            }
            return result;
        }

        private void ParseDirectory(byte[] directory, int major)
        {
            for (int off = 0; off + 128 <= directory.Length; off += 128)
            {
                byte type = directory[off + 66];
                int nameBytes = BitConverter.ToUInt16(directory, off + 64);
                if (type == 0 || type > 5 || nameBytes < 2 || nameBytes > 64 || nameBytes % 2 != 0)
                    continue;

                long size = major == 3
                    ? BitConverter.ToUInt32(directory, off + 120)
                    : BitConverter.ToInt64(directory, off + 120);

                _entries.Add(new Entry
                {
                    Name = Encoding.Unicode.GetString(directory, off, nameBytes - 2),
                    Type = type,
                    LeftSibling = BitConverter.ToUInt32(directory, off + 68),
                    RightSibling = BitConverter.ToUInt32(directory, off + 72),
                    Child = BitConverter.ToUInt32(directory, off + 76),
                    StartSector = BitConverter.ToUInt32(directory, off + 116),
                    Size = size,
                });
            }
        }

        private bool IsDirectoryId(uint id)
        {
            return id < MaxRegularSector && id < _entries.Count;
        }

        /// <summary>登记父子关系并算出每条流的完整路径。</summary>
        private void BuildTree()
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry storage = _entries[i];
                if (storage.Type != 1 && storage.Type != 5)
                    continue;

                // 目录项只记"第一个子项"和左右兄弟,父存储区要反过来登记
                var stack = new Stack<uint>();
                var seen = new HashSet<uint>();
                if (IsDirectoryId(storage.Child))
                    stack.Push(storage.Child);
                while (stack.Count > 0)
                {
                    uint id = stack.Pop();
                    if (!IsDirectoryId(id) || !seen.Add(id))
                        continue;
                    Entry child = _entries[(int)id];
                    child.Parent = i;
                    if (IsDirectoryId(child.LeftSibling))
                        stack.Push(child.LeftSibling);
                    if (IsDirectoryId(child.RightSibling))
                        stack.Push(child.RightSibling);
                }
            }

            // 先给根和顶层条目定路径,再逐轮向下推;storage 和 stream 都要算,否则嵌套存储区下的流找不到父路径
            for (int round = 0; round <= _entries.Count; round++)
            {
                bool pending = false;
                for (int i = 0; i < _entries.Count; i++)
                {
                    Entry e = _entries[i];
                    if (e.Path != null)
                        continue;

                    if (e.Type == 5)
                    {
                        e.Path = string.Empty;
                    }
                    else if (e.Parent < 0)
                    {
                        // 找不到父存储区的条目按顶层处理
                        e.Path = e.Name;
                    }
                    else
                    {
                        string parentPath = _entries[e.Parent].Path;
                        if (parentPath == null)
                        {
                            pending = true;
                            continue;
                        }
                        e.Path = parentPath.Length == 0 ? e.Name : parentPath + "/" + e.Name;
                    }

                    if (e.Type == 2 && !_streams.ContainsKey(e.Path))
                        _streams[e.Path] = i;
                }
                if (!pending)
                    break;
            }
        }

        private ushort ReadU16(int offset)
        {
            return BitConverter.ToUInt16(_data, offset);
        }

        private uint ReadU32(int offset)
        {
            return (uint)ReadU16(offset) | ((uint)ReadU16(offset + 2) << 16);
        }

        public void Dispose()
        {
            _data = null;
        }
    }
}
