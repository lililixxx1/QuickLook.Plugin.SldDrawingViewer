using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickLook.Common.Helpers;
using QuickLook.Plugin.SldDrawingViewer;

// 声明目标框架之后,WPF 才会启用"逐显示器 DPI"支持(QuickLook.exe.config 里显式开了同一个开关),
// 冒烟程序才能走到窗口跨屏后 DPI 变化、位图重建的那条路径。
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

// UI 冒烟测试:把查看器控件放进一个真实的 WPF 窗口,按脚本操作、断言、截图,不经过 QuickLook。
//   uismoke.exe <输出目录> <工程图> [更多工程图...]
// 每个样本开一次窗口;截图和 report.txt(PASS/FAIL 清单)都写进输出目录;有任何失败时退出码非 0。
// 窗口会一闪而过,不抢焦点(ShowActivated = false)。
namespace UiSmoke
{
    internal static class Program
    {
        private static readonly List<string> Report = new List<string>();
        private static int _failures;
        private static int _checks;

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                Console.WriteLine("usage: uismoke.exe <output folder> [drawing ...]");
                return 2;
            }

            string outDir = Path.GetFullPath(args[0]);
            Directory.CreateDirectory(outDir);

            // 冒烟测试只看行为,不去动用户的 QuickLook 设置
            DrawingViewerControl.SettingsEnabled = false;

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

            try
            {
                var scale = DisplayDeviceHelper.GetCurrentScaleFactor();
                Log("display scale factor (QuickLook helper): " + scale.Horizontal + " x " + scale.Vertical);
                Log("translation sample: SV_Paper = '" + Strings.Get("SV_Paper", "Paper size") + "'  ui culture = " + CultureInfo.CurrentUICulture.Name);

                for (int i = 1; i < args.Length; i++)
                    RunSample(args[i], outDir, i == 1);

                RunErrorCases(outDir);
            }
            catch (Exception ex)
            {
                Check(false, "unexpected exception: " + ex);
            }

