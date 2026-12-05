using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using QuickLook.Common.Helpers;
using QuickLook.Common.Plugin;
using QuickLook.Common.Plugin.MoreMenu;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>QuickLook 插件入口:接管 SOLIDWORKS 工程图(.slddrw)。</summary>
    public sealed partial class Plugin : IViewer, IMoreMenu
    {
        private const string Extension = ".slddrw";
        private static readonly char[] NameSeparators = { '\\', '/' };

        private ContextObject _context;
        private DrawingDocument _document;
        private DrawingViewerControl _viewer;
        private string _currentPath;

        /// <summary>只按扩展名认文件,所以优先级不必争高低;比官方插件(0)高一点,将来有别的插件也认这个扩展名时专门的查看器先来。</summary>
        public int Priority => 10;

        public IEnumerable<IMenuItem> MenuItems => GetMenuItems();

        public void Init()
        {
        }

        public bool CanHandle(string path)
        {
            if (string.IsNullOrEmpty(path) || Directory.Exists(path))
                return false;
            if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                return false;

            // "~$" 开头的是 SOLIDWORKS 打开图纸期间留下的锁定文件,里面没有图纸,交给默认的文件信息面板。
            // 这里不用 Path.GetFileName:路径里混进非法字符时它会抛异常,而这一步只想回答"要不要接"。
            int nameStart = path.LastIndexOfAny(NameSeparators) + 1;
            return string.Compare(path, nameStart, "~$", 0, 2, StringComparison.Ordinal) != 0;
        }

        public void Prepare(string path, ContextObject context)
        {
            _context = context;

            // 解析在这里同步做完(实测最大的样本不到 50 ms):窗口该开多大取决于图片尺寸,View 之前就得知道。
            // Load 自己不抛异常,真抛了(只可能是插件的缺陷)也转成一条能在面板里显示的错误,别让 QuickLook 弹"预览失败"
            DrawingDocument document;
            try
            {
                document = DrawingDocument.Load(path);
            }
            catch (Exception ex)
            {
                ProcessHelper.WriteLog(nameof(Plugin) + " failed to load " + path + ": " + ex);
                document = new DrawingDocument { FilePath = path, Error = DrawingError.ParseFailed, ErrorDetail = ex.Message };
            }

            _document = document;
            _viewer = new DrawingViewerControl(document, path, context);
            context.SetPreferredSizeFit(_viewer.PreferredSize, 0.8);
        }

        public void View(string path, ContextObject context)
        {
            _currentPath = path;
            context.ViewerContent = _viewer;
            context.Title = _document.GetTitle(Path.GetFileName(path));
            context.IsBusy = false;
        }

        public void Cleanup()
        {
            if (_viewer != null)
            {
                _viewer.Dispose();
                _viewer = null;
            }
            if (_document != null)
            {
                _document.Dispose();
                _document = null;
            }
            _currentPath = null;
            _context = null;
        }
    }
}
