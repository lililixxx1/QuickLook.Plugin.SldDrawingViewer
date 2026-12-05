using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using QuickLook.Plugin.SldDrawingViewer;

// 离线自测:不经过 QuickLook,直接驱动插件的解析核心。
//   selftest.exe --synthetic                      跑合成用例(不依赖任何样本)
//   selftest.exe <目录|文件>... [--csv 输出] [--save-png 目录]
//                                                 扫描样本,每个文件输出一行制表符分隔的结果
// 环境变量 QLSLD_SAMPLE 指向一个真实样本时,额外对它做截断测试。
internal static class SelfTest
{
    private const string K = "0,0,0";
    private const string R = "255,0,0";
    private const string G = "0,255,0";
    private const string B = "0,0,255";
    private const string W = "255,255,255";

    private static int _failures;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string csv = null;
        string savePng = null;
        bool synthetic = false;
        var inputs = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--csv" && i + 1 < args.Length)
                csv = args[++i];
            else if (args[i] == "--save-png" && i + 1 < args.Length)
                savePng = args[++i];
            else if (args[i] == "--synthetic")
                synthetic = true;
            else
                inputs.Add(args[i]);
        }

        if (synthetic)
            RunSyntheticCases();

        var files = new List<string>();
        foreach (string input in inputs)
        {
            if (Directory.Exists(input))
            {
                foreach (string f in Directory.GetFiles(input, "*.slddrw", SearchOption.AllDirectories))
                {
                    // Windows 的通配符会把 *.slddrwx 之类也捞进来,这里按扩展名再筛一次
                    if (string.Equals(Path.GetExtension(f), ".slddrw", StringComparison.OrdinalIgnoreCase))
                        files.Add(f);
                }
            }
            else if (File.Exists(input))
            {
                files.Add(input);
            }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);

        if (files.Count > 0)
        {
            var lines = new List<string> { Header };
            int index = 0;
            int withPreview = 0;
            foreach (string file in files)
            {
                index++;
                try
                {
                    using (DrawingDocument doc = DrawingDocument.Load(file))
                    {
                        lines.Add(Describe(file, doc));
                        if (doc.Preview != null)
                            withPreview++;
                        if (savePng != null && doc.Preview != null)
                            SavePng(savePng, index, file, doc);
                    }
                }
                catch (Exception ex)
                {
                    _failures++;
                    lines.Add(file + "\tCRASH\t" + OneLine(ex.ToString()));
                    Console.WriteLine("CRASH: #" + index + " " + OneLine(ex.GetType().Name + ": " + ex.Message));
                }
            }

            if (csv != null)
                File.WriteAllLines(csv, lines, new UTF8Encoding(false));

            Console.WriteLine("samples=" + files.Count + " withPreview=" + withPreview
                              + " withoutPreview=" + (files.Count - withPreview) + " crashes=" + _failures);
        }

        Console.WriteLine(synthetic ? "SYNTHETIC " + (_failures == 0 ? "PASS" : "FAIL") + " failures=" + _failures : "done");
        return _failures == 0 ? 0 : 1;
    }

    private const string Header =
        "path\tkind\tsource\twidth\theight\tcropX\tcropY\tcropW\tcropH\tsha256\tpaper\tscale\tsheets\tactiveSheet\tsheetNames\tsavedBy\tmodifiedUtc\terror";

    private static string Describe(string file, DrawingDocument doc)
    {
        var c = new string[18];
        c[0] = file;
        c[1] = doc.Metadata != null ? doc.Metadata.ContainerKind : "";
        c[2] = doc.PreviewSource ?? "";
        if (doc.Preview != null)
        {
            c[3] = doc.Preview.Width.ToString(CultureInfo.InvariantCulture);
            c[4] = doc.Preview.Height.ToString(CultureInfo.InvariantCulture);
            c[5] = doc.CropRect.X.ToString(CultureInfo.InvariantCulture);
            c[6] = doc.CropRect.Y.ToString(CultureInfo.InvariantCulture);
            c[7] = doc.CropRect.Width.ToString(CultureInfo.InvariantCulture);
            c[8] = doc.CropRect.Height.ToString(CultureInfo.InvariantCulture);
            c[9] = Sha256Hex(doc.Preview.Rgb24);
        }
        if (doc.Metadata != null)
        {
            DrawingMetadata m = doc.Metadata;
            c[10] = m.PaperDescription ?? "";
            c[11] = m.SheetScale ?? "";
            c[12] = m.SheetCount.HasValue ? m.SheetCount.Value.ToString(CultureInfo.InvariantCulture) : "";
            c[13] = m.ActiveSheetIndex.ToString(CultureInfo.InvariantCulture);
            c[14] = string.Join("|", m.SheetNames.ToArray());
            c[15] = m.SavedBy ?? "";
            c[16] = m.ModifiedUtc.HasValue ? m.ModifiedUtc.Value.ToString("s", CultureInfo.InvariantCulture) : "";
        }
        c[17] = ErrorText(doc);
        return string.Join("\t", c);
    }

    private static string ErrorText(DrawingDocument doc)
    {
        switch (doc.Error)
        {
            case DrawingError.NotDrawing:
                return "not-drawing";
            case DrawingError.NoPreview:
                return "no-preview";
            case DrawingError.NotFound:
                return "not-found";
            case DrawingError.AccessDenied:
                return "access-denied";
            default:
                return doc.Error == DrawingError.None ? "" : doc.Error.ToString().ToLowerInvariant() + ": " + OneLine(doc.ErrorDetail ?? "");
        }
    }

    private static string OneLine(string s)
    {
        return s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
    }

    private static string Sha256Hex(byte[] data)
    {
        using (SHA256 sha = SHA256.Create())
        {
            var sb = new StringBuilder(64);
            foreach (byte b in sha.ComputeHash(data))
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    private static void SavePng(string directory, int index, string file, DrawingDocument doc)
    {
        Directory.CreateDirectory(directory);
        string safe = Path.GetFileNameWithoutExtension(file);
        foreach (char invalid in Path.GetInvalidFileNameChars())
            safe = safe.Replace(invalid.ToString(), "_");
        if (safe.Length > 40)
            safe = safe.Substring(0, 40);
        string prefix = Path.Combine(directory, index.ToString("0000", CultureInfo.InvariantCulture) + "_" + safe);

        BitmapSource full = doc.Preview.ToBitmapSource();
        SaveBitmap(full, prefix + "_full.png");
        if (doc.CropRect.Width > 0 && doc.CropRect.Height > 0
            && (doc.CropRect.Width != doc.Preview.Width || doc.CropRect.Height != doc.Preview.Height))
            SaveBitmap(new CroppedBitmap(full, doc.CropRect), prefix + "_crop.png");
    }

    private static void SaveBitmap(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(path))
            encoder.Save(stream);
    }

    // ---------------------------------------------------------------- 合成用例

    private static string Row(params string[] pixels)
    {
        return string.Join(" ", pixels);
    }

    private static bool Check(bool condition, string name)
    {
        if (!condition)
        {
            _failures++;
            Console.WriteLine("FAIL: " + name);
        }
        return condition;
    }

    private static void ExpectRgb(DecodedImage image, string name, params string[] rows)
    {
        if (!Check(image != null, name + ": image decoded"))
            return;
        if (!Check(image.Height == rows.Length, name + ": row count " + image.Height + " expected " + rows.Length))
            return;
        for (int y = 0; y < rows.Length; y++)
        {
            string[] expected = rows[y].Split(' ');
            if (!Check(image.Width == expected.Length, name + ": row " + y + " width " + image.Width + " expected " + expected.Length))
                return;
            for (int x = 0; x < expected.Length; x++)
            {
                int i = (y * image.Width + x) * 3;
                string actual = image.Rgb24[i] + "," + image.Rgb24[i + 1] + "," + image.Rgb24[i + 2];
                if (!Check(actual == expected[x], name + ": pixel " + x + "," + y + " got " + actual + " expected " + expected[x]))
                    return;
            }
        }
    }

    /// <summary>拼一个带完整 BITMAPINFOHEADER 的 DIB。prefix 为 true 时在前面加 SolidWorks 用的 4 字节长度前缀;
    /// declaredColours 用来故意写一个和调色板不符的 biClrUsed。</summary>
    private static byte[] BuildDib(int width, int height, int bpp, uint compression, byte[] palette, byte[] pixels, bool prefix,
        uint? declaredColours = null)
    {
        var body = new MemoryStream();
        using (var w = new BinaryWriter(body, Encoding.UTF8, true))
        {
            if (prefix)
                w.Write((uint)(40 + palette.Length + pixels.Length));
            w.Write(40);
            w.Write(width);
            w.Write(height);
            w.Write((ushort)1);
            w.Write((ushort)bpp);
            w.Write(compression);
            w.Write(compression == 0 ? 0u : (uint)pixels.Length);
            w.Write(0);
            w.Write(0);
            w.Write(declaredColours ?? (bpp <= 8 ? (uint)(palette.Length / 4) : 0u));
            w.Write(0);
            w.Write(palette);
            w.Write(pixels);
        }
        return body.ToArray();
    }

    private static void RunSyntheticCases()
    {
        // 调色板(BGRA):0 黑、1 红、2 绿、3 蓝、4 白
        byte[] pal = { 0, 0, 0, 0, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 0, 255, 255, 255, 0 };
        byte[] pixels8 = { 1, 1, 2, 0, 0, 2, 2, 1, 1, 2, 0, 0 };

        // 未压缩 8 位,4x3:存储序自下而上,每行已是 4 字节对齐
        ExpectRgb(DibDecoder.Decode(BuildDib(4, 3, 8, 0, pal, pixels8, false)), "rgb8 bottom-up",
            Row(R, G, K, K),
            Row(K, G, G, R),
            Row(R, R, G, K));

        // 同样的数据,自上而下存储
        ExpectRgb(DibDecoder.Decode(BuildDib(4, -3, 8, 0, pal, pixels8, false)), "rgb8 top-down",
            Row(R, R, G, K),
            Row(K, G, G, R),
            Row(R, G, K, K));

        // 带 4 字节长度前缀,这是 SolidWorks 的写法
        ExpectRgb(DibDecoder.Decode(BuildDib(4, -3, 8, 0, pal, pixels8, true)), "rgb8 length-prefixed",
            Row(R, R, G, K),
            Row(K, G, G, R),
            Row(R, G, K, K));

        // 24 位,2x2:每行 6 字节补齐到 8,像素按 BGR 存
        ExpectRgb(DibDecoder.Decode(BuildDib(2, 2, 24, 0, new byte[0], new byte[] { 1, 2, 3, 4, 5, 6, 0, 0, 7, 8, 9, 10, 11, 12, 0, 0 }, false)), "rgb24",
            Row("9,8,7", "12,11,10"),
            Row("3,2,1", "6,5,4"));

        // 32 位自上而下,BGRA
        ExpectRgb(DibDecoder.Decode(BuildDib(2, -2, 32, 0, new byte[0], new byte[] { 1, 2, 3, 0, 4, 5, 6, 0, 7, 8, 9, 0, 10, 11, 12, 0 }, false)), "rgb32",
            Row("3,2,1", "6,5,4"),
            Row("9,8,7", "12,11,10"));

        // 4 位:每字节两个像素,高半字节在前。0x01 → 0,1;0x20 → 2,0
        ExpectRgb(DibDecoder.Decode(BuildDib(4, 1, 4, 0, pal, new byte[] { 0x01, 0x20, 0, 0 }, false)), "rgb4",
            Row(K, R, G, K));

        // 1 位:调色板 [白, 黑],0xB4 = 1011 0100,高位在前
        ExpectRgb(DibDecoder.Decode(BuildDib(8, 1, 1, 0, new byte[] { 255, 255, 255, 0, 0, 0, 0, 0 }, new byte[] { 0xB4, 0, 0, 0 }, false)), "rgb1",
            Row(K, W, K, K, W, K, W, W));

        // RLE8:编码段、行尾、绝对段(奇数长度要对齐)、增量、结束标记
        byte[] rle =
        {
            0x03, 0x01, 0x00, 0x00,              // 存储行 0:3 个 1
            0x00, 0x03, 0x02, 0x01, 0x02, 0x00,  // 存储行 1:绝对模式 [2,1,2] + 对齐字节
            0x00, 0x00,                         // 行尾
            0x00, 0x02, 0x01, 0x00,              // 增量:右移 1 列
            0x02, 0x02,                         // 存储行 2:从第 1 列起 2 个 2
            0x00, 0x00,
            0x00, 0x01,                         // 图像结束
        };
        ExpectRgb(DibDecoder.Decode(BuildDib(4, 3, 8, 1, pal, rle, false)), "rle8 modes",
            Row(K, G, G, K),
            Row(G, R, G, K),
            Row(R, R, R, K));

        // RLE8:重复段越过行宽、行数用满后还有数据,越界部分丢弃
        ExpectRgb(DibDecoder.Decode(BuildDib(4, 1, 8, 1, pal, new byte[] { 0x09, 0x02, 0x00, 0x00, 0x05, 0x01, 0x00, 0x00, 0x00, 0x01 }, false)), "rle8 overrun",
            Row(G, G, G, G));

        // RLE8:没有结束标记、数据被截断,已解出的部分照常保留
        ExpectRgb(DibDecoder.Decode(BuildDib(4, 2, 8, 1, pal, new byte[] { 0x02, 0x02, 0x00, 0x00, 0x01 }, false)), "rle8 truncated",
            Row(K, K, K, K),
            Row(G, G, K, K));

        RunPixelOpsCase();
        RunAutoCropCases();
        RunBadDibCases(pal);
        RunBlockContainerCase();
        RunMetadataCase();
        RunBadContainerCases();
    }

    private static string Prop(string name, string value)
    {
        return "<property name=\"" + name + "\" pid=\"1\"><vt:lpstr>" + value + "</vt:lpstr></property>";
    }

    /// <summary>
    /// 新式容器的属性 XML 按实测布局来:中文"激活的图纸宽高"是当前值,英文名那份是图纸格式里的陈旧值
    /// (A3 文件里宽度仍写 0.21、高度没有)。幅面必须取与标签自洽的那一对,否则 A3 会被报成 210×297。
    /// </summary>
    private static void RunMetadataCase()
    {
        const string formatData = "图纸1@8.000000@0.420000@0.297000@1.000000@1.000000@1.000000@c:\\mov\\2.a3.slddrt@12.000000@1.000000@@";
        const string viewList = "3:@@Default@0@C:\\work\\阀体.SLDASM@工程图视图1@图纸1@Default@0@C:\\work\\阀体.SLDASM@剖面视图 A-A@图纸1@Default@0@C:\\work\\手轮.SLDPRT@工程图视图3@图纸2@";
        // vt: 前缀的命名空间声明不能省,真实文件里就有,少了不是良构 XML
        const string root = "<Properties xmlns:vt=\"http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes\">";
        string a3 = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + root + "<propertySection name=\"UserDefinedProperties\">"
                   + Prop("SW-Sheet Format Size", "A3") + Prop("SW-Sheet Scale", "1.5:1")
                   + Prop("SW-Last Saved By", "Administrator") + Prop("SW-Total Sheets", "2")
                   + Prop("SW-Current Sheet", "1") + Prop("SW-All Sheet Names", "图纸1@图纸2@")
                   + Prop("激活的图纸宽度", "0.420000") + Prop("激活的图纸高度", "0.297000")
                   + Prop("Active sheet paper width", "0.210000")
                   + Prop("SW-All Sheet Format Data", formatData)
                   + Prop("SW-Config-Model-View-Sheet-List", viewList)
                   + "</propertySection></Properties>";
        string userDefined = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + root
                             + Prop("SW-Sheet Format Size", "用户定义") + Prop("激活的图纸宽度", "0.300000") + Prop("激活的图纸高度", "0.250000")
                             + Prop("SW-Sheet Format Size(Sheet Format Size)", "")
                             + "</Properties>";
        string ansi = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + root
                      + Prop("SW-Sheet Format Size", "a4-横向") + Prop("Active sheet paper width", "0.2159") + Prop("Active sheet Height", "0.2794")
                      + Prop("激活的图纸宽度", "0.297") + Prop("激活的图纸高度", "0.21")
                      + "</Properties>";

        Check(PaperNames.Identify(0.42, 0.297) == "A3", "paper identify A3");
        Check(PaperNames.Identify(0.297, 0.42) == "A3", "paper identify is orientation agnostic");
        Check(PaperNames.Identify(0.21, 0.297) == "A4", "paper identify A4");
        Check(PaperNames.Identify(0.2159, 0.2794) == "A", "paper identify ANSI A apart from A4");
        Check(PaperNames.Identify(0.30, 0.25) == null, "paper identify rejects unknown size");
        Check(PaperNames.Normalize("a4-横向") == "A4", "paper normalize strips orientation suffix");
        Check(PaperNames.Normalize("A4 (Landscape)") == "A4", "paper normalize bracket suffix");
        Check(PaperNames.Normalize("用户定义") == null, "paper normalize rejects user-defined label");
        Check(PaperNames.Normalize(null) == null, "paper normalize null");

        string temp = Path.Combine(Path.GetTempPath(), "QuickLook.Plugin.SldDrawingViewer.SelfTest");
        try
        {
            Directory.CreateDirectory(temp);
            var cases = new[]
            {
                new { Name = "meta_a3.slddrw", Xml = a3 },
                new { Name = "meta_user.slddrw", Xml = userDefined },
                new { Name = "meta_ansi.slddrw", Xml = ansi },
            };
            foreach (var c in cases)
            {
                var file = new List<byte>();
                file.AddRange(new byte[] { 0x90, 0xDB, 0xD5, 0x8A, 0x00, 0x00, 0x00, 0x04 });
                file.AddRange(BuildBlock("docProps/ISolidWorksInformation.xml", Encoding.UTF8.GetBytes(c.Xml), true)); // 索引格在前
                file.AddRange(BuildBlock("docProps/ISolidWorksInformation.xml", Encoding.UTF8.GetBytes(c.Xml), false));
                string path = Path.Combine(temp, c.Name);
                File.WriteAllBytes(path, file.ToArray());

                using (DrawingDocument doc = DrawingDocument.Load(path))
                {
                    DrawingMetadata m = doc.Metadata;
                    Check(m != null, c.Name + " has metadata");
                    if (m == null)
                        continue;
                    string tag = c.Name + " ";

                    // 没有预览成员:报"无预览"而不是崩溃,元数据照常可读
                    Check(doc.Preview == null && doc.Error == DrawingError.NoPreview, tag + "reports missing preview: " + doc.Error);

                    if (c.Name == "meta_a3.slddrw")
                    {
                        Check(m.PaperDescription == "A3 · 420×297 mm", tag + "paper is " + m.PaperDescription);
                        Check(m.SheetScale == "1.5:1", tag + "scale is " + m.SheetScale);
                        Check(m.SheetCount == 2 && m.SheetTotal == 2, tag + "sheet count " + m.SheetCount);
                        Check(string.Join("|", m.SheetNames.ToArray()) == "图纸1|图纸2", tag + "sheet names " + string.Join("|", m.SheetNames.ToArray()));
                        Check(m.SavedBy == "Administrator", tag + "saved by " + m.SavedBy);
                        Check(string.Join("|", m.ReferencedModels.ToArray()) == "阀体.SLDASM|手轮.SLDPRT", tag + "models " + string.Join("|", m.ReferencedModels.ToArray()));
                        Check(m.ViewCount == 3, tag + "view count " + m.ViewCount);
                    }
                    else if (c.Name == "meta_user.slddrw")
                    {
                        Check(m.PaperDescription == "300×250 mm", tag + "paper is " + m.PaperDescription);
                    }
                    else
                    {
                        // 标签说 A4、当前尺寸是 A4 横放、英文名陈旧值是美制 A:取与标签一致的那一对
                        Check(m.PaperDescription == "A4-横向 · 297×210 mm", tag + "paper is " + m.PaperDescription);
                    }
                }
            }
        }
        finally
        {
            try
            {
                Directory.Delete(temp, true);
            }
            catch (IOException)
            {
                // 临时文件被占用就留给系统清理
            }
        }
    }

    /// <summary>界面层用到的两种像素操作:按矩形裁剪(用于去掉预览图的空白边)和逐字节取反(反色显示)。</summary>
    private static void RunPixelOpsCase()
    {
        var src = new DecodedImage { Width = 3, Height = 2, Rgb24 = new byte[18] };
        for (int i = 0; i < src.Rgb24.Length; i++)
            src.Rgb24[i] = (byte)(i * 10 + 3);

        DecodedImage part = src.Crop(new Int32Rect(1, 0, 2, 2));
        Check(part.Width == 2 && part.Height == 2 && part.Rgb24.Length == 12, "crop size " + part.Width + "x" + part.Height);
        Check(part.Rgb24[0] == 33 && part.Rgb24[3] == 63 && part.Rgb24[6] == 123 && part.Rgb24[9] == 153, "crop picks the right pixels");
        Check(ReferenceEquals(src.Crop(new Int32Rect(0, 0, 3, 2)), src), "crop of the full image returns the image itself");
        Check(ReferenceEquals(src.Crop(new Int32Rect(5, 5, 2, 2)), src), "crop outside the image returns the image itself");
        Check(src.Crop(new Int32Rect(-4, -4, 6, 6)).Rgb24.Length == 12, "crop rectangle larger than the image is clamped");

        DecodedImage inverse = src.Inverted();
        Check(inverse.Rgb24[0] == 252 && inverse.Rgb24[17] == 82, "inverted pixel values");
        Check(inverse.Width == 3 && inverse.Height == 2 && src.Rgb24[0] == 3, "inverted copy leaves the original untouched");
        ExpectRgb(inverse.Inverted(), "double inversion restores the image",
            Row("3,13,23", "33,43,53", "63,73,83"),
            Row("93,103,113", "123,133,143", "153,163,173"));
    }

    private static void RunAutoCropCases()
    {
        // 6x5 白底,中间 2x2 红块,右下角一个孤立噪点
        var image = new DecodedImage { Width = 6, Height = 5, Rgb24 = new byte[6 * 5 * 3] };
        for (int i = 0; i < image.Rgb24.Length; i += 3)
        {
            image.Rgb24[i] = 255;
            image.Rgb24[i + 1] = 255;
            image.Rgb24[i + 2] = 255;
        }
        int[] red = { 1 * 6 + 2, 1 * 6 + 3, 2 * 6 + 2, 2 * 6 + 3 };
        foreach (int p in red)
        {
            image.Rgb24[p * 3] = 255;
            image.Rgb24[p * 3 + 1] = 0;
            image.Rgb24[p * 3 + 2] = 0;
        }
        image.Rgb24[(4 * 6 + 5) * 3] = 0;

        Int32Rect crop = AutoCrop.FindContentBounds(image, 1);
        Check(crop.X == 1 && crop.Y == 0 && crop.Width == 4 && crop.Height == 4, "autocrop ignores isolated speck: " + crop);
        Check(AutoCrop.FindContentBounds(image, 100) == new Int32Rect(0, 0, 6, 5), "autocrop margin clamps to image");
        Check(AutoCrop.FindContentBounds(image, 0) == new Int32Rect(2, 1, 2, 2), "autocrop zero margin");

        // 全空白图不裁
        for (int i = 0; i < image.Rgb24.Length; i++)
            image.Rgb24[i] = 255;
        Check(AutoCrop.FindContentBounds(image, 8) == new Int32Rect(0, 0, 6, 5), "autocrop blank image keeps full size");
    }

    private static void RunBadDibCases(byte[] pal)
    {
        // 坏输入要么以"格式错误"类异常退出,要么容忍着解出一张图;绝不能是空引用、越界这类实现缺陷
        ExpectRejected(new byte[0], "empty");
        ExpectRejected(new byte[] { 40, 0, 0, 0, 1, 0, 0, 0 }, "truncated header");
        ExpectRejected(new byte[64], "all zero");
        ExpectRejected(BuildDib(0x7FFFFFF0, 0x7FFFFFF0, 24, 0, new byte[0], new byte[64], false), "huge dimensions");
        ExpectRejected(BuildDib(8, 0, 24, 0, new byte[0], new byte[64], false), "zero height");
        ExpectRejected(BuildDib(8, 8, 24, 3, new byte[0], new byte[256], false), "bitfields unsupported");
        ExpectRejected(BuildDib(8, 8, 16, 0, new byte[0], new byte[256], false), "16bpp unsupported");
        ExpectRejected(BuildDib(8, 8, 4, 2, pal, new byte[64], false), "rle4 unsupported");
        ExpectRejected(BuildDib(100, 100, 8, 0, pal, new byte[10], false), "rgb data truncated");
        // 头里声明的颜色数是负数
        ExpectRejected(BuildDib(8, 8, 8, 0, pal, new byte[64], false, unchecked((uint)-1)), "bad colour count");
        // 调色板本身被截断:头里说有 256 色,数据却在调色板之前就结束了
        ExpectRejected(BuildDib(8, 8, 8, 0, new byte[0], new byte[0], false), "palette truncated");

        ExpectTolerated(BuildDib(100, 100, 8, 1, pal, new byte[] { 0x00, 0x03 }, false), "rle absolute truncated");
        ExpectTolerated(BuildDib(100, 100, 8, 1, pal, new byte[] { 0x00, 0x02, 0x7F }, false), "rle delta truncated");
        ExpectTolerated(BuildDib(100, 100, 8, 1, pal, new byte[] { 0xFF, 0x05 }, false), "rle run overflows row");
    }

    private static bool IsProgrammingError(Exception ex)
    {
        return ex is NullReferenceException || ex is IndexOutOfRangeException || ex is InvalidCastException
               || ex is OutOfMemoryException || ex is StackOverflowException || ex is ArgumentException;
    }

    private static void ExpectRejected(byte[] data, string name)
    {
        try
        {
            DibDecoder.Decode(data);
        }
        catch (Exception ex)
        {
            Check(!IsProgrammingError(ex), "bad DIB '" + name + "' rejected with " + ex.GetType().Name + ": " + ex.Message);
            return;
        }
        Check(false, "bad DIB '" + name + "' was accepted");
    }

    private static void ExpectTolerated(byte[] data, string name)
    {
        try
        {
            DecodedImage image = DibDecoder.Decode(data);
            Check(image != null && image.Width == 100 && image.Height == 100, "truncated DIB '" + name + "' still yields a full-size image");
        }
        catch (Exception ex)
        {
            Check(false, "truncated DIB '" + name + "' threw " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static byte[] DeflateRaw(byte[] data)
    {
        using (var output = new MemoryStream())
        {
            using (var ds = new DeflateStream(output, CompressionMode.Compress, true))
                ds.Write(data, 0, data.Length);
            return output.ToArray();
        }
    }

    /// <summary>按新式容器的块头布局拼一个成员。fakeIndexCell 为 true 时 CRC 是假的,模拟文件里的索引格;
    /// forcedCompressed 用来塞一段指定的"压缩流",好造出解压会抛异常的坏块。</summary>
    private static byte[] BuildBlock(string name, byte[] payload, bool fakeIndexCell, byte[] forcedCompressed = null)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        for (int i = 0; i < nameBytes.Length; i++)
            nameBytes[i] = (byte)((nameBytes[i] >> 4) | (nameBytes[i] << 4));

        byte[] compressed = forcedCompressed ?? DeflateRaw(payload);
        var block = new byte[26 + nameBytes.Length + compressed.Length];
        block[0] = 0x14;
        block[2] = 0x06;
        block[4] = 0x08;
        Array.Copy(BitConverter.GetBytes(fakeIndexCell ? 0xDEADBEEFu : Crc32.Compute(payload)), 0, block, 10, 4);
        Array.Copy(BitConverter.GetBytes(compressed.Length), 0, block, 14, 4);
        Array.Copy(BitConverter.GetBytes(payload.Length), 0, block, 18, 4);
        block[22] = (byte)nameBytes.Length;
        Array.Copy(nameBytes, 0, block, 26, nameBytes.Length);
        Array.Copy(compressed, 0, block, 26 + nameBytes.Length, compressed.Length);
        return block;
    }

    private static void RunBlockContainerCase()
    {
        byte[] preview = Encoding.UTF8.GetBytes("the real preview payload, padded so that it compresses properly.................");
        byte[] app = Encoding.UTF8.GetBytes("<Application>SOLIDWORKS</Application><AppVersion>34.0000</AppVersion>");
        byte[] nested = Encoding.UTF8.GetBytes("member under a storage with a non-ASCII name");
        byte[] tiny = { 1, 2, 3 };

        var file = new List<byte>();
        file.AddRange(new byte[] { 0x90, 0xDB, 0xD5, 0x8A, 0x00, 0x00, 0x00, 0x04, 0x11, 0x22, 0x33 });
        file.AddRange(BuildBlock("Preview", preview, true));   // 索引格:名字对,CRC 是假的
        file.AddRange(BuildBlock("Preview", preview, false));  // 真块
        file.AddRange(BuildBlock("docProps/app.xml", app, false));
        file.AddRange(BuildBlock("SectionBodies/工程图视图2", nested, false));
        // 冒充块头的噪声:标记对了,名字却不是合法 UTF-8
        file.AddRange(new byte[] { 0x14, 0x00, 0x06, 0x00, 0x08, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 0xFF, 0xFE, 0x41 });
        // 声称的解压长度大得离谱,应当在扫描阶段就被丢掉
        file.AddRange(new byte[] { 0x14, 0x00, 0x06, 0x00, 0x08, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0xF0, 0xFF, 0xFF, 0x7F, 1, 0, 0, 0, 0x41, 0x41 });
        file.AddRange(BuildBlock("PreviewPNG", tiny, true, new byte[] { 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }));   // 索引格:压缩流是保留块类型,解压会抛异常
        file.AddRange(BuildBlock("PreviewPNG", tiny, true, new byte[] { 0x00, 0x05, 0x00, 0x34, 0x12, 0x01, 0x02, 0x03 }));   // 索引格:存储块长度校验不过,同样抛异常
        file.AddRange(BuildBlock("PreviewPNG", tiny, false));
        file.AddRange(BuildBlock("Images/Sheet_0", tiny, true));   // 只有索引格,没有真块
        // 名字和头部都合法,压缩数据却是坏的(用随机负载,压不短,免得改尾部时波及块头)
        var incompressible = new byte[200];
        new Random(7).NextBytes(incompressible);
        byte[] brokenBlock = BuildBlock("Contents/Broken", incompressible, false);
        for (int i = brokenBlock.Length - 8; i < brokenBlock.Length; i++)
            brokenBlock[i] ^= 0xFF;
        file.AddRange(brokenBlock);
        file.AddRange(BuildBlock("Contents/ReservedBlockType", tiny, false, new byte[] { 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }));

        using (var container = new BlockContainer(file.ToArray()))
        {
            byte[] got;
            Check(container.TryGetMember("Preview", out got) && Encoding.UTF8.GetString(got) == Encoding.UTF8.GetString(preview), "block container picks the real block over the index cell");
            Check(container.TryGetMember("docProps/app.xml", out got) && Encoding.UTF8.GetString(got) == Encoding.UTF8.GetString(app), "block container reads member");
            Check(container.TryGetMember("SectionBodies/工程图视图2", out got) && Encoding.UTF8.GetString(got) == Encoding.UTF8.GetString(nested), "block container decodes non-ASCII member name");
            Check(container.TryGetMember("PreviewPNG", out got) && got.Length == 3 && got[0] == 1 && got[2] == 3, "block container reads tiny member");
            Check(!container.TryGetMember("Images/Sheet_0", out got), "block container rejects member that only has an index cell");
            Check(!container.TryGetMember("Contents/Broken", out got), "block container rejects member with corrupt payload");
            Check(!container.TryGetMember("Contents/ReservedBlockType", out got), "block container rejects member whose stream throws on inflate");
            Check(!container.TryGetMember("Contents/Definition", out got), "block container reports missing member");

            int members = 0;
            foreach (string name in container.MemberNames)
                members++;
            Check(members == 7, "block container member count " + members + " expected 7");
        }
    }

    private static void RunBadContainerCases()
    {
        var random = new Random(12345);
        var noise = new byte[4 * 1024 * 1024];
        random.NextBytes(noise);

        var stopwatch = Stopwatch.StartNew();
        using (var container = new BlockContainer(noise))
        {
            byte[] got;
            foreach (string name in container.MemberNames)
                container.TryGetMember(name, out got);
        }
        stopwatch.Stop();
        Console.WriteLine("random 4MB scan: " + stopwatch.ElapsedMilliseconds + " ms");
        Check(stopwatch.ElapsedMilliseconds < 5000, "random 4MB scan finishes quickly");

        // OLE 签名 + 垃圾
        var fakeOle = new byte[64 * 1024];
        random.NextBytes(fakeOle);
        Array.Copy(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }, fakeOle, 8);
        try
        {
            new CompoundFile(fakeOle).Dispose();
            Check(false, "fake OLE accepted");
        }
        catch (Exception ex)
        {
            Check(!IsProgrammingError(ex), "fake OLE rejected with " + ex.GetType().Name);
        }

        string temp = Path.Combine(Path.GetTempPath(), "QuickLook.Plugin.SldDrawingViewer.SelfTest");
        try
        {
            Directory.CreateDirectory(temp);
            var broken = new[]
            {
                new { Name = "empty.slddrw", Bytes = new byte[0], Error = DrawingError.NotDrawing },
                new { Name = "random.slddrw", Bytes = noise, Error = DrawingError.NotDrawing },
                // OLE 签名是真的、内容是垃圾:按"解析失败"报,提示里带原因
                new { Name = "fake_ole.slddrw", Bytes = fakeOle, Error = DrawingError.ParseFailed },
                new { Name = "text.slddrw", Bytes = Encoding.UTF8.GetBytes("hello, i am not a drawing"), Error = DrawingError.NotDrawing },
                new { Name = "header_only.slddrw", Bytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><Properties>"), Error = DrawingError.NotDrawing },
            };
            foreach (var b in broken)
            {
                string path = Path.Combine(temp, b.Name);
                File.WriteAllBytes(path, b.Bytes);
                using (DrawingDocument doc = DrawingDocument.Load(path))
                {
                    Check(doc.Error == b.Error, "broken file '" + b.Name + "' reports " + b.Error + ", got " + doc.Error + ": " + doc.ErrorDetail);
                    Check(doc.Preview == null, "broken file '" + b.Name + "' has no preview");
                    Check(doc.Metadata != null, "broken file '" + b.Name + "' still has a metadata object");
                }
            }

            using (DrawingDocument doc = DrawingDocument.Load(Path.Combine(temp, "does-not-exist.slddrw")))
                Check(doc.Error == DrawingError.NotFound, "missing file reports not-found: " + doc.Error);

            // 把一个真实样本砍掉尾部:不管砍到哪儿都不许崩
            string sample = Environment.GetEnvironmentVariable("QLSLD_SAMPLE");
            if (!string.IsNullOrEmpty(sample) && File.Exists(sample))
            {
                byte[] full = File.ReadAllBytes(sample);
                foreach (int keep in new[] { 64, 512, full.Length / 3, full.Length * 2 / 3, full.Length - 1 })
                {
                    if (keep <= 0 || keep >= full.Length)
                        continue;
                    string path = Path.Combine(temp, "truncated_" + keep + ".slddrw");
                    var part = new byte[keep];
                    Array.Copy(full, part, keep);
                    File.WriteAllBytes(path, part);
                    using (DrawingDocument doc = DrawingDocument.Load(path))
                        Check(doc.Error != DrawingError.None || doc.Preview != null, "truncated sample (" + keep + " bytes) loads without crash");
                }
            }
            else
            {
                Console.WriteLine("note: QLSLD_SAMPLE not set, skipping truncation test");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(temp, true);
            }
            catch (IOException)
            {
                // 临时文件被占用就留给系统清理
            }
        }
    }
}
