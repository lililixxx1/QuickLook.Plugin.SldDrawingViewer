using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>统一成 24 位 RGB 的图像,行序自上而下,方便裁边、算哈希和生成位图。</summary>
    internal sealed class DecodedImage
    {
        public int Width;
        public int Height;
        public byte[] Rgb24;

        public int Stride => Width * 3;

        /// <summary>
        /// 生成已冻结的位图。DPI 填所在屏幕的 DPI:这样缩放 100% 时正好一个图像像素对一个屏幕像素,
        /// 在 125%、150% 缩放的屏上不会发虚。
        /// </summary>
        public BitmapSource ToBitmapSource(double dpiX = 96, double dpiY = 96)
        {
            BitmapSource bitmap = BitmapSource.Create(Width, Height, dpiX, dpiY, PixelFormats.Rgb24, null, Rgb24, Stride);
            bitmap.Freeze();
            return bitmap;
        }

        /// <summary>取矩形区域内的像素;矩形与图像没有交集或已经覆盖整张图时原样返回。</summary>
        public DecodedImage Crop(Int32Rect rect)
        {
            int x = Math.Max(0, rect.X);
            int y = Math.Max(0, rect.Y);
            int right = Math.Min(Width, rect.X + rect.Width);
            int bottom = Math.Min(Height, rect.Y + rect.Height);
            if (x >= right || y >= bottom)
                return this;
            if (x == 0 && y == 0 && right == Width && bottom == Height)
                return this;

            var part = new DecodedImage { Width = right - x, Height = bottom - y, Rgb24 = new byte[(right - x) * (bottom - y) * 3] };
            for (int row = 0; row < part.Height; row++)
                Array.Copy(Rgb24, (y + row) * Stride + x * 3, part.Rgb24, row * part.Stride, part.Stride);
            return part;
        }

        /// <summary>逐字节取反,得到黑底白线的版本。</summary>
        public DecodedImage Inverted()
        {
            var inverse = new byte[Rgb24.Length];
            for (int i = 0; i < inverse.Length; i++)
                inverse[i] = (byte)(255 - Rgb24[i]);
            return new DecodedImage { Width = Width, Height = Height, Rgb24 = inverse };
        }

        public static DecodedImage FromBitmapSource(BitmapSource source)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            var converted = new FormatConvertedBitmap(source, PixelFormats.Rgb24, null, 0);
            var image = new DecodedImage
            {
                Width = converted.PixelWidth,
                Height = converted.PixelHeight,
                Rgb24 = new byte[checked((long)converted.PixelWidth * converted.PixelHeight * 3)],
            };
            converted.CopyPixels(image.Rgb24, image.Stride, 0);
            return image;
        }
    }

    /// <summary>
    /// 解码 Windows DIB(BITMAPINFO 跟着像素数据)。SolidWorks 的 Preview 成员就是这种位图,
    /// 前面多 4 字节长度前缀,压缩方式是 BI_RLE8、8 位调色板。
    /// 支持:未压缩的 1/4/8/24/32 位,以及 RLE8 压缩的 8 位。
    /// </summary>
    internal static class DibDecoder
    {
        public const long MaxDecodedPixels = 64L * 1024 * 1024;
        private const uint BiRgb = 0;
        private const uint BiRle8 = 1;

        private static readonly int[] HeaderSizes = { 12, 40, 52, 56, 108, 124 };

        private static bool IsHeaderSize(uint value)
        {
            return Array.IndexOf(HeaderSizes, (int)value) >= 0;
        }

        /// <summary>判断数据是不是 DIB,返回位图头的起始偏移(0 或 4)。</summary>
        public static bool GetDibOffset(byte[] data, out int offset)
        {
            offset = -1;
            if (data == null || data.Length < 8)
                return false;

            if (IsHeaderSize(ReadU32(data, 0)))
            {
                offset = 0;
                return true;
            }
            if (IsHeaderSize(ReadU32(data, 4)))
            {
                offset = 4;
                return true;
            }
            return false;
        }

        public static bool LooksLikeDib(byte[] data)
        {
            return GetDibOffset(data, out int _);
        }

        public static DecodedImage Decode(byte[] data)
        {
            if (!GetDibOffset(data, out int o))
                throw new FormatException("不是 DIB 位图");

            int headerSize = (int)ReadU32(data, o);
            if ((long)o + headerSize > data.Length)
                throw new FormatException("DIB 数据不完整");
            bool core = headerSize == 12;
            int width;
            int height;
            int bpp;
            uint compression;
            int colourCount;
            int paletteEntrySize;

            if (core)
            {
                // BITMAPCOREHEADER:宽高和位深都是 16 位,调色板每项 3 字节
                width = ReadU16(data, o + 4);
                height = ReadU16(data, o + 6);
                bpp = ReadU16(data, o + 10);
                compression = BiRgb;
                colourCount = 0;
                paletteEntrySize = 3;
            }
            else
            {
                width = ReadI32(data, o + 4);
                height = ReadI32(data, o + 8);
                bpp = ReadU16(data, o + 14);
                compression = ReadU32(data, o + 16);
                colourCount = ReadI32(data, o + 32);
                paletteEntrySize = 4;
            }

            bool topDown = height < 0;
            int rows = Math.Abs(height);
            if (width <= 0 || rows <= 0 || width > 65535 || rows > 65535 || (long)width * rows > MaxDecodedPixels)
                throw new FormatException("DIB 尺寸异常");
            if (colourCount < 0 || colourCount > 256)
                throw new FormatException("DIB 调色板大小异常");

            bool indexed = bpp == 1 || bpp == 4 || bpp == 8;
            int colours = indexed ? (colourCount == 0 ? 1 << bpp : colourCount) : 0;
            if (bpp != 24 && bpp != 32 && !indexed)
                throw new NotSupportedException("不支持的 DIB 位深: " + bpp);
            if (compression != BiRgb && !(compression == BiRle8 && bpp == 8))
                throw new NotSupportedException("不支持的 DIB 压缩方式: " + compression);

            long paletteOffset = (long)o + headerSize;
            long pixelsOffset = paletteOffset + (long)colours * paletteEntrySize;
            if (pixelsOffset > data.Length)
                throw new FormatException("DIB 数据不完整");

            var palette = new byte[256 * 3];   // R,G,B
            for (int i = 0; i < colours; i++)
            {
                long p = paletteOffset + (long)i * paletteEntrySize;
                palette[i * 3] = data[p + 2];
                palette[i * 3 + 1] = data[p + 1];
                palette[i * 3 + 2] = data[p];
            }

            int stride;
            byte[] pixels;
            long pixelsLength = data.Length - pixelsOffset;
            if (indexed)
            {
                pixels = new byte[checked(width * rows)];
                stride = ((width * bpp + 31) / 32) * 4;
                if (compression == BiRle8)
                {
                    int imageSize = core ? 0 : ReadI32(data, o + 20);
                    long end = imageSize > 0 && imageSize < pixelsLength ? pixelsOffset + imageSize : data.Length;
                    UnpackRle8(data, (int)pixelsOffset, (int)end, pixels, width, rows);
                }
                else
                {
                    if (pixelsLength < (long)stride * rows)
                        throw new FormatException("DIB 数据不完整");
                    UnpackIndexed(data, (int)pixelsOffset, pixels, width, rows, bpp, stride);
                }
            }
            else
            {
                if (pixelsLength < (long)width * (bpp / 8) * rows)
                    throw new FormatException("DIB 数据不完整");
                stride = (width * (bpp / 8) + 3) / 4 * 4;
                pixels = null;
            }

            var rgb = new byte[checked((long)width * rows * 3)];
            for (int row = 0; row < rows; row++)
            {
                int source = topDown ? row : rows - 1 - row;
                long src;
                int dst = row * width * 3;
                if (indexed)
                {
                    src = (long)source * width;
                    for (int col = 0; col < width; col++)
                    {
                        int c = pixels[src + col] * 3;
                        rgb[dst++] = palette[c];
                        rgb[dst++] = palette[c + 1];
                        rgb[dst++] = palette[c + 2];
                    }
                }
                else
                {
                    src = pixelsOffset + (long)source * stride;
                    int step = bpp / 8;
                    for (int col = 0; col < width; col++)
                    {
                        rgb[dst++] = data[src + 2];
                        rgb[dst++] = data[src + 1];
                        rgb[dst++] = data[src];
                        src += step;
                    }
                }
            }

            return new DecodedImage { Width = width, Height = rows, Rgb24 = rgb };
        }

        private static void UnpackIndexed(byte[] data, int offset, byte[] pixels, int width, int rows, int bpp, int stride)
        {
            int mask = (1 << bpp) - 1;
            int perByte = 8 / bpp;
            for (int row = 0; row < rows; row++)
            {
                int src = offset + row * stride;
                int dst = row * width;
                for (int col = 0; col < width; col++)
                {
                    int b = data[src + col / perByte];
                    int shift = 8 - bpp * (col % perByte + 1);
                    pixels[dst + col] = (byte)((b >> shift) & mask);
                }
            }
        }

        /// <summary>BI_RLE8 解码。所有写入都做边界检查:文件内容不可信,越界的部分直接丢弃。</summary>
        private static void UnpackRle8(byte[] data, int p, int end, byte[] pixels, int width, int rows)
        {
            int x = 0;
            int y = 0;
            while (p + 1 < end)
            {
                int count = data[p++];
                int value = data[p++];

                if (count > 0)
                {
                    // 编码模式:连续 count 个像素取同一个调色板索引
                    if (y < rows && x < width)
                    {
                        int take = Math.Min(count, width - x);
                        int start = y * width + x;
                        for (int k = 0; k < take; k++)
                            pixels[start + k] = (byte)value;
                    }
                    x += count;
                }
                else if (value == 0)
                {
                    // 行尾
                    x = 0;
                    y++;
                    if (y >= rows)
                        break;
                }
                else if (value == 1)
                {
                    break; // 图像结束
                }
                else if (value == 2)
                {
                    // 增量:右移 dx 列、下移 dy 行
                    if (p + 1 >= end)
                        break;
                    x += data[p];
                    y += data[p + 1];
                    p += 2;
                }
                else
                {
                    // 绝对模式:接下来 value 个字节每字节一个像素,奇数长度补一个对齐字节
                    int available = Math.Min(value, end - p);
                    if (y < rows && x < width)
                    {
                        int take = Math.Min(available, width - x);
                        int start = y * width + x;
                        for (int k = 0; k < take; k++)
                            pixels[start + k] = data[p + k];
                    }
                    x += value;
                    p += value + (value & 1);
                    if (p > end)
                        p = end;
                }
            }
        }

        private static ushort ReadU16(byte[] d, int offset)
        {
            return (ushort)(d[offset] | (d[offset + 1] << 8));
        }

        private static uint ReadU32(byte[] d, int offset)
        {
            return (uint)(d[offset] | (d[offset + 1] << 8) | (d[offset + 2] << 16) | (d[offset + 3] << 24));
        }

        private static int ReadI32(byte[] d, int offset)
        {
            return (int)ReadU32(d, offset);
        }
    }
}
