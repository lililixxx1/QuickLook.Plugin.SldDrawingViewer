using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using QuickLook.Common.Commands;
using QuickLook.Common.Controls;
using QuickLook.Common.Helpers;
using QuickLook.Common.Plugin.MoreMenu;

namespace QuickLook.Plugin.SldDrawingViewer
{
    public sealed partial class Plugin
    {
        /// <summary>预览窗右上角"更多"菜单里的项。QuickLook 在 View 之后取这个列表,那时文件已经解析完了。</summary>
        private IEnumerable<IMenuItem> GetMenuItems()
        {
            bool hasImage = _document != null && _document.Preview != null;

            yield return new MoreMenuItem
            {
                Icon = FontSymbols.Copy,
                Header = Strings.Get("SV_CopyImage", "Copy image"),
                Command = new RelayCommand(CopyImage, () => hasImage),
            };

            yield return new MoreMenuItem
            {
                Icon = FontSymbols.Save,
                Header = Strings.Get("SV_ExportPng", "Save as PNG…"),
                Command = new RelayCommand(ExportPng, () => hasImage),
            };
        }

        /// <summary>把图纸以位图形式放进剪贴板。剪贴板被别的进程占着是常事,稍等重试几次。</summary>
        private void CopyImage()
        {
            BitmapSource image = _viewer != null ? _viewer.GetImage() : null;
            if (image == null)
                return;

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetImage(image);
                    return;
                }
                catch (ExternalException)
                {
                    Thread.Sleep(80);
                }
                catch (Exception ex)
                {
                    ProcessHelper.WriteLog(nameof(Plugin) + " could not copy the image: " + ex.Message);
                    return;
                }
            }
            ProcessHelper.WriteLog(nameof(Plugin) + " could not copy the image: the clipboard stayed busy.");
        }

        private void ExportPng()
        {
            BitmapSource image = _viewer != null ? _viewer.GetImage() : null;
            if (image == null)
                return;

            string name = _currentPath != null ? Path.GetFileNameWithoutExtension(_currentPath) : "Drawing";
            var dialog = new SaveFileDialog
            {
                Filter = Strings.Get("SV_PngFilter", "PNG image") + "|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                FileName = name + ".png",
            };
            if (dialog.ShowDialog() != true)
                return;

            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var stream = new FileStream(dialog.FileName, FileMode.Create, FileAccess.Write))
                    encoder.Save(stream);
            }
            catch (Exception ex)
            {
                ProcessHelper.WriteLog(nameof(Plugin) + " could not save " + dialog.FileName + ": " + ex);

                // 预览窗不抢焦点,消息框得指明归属窗口,否则可能压在预览窗后面
                Window owner = _context != null ? _context.Source as Window : null;
                string message = Strings.Get("SV_ExportFailed", "The image could not be saved:") + "\n" + ex.Message;
                if (owner != null)
                    MessageBox.Show(owner, message, "QuickLook", MessageBoxButton.OK, MessageBoxImage.Warning);
                else
                    MessageBox.Show(message, "QuickLook", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
