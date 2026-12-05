using System;
using System.Collections.Generic;
using System.IO;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>
    /// SolidWorks 文件外层容器的只读访问:按成员名取出字节。
    /// SolidWorks 有两代容器,成员名(Preview、PreviewPNG、docProps/app.xml …)却是同一套,
    /// 所以这里用统一接口把两代容器挡在后面,上层代码不必关心文件是哪一代保存的。
    /// </summary>
    internal abstract class SwContainer : IDisposable
    {
        /// <summary>超过这个大小的文件不解析:工程图远用不到,主要是防止误读巨型文件把内存吃光。</summary>
        public const long MaxFileBytes = 512L * 1024 * 1024;

        /// <summary>容器种类名,仅用于诊断和显示。</summary>
        public abstract string Kind { get; }

        /// <summary>容器里全部成员的名字(新式容器只统计头部结构合法的候选,可能有重名)。</summary>
        public abstract IEnumerable<string> MemberNames { get; }

        /// <summary>取原始成员字节,不做 __ZLB 解包。</summary>
        protected abstract bool TryGetRaw(string name, out byte[] data);

        /// <summary>
        /// 取成员并自动解开 __ZLB 包装。旧式容器里压缩成员带 "__ZLB" 后缀,这里按原名也能取到。
        /// </summary>
        public bool TryGetMember(string name, out byte[] data)
        {
            byte[] raw;
            if (!TryGetRaw(name, out raw) && !TryGetRaw(name + "__ZLB", out raw))
            {
                data = null;
                return false;
            }

            data = Inflate.Zlb(raw) ?? raw;
            return true;
        }

        public static bool HasMember(SwContainer c, string name)
        {
            byte[] _;
            return c != null && c.TryGetMember(name, out _);
        }

        /// <summary>按文件头挑容器:OLE 签名是旧式,其余按新式块容器扫描。</summary>
        public static SwContainer Open(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                throw new FileNotFoundException("文件不存在", path);
            if (info.Length > MaxFileBytes)
                throw new InvalidDataException("文件超过 512MB,不做解析");

            // SolidWorks 打开着文件时也要能读,所以放宽共享模式
            byte[] data;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                data = new byte[fs.Length];
                int read = 0;
                while (read < data.Length)
                {
                    int n = fs.Read(data, read, data.Length - read);
                    if (n <= 0)
                        break;
                    read += n;
                }
                if (read != data.Length)
                    throw new IOException("文件读取不完整");
            }

            return CompoundFile.LooksLikeCompoundFile(data)
                ? (SwContainer)new CompoundFileContainer(data)
                : new BlockContainer(data);
        }

        public abstract void Dispose();
    }
}
