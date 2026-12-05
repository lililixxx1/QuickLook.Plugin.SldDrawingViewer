using System;
using System.Collections.Generic;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>旧式容器:OLE 复合文档,成员是流,压缩成员带 __ZLB 后缀(解包由基类负责)。</summary>
    internal sealed class CompoundFileContainer : SwContainer
    {
        private CompoundFile _file;

        public override string Kind => "旧式 OLE 容器";

        public override IEnumerable<string> MemberNames => _file.StreamNames;

        public CompoundFileContainer(byte[] data)
        {
            _file = new CompoundFile(data);
        }

        protected override bool TryGetRaw(string name, out byte[] data)
        {
            data = null;
            return _file != null && _file.TryGetStream(name, out data);
        }

        public override void Dispose()
        {
            _file?.Dispose();
            _file = null;
        }
    }
}
