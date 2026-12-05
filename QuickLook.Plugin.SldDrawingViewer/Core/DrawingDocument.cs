using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>打不开工程图的原因种类;对应的提示文字由界面层按语言生成。</summary>
    internal enum DrawingError
    {
        None,
        NotDrawing,
        NoPreview,
        NotFound,
        AccessDenied,
        ReadFailed,
        ParseFailed,
    }

    /// <summary>
    /// 一张工程图被打开后的全部结果:主预览图、各图纸缩略图、文字信息。
    /// <see cref="Load"/> 不抛异常:失败时把原因记进 <see cref="Error"/>,由界面显示。
    /// </summary>
    internal sealed class DrawingDocument : IDisposable
    {
        public string FilePath;
        public DrawingError Error;
        public string ErrorDetail;
        public DecodedImage Preview;
        public string PreviewSource;
        public Int32Rect CropRect;
        public readonly List<DecodedImage> SheetThumbnails = new List<DecodedImage>();
        public DrawingMetadata Metadata = new DrawingMetadata();

        private const int MaxImageSide = 32768;
        private const int CropMargin = 8;

        private static readonly Regex SheetImageName = new Regex(@"^Images/Sheet_(\d+)$", RegexOptions.IgnoreCase);
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        public static DrawingDocument Load(string path)
        {
            var doc = new DrawingDocument { FilePath = path };
            try
            {
                using (SwContainer container = SwContainer.Open(path))
                {
                    doc.LoadSheets(container);
                    doc.LoadPreview(container);
                    doc.Metadata = MetadataReader.Read(container, path);
                    if (doc.Metadata.SheetCount == null && doc.SheetThumbnails.Count > 0)
                        doc.Metadata.SheetCount = doc.SheetThumbnails.Count;
                }
            }
            catch (Exception ex)
            {
                DescribeError(ex, doc);
            }
            return doc;
        }

        public void Dispose()
        {
            Preview = null;
            SheetThumbnails.Clear();
        }

        /// <summary>QuickLook 窗口标题:有幅面和比例时带上,再接文件名。</summary>
        public string GetTitle(string fileName)
        {
            var parts = new List<string>();
            string paper = Metadata != null ? Metadata.PaperDescription : null;
            if (!string.IsNullOrEmpty(paper))
                parts.Add(paper);
            if (Metadata != null && !string.IsNullOrEmpty(Metadata.SheetScale))
                parts.Add(Metadata.SheetScale);
            return parts.Count == 0 ? fileName : string.Join(" · ", parts) + " - " + fileName;
        }

        private void LoadPreview(SwContainer container)
        {
            // Preview 是保存时图形区的高清截图;没有或坏掉时退到小图
            foreach (string source in new[] { "Preview", "PreviewPNG" })
            {
                try
                {
                    DecodedImage image;
                    if (TryLoadImage(container, source, out image))
                    {
                        Preview = image;
                        PreviewSource = source;
                        break;
                    }
                }
                catch (Exception)
                {
                    // 这个成员坏了,试下一个来源
                }
            }

            if (Preview == null && SheetThumbnails.Count > 0)
            {
                Preview = SheetThumbnails[0];
                PreviewSource = "Images/Sheet_0";
            }

            if (Preview == null)
            {
                Error = IsEmptyContainer(container) ? DrawingError.NotDrawing : DrawingError.NoPreview;
                return;
            }

            CropRect = AutoCrop.FindContentBounds(Preview, CropMargin);
        }

        private void LoadSheets(SwContainer container)
        {
            var found = new SortedDictionary<int, DecodedImage>();
            foreach (string name in container.MemberNames)
            {
                Match match = SheetImageName.Match(name);
                if (!match.Success)
                    continue;

                int index;
                if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out index)
                    || index > 1000 || found.ContainsKey(index))
                    continue;

                try
                {
                    DecodedImage image;
                    if (TryLoadImage(container, name, out image))
                        found[index] = image;
                }
                catch (Exception)
                {
                    // 单张缩略图坏掉不影响其余部分
                }
            }
            SheetThumbnails.AddRange(found.Values);
        }

        private static bool IsEmptyContainer(SwContainer container)
        {
            using (IEnumerator<string> names = container.MemberNames.GetEnumerator())
            {
                return !names.MoveNext();
            }
        }

        private static bool TryLoadImage(SwContainer container, string name, out DecodedImage image)
        {
            image = null;
            byte[] bytes;
            if (!container.TryGetMember(name, out bytes))
                return false;

            if (DibDecoder.LooksLikeDib(bytes))
            {
                image = DibDecoder.Decode(bytes);
                return true;
            }

            if (IsPng(bytes))
            {
                image = DecodePng(bytes);
                return true;
            }

            return false;
        }

        private static bool IsPng(byte[] bytes)
        {
            if (bytes == null || bytes.Length < PngSignature.Length + 8 + 8 + 13)
                return false;
            for (int i = 0; i < PngSignature.Length; i++)
            {
                if (bytes[i] != PngSignature[i])
                    return false;
            }
            return true;
        }

        private static DecodedImage DecodePng(byte[] bytes)
        {
            // 先看 IHDR 里的尺寸,再交给解码器,免得小文件解出超大位图
            int width = BigEndianInt32(bytes, 16);
            int height = BigEndianInt32(bytes, 20);
            if (width <= 0 || height <= 0 || width > MaxImageSide || height > MaxImageSide
                || (long)width * height > DibDecoder.MaxDecodedPixels)
                throw new InvalidDataException("PNG 尺寸异常");

            using (var stream = new MemoryStream(bytes, false))
            {
                var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                BitmapFrame frame = decoder.Frames.Count > 0 ? decoder.Frames[0] : null;
                if (frame == null)
                    throw new InvalidDataException("PNG 里没有图像");
                return DecodedImage.FromBitmapSource(frame);
            }
        }

        private static int BigEndianInt32(byte[] b, int offset)
        {
            return (b[offset] << 24) | (b[offset + 1] << 16) | (b[offset + 2] << 8) | b[offset + 3];
        }

        private static void DescribeError(Exception ex, DrawingDocument doc)
        {
            if (ex is FileNotFoundException || ex is DirectoryNotFoundException)
                doc.Error = DrawingError.NotFound;
            else if (ex is UnauthorizedAccessException)
                doc.Error = DrawingError.AccessDenied;
            else if (ex is IOException)
            {
                doc.Error = DrawingError.ReadFailed;
                doc.ErrorDetail = ex.Message;
            }
            else
            {
                doc.Error = DrawingError.ParseFailed;
                doc.ErrorDetail = ex.Message;
            }
        }
    }
}