            Log("");
            Log("UI SMOKE " + (_failures == 0 ? "PASS" : "FAIL") + " checks=" + _checks + " failures=" + _failures + " samples=" + Math.Max(0, args.Length - 1));
            File.WriteAllLines(Path.Combine(outDir, "report.txt"), Report.ToArray(), new UTF8Encoding(false));
            foreach (string line in Report)
                Console.WriteLine(line);
            app.Shutdown();
            return _failures == 0 ? 0 : 1;
        }

        private static void RunSample(string path, string outDir, bool isFirst)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            Log("");
            Log("== " + name + " (" + (new FileInfo(path).Length / 1024) + " KB)");

            using (DrawingDocument doc = DrawingDocument.Load(path))
            {
                Log("   kind=" + doc.Metadata.ContainerKind + " paper=" + doc.Metadata.PaperDescription
                    + " scale=" + doc.Metadata.SheetScale + " source=" + doc.PreviewSource + " error=" + doc.Error);
                if (doc.Preview == null)
                {
                    Check(doc.Error != DrawingError.None, name + ": no preview but no error either");
                    return;
                }

                var control = new DrawingViewerControl(doc, path, null);
                try
                {
                    Window window = OpenWindow(control, name, 1100, 760);
                    try
                    {
                        Size preferred = control.PreferredSize;
                        Log("   preferred size " + preferred + "  control dpi " + control.Dpi.PixelsPerInchX
                            + "  bitmap dpi " + control.BitmapDpiX);

                        Check(control.IsFitMode, name + ": starts in fit mode");
                        CheckFits(control, name + ": fits the window on open");
                        Check(Math.Abs(control.BitmapDpiX - control.Dpi.PixelsPerInchX) < 0.01,
                            name + ": bitmap DPI follows the monitor (" + control.BitmapDpiX + " vs " + control.Dpi.PixelsPerInchX + ")");
                        Capture(control, Path.Combine(outDir, name + "_1_fit.png"));

                        // 放大后,锚点下面的图像内容应当原地不动。布局按设备像素取整,允许亚像素级的偏差。
                        // 倍数取得足够大,保证竖版、横版的图在两个方向上都超出视口(比视口窄的方向会居中,锚点必然移动)
                        const double tolerance = 0.5;
                        Point anchor = new Point(control.ViewportWidth / 2, control.ViewportHeight / 2);
                        Point before = control.ViewportToImage(anchor);
                        control.ZoomAround(anchor, 3.2, DrawingViewerControl.ZoomMode.Manual);
                        Point after = control.ViewportToImage(anchor);
                        Check((after - before).Length < tolerance, name + ": centred zoom keeps the point under the cursor fixed (" + before + " -> " + after + ")");
                        Check(Math.Abs(control.Zoom - 3.2) < 1e-9, name + ": zoom factor is 3.2, got " + control.Zoom);
                        Check(control.HorizontalOffset > 0 && control.VerticalOffset > 0, name + ": the image is scrollable at 3.2x");

                        // 再放大一些,锚点偏离中心,锚点同样不该动
                        anchor = new Point(control.ViewportWidth * 0.62, control.ViewportHeight * 0.38);
                        before = control.ViewportToImage(anchor);
                        control.ZoomAround(anchor, 4.5, DrawingViewerControl.ZoomMode.Manual);
                        after = control.ViewportToImage(anchor);
                        Check((after - before).Length < tolerance, name + ": off-centre zoom keeps the point under the cursor fixed (" + before + " -> " + after + ")");
                        Pump(window);
                        Capture(control, Path.Combine(outDir, name + "_2_zoom.png"));

                        // 缩得比视口还小:图回到正中,没有滚动偏移
                        control.ZoomAround(anchor, 0.1, DrawingViewerControl.ZoomMode.Manual);
                        Check(control.HorizontalOffset == 0 && control.VerticalOffset == 0, name + ": a tiny image sits at the centre without scroll offset");
                        Check(control.RenderedImageSize.Width <= control.ViewportWidth && control.RenderedImageSize.Height <= control.ViewportHeight,
                            name + ": a tiny image is smaller than the viewport");

                        control.ZoomToActual();
                        Check(Math.Abs(control.Zoom - 1) < 1e-9 && control.IsActualMode, name + ": actual size is 100% (got " + control.Zoom + ")");
                        Check(Math.Abs(control.RenderedImageSize.Width - control.CurrentSource.Width) < 0.01, name + ": at 100% the image is shown at its own size");
                        // The exported image is always 96 DPI, whatever the monitor scale is
                        Check(Math.Abs(control.GetImage().DpiX - 96) < 0.01 && control.GetImage().PixelWidth == control.CurrentSource.PixelWidth
                              && control.GetImage().PixelHeight == control.CurrentSource.PixelHeight, name + ": the image for copy / export is 96 DPI and has the same pixels");
                        // "Export as PNG" is PngBitmapEncoder over this bitmap; the file dialog itself is not driven here
                        string roundTrip = PngRoundTrip(control.GetImage());
                        Check(roundTrip == null, name + ": the image encodes to PNG and decodes back intact" + (roundTrip != null ? " (" + roundTrip + ")" : ""));

                        // 反色只影响显示;复制、导出用的图保持原色
                        control.SetInverted(true);
                        byte[] plain = Pixel(control.GetImage(), 4, 3);
                        byte[] shown = Pixel(control.CurrentSource, 4, 3);
                        Check(plain[0] + shown[0] == 255 && plain[1] + shown[1] == 255 && plain[2] + shown[2] == 255,
                            name + ": inverted display is the negative of the image (" + plain[0] + "," + plain[1] + "," + plain[2] + " vs " + shown[0] + "," + shown[1] + "," + shown[2] + ")");
                        control.ZoomToFit();
                        Pump(window);
                        Capture(control, Path.Combine(outDir, name + "_3_inverted.png"));
                        control.SetInverted(false);

                        // 属性面板挤窄了图纸区,适应模式要跟着重算
                        control.SetPropertiesVisible(true, false);
                        Pump(window);
                        Check(control.PropertiesVisible, name + ": properties panel opens");
                        Check(control.IsFitMode && Fits(control), name + ": still fits with the properties panel open");
                        Capture(control, Path.Combine(outDir, name + "_4_properties.png"));
                        control.SetPropertiesVisible(false, false);
                        Pump(window);

                        // 窗口变小:适应模式跟着走
                        window.Width = 720;
                        window.Height = 520;
                        Pump(window);
                        Check(control.IsFitMode && Fits(control), name + ": follows the window after resizing (" + control.RenderedImageSize + " in " + control.ViewportWidth + "x" + control.ViewportHeight + ")");

                        control.ApplyTheme(true);
                        Capture(control, Path.Combine(outDir, name + "_5_dark_small.png"));
                        control.ApplyTheme(false);

                        // 首个样本再挪到右边的屏幕上:缩放比例不同的屏会触发 DPI 变化,位图要按新 DPI 重建
                        if (isFirst)
                        {
                            double dpiBefore = control.Dpi.PixelsPerInchX;
                            control.ZoomToFit();
                            window.WindowStartupLocation = WindowStartupLocation.Manual;
                            window.Left = 2100;   // 右边那块屏在本机从 x = 2048(DIP)开始
                            window.Top = 200;
                            Pump(window);
                            double dpiAfter = control.Dpi.PixelsPerInchX;
                            Log("   moved right: window at " + window.Left + "," + window.Top + " = " + window.PointToScreen(new Point(0, 0))
                                + " px, virtual screen " + SystemParameters.VirtualScreenWidth
                                + "x" + SystemParameters.VirtualScreenHeight + "  dpi " + dpiBefore + " -> " + dpiAfter + ", bitmap dpi " + control.BitmapDpiX);
                            if (Math.Abs(dpiAfter - dpiBefore) > 0.01)
                            {
                                Check(Math.Abs(control.BitmapDpiX - dpiAfter) < 0.01, name + ": bitmap is rebuilt for the new monitor's DPI (" + control.BitmapDpiX + " vs " + dpiAfter + ")");
                                Check(control.IsFitMode && Fits(control), name + ": fits after the DPI change");
                                Capture(control, Path.Combine(outDir, name + "_6_other_monitor.png"));
                            }
                            else
                            {
                                Log("   note: DPI did not change (single monitor or same scaling), cross-monitor path not exercised");
                            }
                        }
                    }
                    finally
                    {
                        window.Close();
                    }

                    // 真实宿主(QuickLook)是按控件的 PreferredSize 开窗的,窗口尺寸和图正好一样大。
                    // 照这个尺寸再开一次:这是"开窗即 1:1"最容易被像素取整弄坏的情形。
                    Window sized = OpenWindow(control, name, 1100, 760);
                    try
                    {
                        ResizeClient(sized, control, control.PreferredSize);
                        RunHostSizedWindow(control, sized, name, outDir);
                    }
                    finally
                    {
                        sized.Close();
                    }
                }
                finally
                {
                    control.Dispose();
                }
            }
        }

        private static void RunHostSizedWindow(DrawingViewerControl control, Window window, string name, string outDir)
        {
            Log("   window at the preferred size: control " + control.ActualWidth + "x" + control.ActualHeight
                + ", viewport " + control.ViewportWidth + "x" + control.ViewportHeight
                + ", image " + control.CurrentSource.Width + "x" + control.CurrentSource.Height + " DIP");

            Check(control.IsFitMode && Math.Abs(control.Zoom - 1) < 1e-9,
                name + ": window at its preferred size shows the drawing at exactly 100% (got " + control.Zoom + ")");
            Check(control.RenderedImageSize.Width <= control.ViewportWidth + 0.01 && control.RenderedImageSize.Height <= control.ViewportHeight + 0.01,
                name + ": nothing to scroll at the preferred size");
            Check(control.FitButtonChecked && !control.ActualButtonChecked, name + ": the Fit button is the selected one on open");
            Capture(control, Path.Combine(outDir, name + "_7_host_sized.png"));

            // 滚轮:一格 1.2 倍。真实宿主里曾经因为漏除 120,一格直接冲到上限
            control.SimulateWheel(120);
            Check(Math.Abs(control.Zoom - 1.2) < 1e-9 && !control.IsFitMode, name + ": one wheel notch up goes to 120% (got " + control.Zoom + ")");
            control.SimulateWheel(-120);
            Check(Math.Abs(control.Zoom - 1) < 1e-9, name + ": one wheel notch down comes back to 100% (got " + control.Zoom + ")");

            for (int i = 0; i < 3; i++)
                control.SimulateWheel(-120);
            double small = control.Zoom;
            Check(Math.Abs(small - 1 / 1.728) < 1e-9, name + ": three notches down shrink to " + Math.Round(small * 100) + "% (got " + small + ")");
            control.SimulateWheel(120);
            control.SimulateWheel(120);
            Check(control.Zoom < 1, name + ": still below 100% after two notches up (" + control.Zoom + ")");
            control.SimulateWheel(120);
            Check(Math.Abs(control.Zoom - 1) < 1e-9, name + ": scrolling back up stops at 100% before going further (got " + control.Zoom
                + ", mode " + (control.IsFitMode ? "fit" : control.IsActualMode ? "actual" : "manual") + ")");

            // 自动化客户端(UI Automation 的 TogglePattern)只切换按钮的选中状态,不发 Click
            string fitText = Strings.Get("SV_Fit", "Fit");
            string invertText = Strings.Get("SV_Invert", "Invert");
            string propertiesText = Strings.Get("SV_Properties", "Properties");

            Check(control.SimulateToggle("1:1"), name + ": the 1:1 button exists");
            Check(control.IsActualMode && Math.Abs(control.Zoom - 1) < 1e-9 && control.ActualButtonChecked && !control.FitButtonChecked,
                name + ": toggling 1:1 selects actual size");
            control.SimulateToggle("1:1");
            Check(control.IsActualMode && control.ActualButtonChecked, name + ": toggling the selected 1:1 again keeps actual size");

            Check(control.SimulateToggle(fitText), name + ": the Fit button exists ('" + fitText + "')");
            Check(control.IsFitMode && control.FitButtonChecked && !control.ActualButtonChecked, name + ": toggling Fit selects fit mode");
            control.SimulateToggle(fitText);
            Check(control.IsFitMode && control.FitButtonChecked, name + ": toggling the selected Fit again keeps fit mode");

            Check(control.SimulateToggle(invertText), name + ": the Invert button exists ('" + invertText + "')");
            Check(control.Inverted, name + ": toggling Invert inverts the image");
            control.SimulateToggle(invertText);
            Check(!control.Inverted, name + ": toggling Invert again restores the colours");

            Check(control.SimulateToggle(propertiesText), name + ": the Properties button exists ('" + propertiesText + "')");
            Check(control.PropertiesVisible && control.IsFitMode && Fits(control), name + ": toggling Properties opens the panel and the drawing still fits");
            control.SimulateToggle(propertiesText);
            Check(!control.PropertiesVisible && control.IsFitMode, name + ": toggling Properties again closes the panel");

            // 放大并切到深色:两个滚动条都该是细的、深色的
            control.ZoomToFit();
            control.ApplyTheme(true);
            control.ZoomAround(new Point(control.ViewportWidth / 2, control.ViewportHeight / 2), 3.2, DrawingViewerControl.ZoomMode.Manual);
            Pump(window);
            Check(control.RenderedImageSize.Width > control.ViewportWidth && control.RenderedImageSize.Height > control.ViewportHeight,
                name + ": zoomed in far enough for both scrollbars");
            // 系统主题样式给滚动条设了 17 的最小宽度;不压掉它,这里设的 10 就不生效。
            // 10 DIP 在 125% 缩放下是 12.5 像素,布局会取整,允许半个 DIP 的出入
            Check(Math.Abs(control.StageWidth - control.ViewportWidth - 10) <= 0.5 && Math.Abs(control.StageHeight - control.ViewportHeight - 10) <= 0.5,
                name + ": both scrollbars are 10 DIP thick (viewport " + control.ViewportWidth + "x" + control.ViewportHeight
                + " in stage " + control.StageWidth + "x" + control.StageHeight + ")");
            Capture(control, Path.Combine(outDir, name + "_8_dark_scrollbars.png"));
            control.ApplyTheme(false);

            // 回到 1:1:图放得下,滚动条必须收起来。ScrollViewer 的 Auto 滚动条在这种情况下会"闩"在弹出状态
            control.ZoomToActual();
            Pump(window);
            Check(Math.Abs(control.Zoom - 1) < 1e-9 && control.HorizontalOffset == 0 && control.VerticalOffset == 0
                  && control.ViewportWidth >= control.StageWidth - 0.01 && control.ViewportHeight >= control.StageHeight - 0.01,
                name + ": scrollbars collapse again once the drawing fits (viewport " + control.ViewportWidth + "x" + control.ViewportHeight
                + ", stage " + control.StageWidth + "x" + control.StageHeight + ")");
            control.ZoomToFit();
            Pump(window);
        }

        /// <summary>把窗口的内容区调成指定大小:窗口的 Width / Height 是含边框和标题栏的外框尺寸。</summary>
        private static void ResizeClient(Window window, FrameworkElement content, Size clientSize)
        {
            window.Width = clientSize.Width + (window.ActualWidth - content.ActualWidth);
            window.Height = clientSize.Height + (window.ActualHeight - content.ActualHeight);
            Pump(window);
        }

        private static void RunErrorCases(string outDir)
        {
            Log("");
            Log("== files that cannot be previewed");

            string broken = Path.Combine(outDir, "broken.slddrw");
            File.WriteAllText(broken, "this is not a drawing");
            RunErrorCase(broken, DrawingError.NotDrawing, outDir);

            RunErrorCase(Path.Combine(outDir, "missing.slddrw"), DrawingError.NotFound, outDir);
        }

        private static void RunErrorCase(string path, DrawingError expected, string outDir)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            using (DrawingDocument doc = DrawingDocument.Load(path))
            {
                if (!Check(doc.Error == expected, name + ": reports " + expected + " (got " + doc.Error + " " + doc.ErrorDetail + ")"))
                    return;

                var control = new DrawingViewerControl(doc, path, null);
                try
                {
                    Window window = OpenWindow(control, name, 560, 300);
                    try
                    {
                        Pump(window);
                        Capture(control, Path.Combine(outDir, "error_" + name + ".png"));
                        Check(control.PreferredSize.Width > 0, name + ": error panel has a preferred size");
                    }
                    finally
                    {
                        window.Close();
                    }
                }
                finally
                {
                    control.Dispose();
                }
            }
        }

        // ---------------------------------------------------------------- helpers

        private static Window OpenWindow(FrameworkElement content, string title, double width, double height)
        {
            var window = new Window
            {
                Content = content,
                Title = "QuickLook.Plugin.SldDrawingViewer - UI smoke: " + title,
                Width = width,
                Height = height,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                ShowActivated = false,
            };
            window.Show();
            Pump(window);
            window.UpdateLayout();
            Pump(window);
            return window;
        }

        /// <summary>把排队里的输入、数据绑定、渲染和空闲回调都跑完。</summary>
        private static void Pump(Window window)
        {
            for (int i = 0; i < 3; i++)
            {
                var frame = new DispatcherFrame();
                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
        }

        private static bool Fits(DrawingViewerControl c)
        {
            Size shown = c.RenderedImageSize;
            bool inside = shown.Width <= c.ViewportWidth + 0.6 && shown.Height <= c.ViewportHeight + 0.6;
            bool fills = Math.Abs(shown.Width / c.ViewportWidth - 1) < 0.02 || Math.Abs(shown.Height / c.ViewportHeight - 1) < 0.02;
            return inside && fills;
        }

        private static void CheckFits(DrawingViewerControl c, string label)
        {
            Check(Fits(c), label + " (" + c.RenderedImageSize + " in " + c.ViewportWidth + "x" + c.ViewportHeight + ")");
            Check(c.HorizontalOffset == 0 && c.VerticalOffset == 0, label + ": no scroll offset");
        }

        /// <summary>按控件所在屏幕的 DPI 把控件渲染成位图并存盘,1:1 对应屏幕像素。</summary>
        private static void Capture(FrameworkElement element, string path)
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(element);
            int width = (int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX);
            int height = (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY);
            var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(element);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path))
                encoder.Save(stream);
        }

        private static byte[] Pixel(BitmapSource bitmap, int x, int y)
        {
            var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr32, null, 0);
            var buffer = new byte[4];
            converted.CopyPixels(new Int32Rect(x, y, 1, 1), buffer, 4, 0);
            return buffer;
        }

        /// <summary>按插件"导出为 PNG"的同一套写法编码再解码,核对尺寸、DPI 和每一个像素。</summary>
        private static string PngRoundTrip(BitmapSource image)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            var png = new MemoryStream();
            encoder.Save(png);

            png.Position = 0;
            BitmapSource back = new PngBitmapDecoder(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            if (back.PixelWidth != image.PixelWidth || back.PixelHeight != image.PixelHeight)
                return "size changed: " + image.PixelWidth + "x" + image.PixelHeight + " -> " + back.PixelWidth + "x" + back.PixelHeight;
            // PNG stores whole pixels per metre (96 DPI = 3779 or 3780), so the value comes back a hair off
            if (Math.Abs(back.DpiX - 96) > 0.05)
                return "DPI changed: " + back.DpiX;

            var left = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            var right = new FormatConvertedBitmap(back, PixelFormats.Bgra32, null, 0);
            int stride = back.PixelWidth * 4;
            var a = new byte[stride * back.PixelHeight];
            var b = new byte[a.Length];
            left.CopyPixels(a, stride, 0);
            right.CopyPixels(b, stride, 0);
            int differing = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    differing++;
            }
            if (differing == 0)
                return null;
            int first = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) { first = i - i % 4; break; }
            }
            return differing + " of " + a.Length + " bytes differ; formats " + image.Format + " -> " + back.Format
                + "; first pixel " + a[first] + "," + a[first + 1] + "," + a[first + 2] + "," + a[first + 3]
                + " vs " + b[first] + "," + b[first + 1] + "," + b[first + 2] + "," + b[first + 3];
        }

        private static void Log(string line)
        {
            Report.Add(line);
        }

        private static bool Check(bool condition, string label)
        {
            _checks++;
            if (condition)
            {
                Report.Add("   PASS " + label);
                return true;
            }
            _failures++;
            Report.Add("   FAIL " + label);
            return false;
        }
    }
}
