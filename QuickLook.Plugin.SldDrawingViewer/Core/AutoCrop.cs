using System;
using System.Windows;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>找出图像里"内容"的包围盒,用来裁掉 SolidWorks 视口截图四周的空白。</summary>
    internal static class AutoCrop
    {
        /// <summary>颜色与背景的曼哈顿距离超过它就算前景。</summary>
        private const int ForegroundDistance = 40;

        /// <summary>一行或一列里至少要有这么多前景像素才算内容,孤立的单个噪点不算。</summary>
        private const int MinPixelsPerLine = 2;

        public static Int32Rect FindContentBounds(DecodedImage image, int margin)
        {
            int w = image.Width;
            int h = image.Height;
            var full = new Int32Rect(0, 0, w, h);
            if (w <= 0 || h <= 0)
                return full;

            byte[] px = image.Rgb24;
            int bg = PickBackground(px, w, h);
            int bgR = (bg >> 16) & 0xFF;
            int bgG = (bg >> 8) & 0xFF;
            int bgB = bg & 0xFF;

            var rowCount = new int[h];
            var colCount = new int[w];
            long total = 0;
            int i = 0;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++, i += 3)
                {
                    int distance = Math.Abs(px[i] - bgR) + Math.Abs(px[i + 1] - bgG) + Math.Abs(px[i + 2] - bgB);
                    if (distance > ForegroundDistance)
                    {
                        rowCount[y]++;
                        colCount[x]++;
                        total++;
                    }
                }
            }

            if (total < MinPixelsPerLine)
                return full;

            int top = FirstLineWithContent(rowCount);
            int bottom = LastLineWithContent(rowCount);
            int left = FirstLineWithContent(colCount);
            int right = LastLineWithContent(colCount);
            if (top < 0 || left < 0)
                return full;

            int x0 = Math.Max(0, left - margin);
            int y0 = Math.Max(0, top - margin);
            int x1 = Math.Min(w - 1, right + margin);
            int y1 = Math.Min(h - 1, bottom + margin);
            return new Int32Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
        }

        private static int FirstLineWithContent(int[] counts)
        {
            for (int i = 0; i < counts.Length; i++)
            {
                if (counts[i] >= MinPixelsPerLine)
                    return i;
            }
            return -1;
        }

        private static int LastLineWithContent(int[] counts)
        {
            for (int i = counts.Length - 1; i >= 0; i--)
            {
                if (counts[i] >= MinPixelsPerLine)
                    return i;
            }
            return -1;
        }

        /// <summary>背景色取四个角里出现最多的那个,免得某个角恰好压着内容。</summary>
        private static int PickBackground(byte[] px, int w, int h)
        {
            int stride = w * 3;
            int[] corners =
            {
                ColorAt(px, 0),
                ColorAt(px, (w - 1) * 3),
                ColorAt(px, (h - 1) * stride),
                ColorAt(px, (h - 1) * stride + (w - 1) * 3),
            };

            int best = corners[0];
            int bestCount = 0;
            for (int i = 0; i < corners.Length; i++)
            {
                int count = 0;
                for (int j = 0; j < corners.Length; j++)
                {
                    if (corners[j] == corners[i])
                        count++;
                }
                if (count > bestCount)
                {
                    bestCount = count;
                    best = corners[i];
                }
            }
            return best;
        }

        private static int ColorAt(byte[] px, int offset)
        {
            return (px[offset] << 16) | (px[offset + 1] << 8) | px[offset + 2];
        }
    }
}
