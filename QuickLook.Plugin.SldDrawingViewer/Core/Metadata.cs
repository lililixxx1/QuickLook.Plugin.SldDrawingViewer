using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>工程图里能直接读出来的文字信息,不依赖 SolidWorks。</summary>
    internal sealed class DrawingMetadata
    {
        public string ContainerKind;
        public string FormatSize;
        public string SheetScale;
        public double? PaperWidthMetres;
        public double? PaperHeightMetres;
        public int? SheetCount;
        public string ActiveSheetName;
        public int ActiveSheetIndex;
        public string SavedBy;
        public string Author;
        public DateTime? CreatedUtc;
        public DateTime? ModifiedUtc;
        public readonly List<string> SheetNames = new List<string>();
        public readonly List<string> ReferencedModels = new List<string>();
        public int ViewCount;
        public readonly List<KeyValuePair<string, string>> Properties = new List<KeyValuePair<string, string>>();

        /// <summary>图纸数:文件里记了总数就用它,没记时按读出的图纸名个数算,当前图纸序号更大时取序号。</summary>
        public int SheetTotal
        {
            get
            {
                int fromNames = ActiveSheetIndex > SheetNames.Count ? ActiveSheetIndex : SheetNames.Count;
                return SheetCount.HasValue ? Math.Max(SheetCount.Value, fromNames) : fromNames;
            }
        }

        /// <summary>"A4 · 210×297 mm"、"A4"、"297×420 mm" 之一,读不出幅面时为 null。</summary>
        public string PaperDescription
        {
            get
            {
                string label = FormatSize;
                string dimensions = null;
                if (PaperWidthMetres.HasValue && PaperHeightMetres.HasValue
                    && PaperWidthMetres.Value > 0 && PaperHeightMetres.Value > 0)
                {
                    dimensions = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.#}×{1:0.#} mm",
                        PaperWidthMetres.Value * 1000,
                        PaperHeightMetres.Value * 1000);
                }

                if (label != null && dimensions != null)
                    return label + " · " + dimensions;
                return label ?? dimensions;
            }
        }

        public string ModifiedLocalText
        {
            get
            {
                return ModifiedUtc.HasValue
                    ? ModifiedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
                    : null;
            }
        }
    }

    /// <summary>
    /// 从容器成员里拼出元数据。新式容器把属性存成 XML(docProps/*.xml),
    /// 旧式容器存成 OLE 属性集流;两边属性名一致但本地化程度不同,所以按多个候选名匹配。
    /// 每一步都各自兜异常:元数据是锦上添花,任何一步失败都不该影响预览。
    /// </summary>
    internal static class MetadataReader
    {
        private const string SwInformationXml = "docProps/ISolidWorksInformation.xml";
        private const string CustomXml = "docProps/custom.xml";
        private const string CoreXml = "docProps/core.xml";
        private const string SummaryStream = "\x05SummaryInformation";
        private const string SwInformationStream = "ISolidWorksInformation";
        private const string SheetNamesStream = "SheetPreviews/SheetNames";
        private const int MaxListChars = 1024 * 1024;

        public static DrawingMetadata Read(SwContainer container, string path)
        {
            var m = new DrawingMetadata { ContainerKind = container.Kind };

            try
            {
                var info = new FileInfo(path);
                m.CreatedUtc = info.CreationTimeUtc;
                m.ModifiedUtc = info.LastWriteTimeUtc;
            }
            catch (Exception)
            {
                // 取不到文件时间就算了
            }

            List<KeyValuePair<string, string>> swProps = null;
            try
            {
                byte[] bytes;
                if (container.TryGetMember(SwInformationXml, out bytes))
                    swProps = XmlProperties.Parse(bytes);
            }
            catch (Exception)
            {
                swProps = null;
            }

            if (swProps != null)
            {
                ReadFromXml(swProps, m);
            }
            else
            {
                try
                {
                    byte[] bytes;
                    if (container.TryGetMember(SwInformationStream, out bytes))
                        ReadFromSwStream(PropertySetReader.Read(bytes), m);
                }
                catch (Exception)
                {
                    // 旧式属性集读不出就算了
                }
            }

            try
            {
                byte[] bytes;
                if (container.TryGetMember(SummaryStream, out bytes))
                    ReadFromSummary(PropertySetReader.Read(bytes), m);
            }
            catch (Exception)
            {
                // 摘要信息读不出就算了
            }

            try
            {
                byte[] bytes;
                if (container.TryGetMember(SheetNamesStream, out bytes))
                    MergeSheetNames(m, SheetNamesStreamParser.Parse(bytes));
            }
            catch (Exception)
            {
                // 图纸名读不出就算了
            }

            try
            {
                byte[] bytes;
                if (swProps != null && container.TryGetMember(CustomXml, out bytes))
                    ReadCustomProperties(XmlProperties.Parse(bytes), m);
            }
            catch (Exception)
            {
                // 自定义属性读不出就算了
            }

            try
            {
                byte[] bytes;
                if (container.TryGetMember(CoreXml, out bytes))
                    ReadCoreProperties(XmlProperties.ParseCore(bytes), m);
            }
            catch (Exception)
            {
                // 保存者读不出就算了
            }

            return m;
        }

        private static void ReadFromXml(List<KeyValuePair<string, string>> props, DrawingMetadata m)
        {
            string label = Find(props, "SW-Sheet Format Size", "SW-Template Size");
            m.SheetScale = Find(props, "SW-Sheet Scale");
            m.SavedBy = Find(props, "SW-Last Saved By");
            m.ActiveSheetName = Find(props, "SW-Sheet Name");

            int n;
            if (int.TryParse(Find(props, "SW-Total Sheets", "SW-图纸总和"), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 0)
                m.SheetCount = n;
            if (int.TryParse(Find(props, "SW-Current Sheet"), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n > 0)
                m.ActiveSheetIndex = n;

            MergeSheetNames(m, SplitSheetNames(Find(props, "SW-All Sheet Names")));
            ParseModelViewList(Find(props, "SW-Config-Model-View-Sheet-List"), m);

            // 文件里并存本地化属性和英文名属性,两套宽高可能不一致(英文名那份常是图纸格式里的陈旧值),
            // 所以把所有尺寸候选都收集起来,取与幅面标签自洽的那一对
            string formatData = Find(props, "SW-All Sheet Format Data");
            string[] fields = string.IsNullOrEmpty(formatData) ? new string[0] : formatData.Split('@');
            ApplyPaperSize(m, label,
                SizePair(Find(props, "激活的图纸宽度"), Find(props, "激活的图纸高度")),
                SizePair(Find(props, "Active sheet paper width"), Find(props, "Active sheet Height")),
                fields.Length >= 4 ? SizePair(fields[2], fields[3]) : null);
        }

        /// <summary>
        /// 旧式容器的 SolidWorks 信息流,属性 8 是 '@' 分隔的字段:
        /// 图纸名@?@宽(米)@高(米)@比例分子@比例分母@…@模板路径@…。实测旧文件都是这个布局。
        /// </summary>
        private static void ReadFromSwStream(Dictionary<int, object> props, DrawingMetadata m)
        {
            object value;
            if (!props.TryGetValue(8, out value))
                return;

            string text = value as string;
            string[] f = string.IsNullOrEmpty(text) ? new string[0] : text.Split('@');
            if (f.Length < 6)
                return;

            double numerator, denominator;
            if (TryNumber(f[4], out numerator) && TryNumber(f[5], out denominator) && numerator > 0 && denominator > 0 && m.SheetScale == null)
                m.SheetScale = FormatNumber(numerator) + ":" + FormatNumber(denominator);
            MergeSheetNames(m, new[] { f[0] });
            ApplyPaperSize(m, null, SizePair(f[2], f[3]), null, null);
        }

        /// <summary>每对候选是 (宽, 高),单位米;解析不出来或明显离谱的返回 null。</summary>
        private static double[] SizePair(string width, string height)
        {
            double w, h;
            return TryNumber(width, out w) && TryNumber(height, out h)
                   && w >= 0.01 && w <= 20 && h >= 0.01 && h <= 20
                ? new[] { w, h }
                : null;
        }

        /// <summary>
        /// 定幅面:取"按毫米尺寸能认出标准幅面、且与标签(A4、A3…)对得上"的那一对,名字用标签;
        /// 标签不是标准幅面名("用户定义")或读不出时,尺寸能认出标准幅面就用认出来的名字。
        /// 旧文件没有标签,所以照样能得到 "A4"。
        /// </summary>
        private static void ApplyPaperSize(DrawingMetadata m, string label, params double[][] candidates)
        {
            string wanted = PaperNames.Normalize(label);

            double[] chosen = null;
            string name = null;
            foreach (double[] c in candidates)
            {
                if (c == null)
                    continue;

                string identified = PaperNames.Identify(c[0], c[1]);
                if (identified != null && (wanted == null || identified == wanted))
                {
                    chosen = c;
                    name = wanted != null ? label.Trim().ToUpperInvariant() : identified;
                    break;
                }
            }

            if (chosen == null)
            {
                // 尺寸认不出标准幅面(自定义图纸,或套用格式后又改过大小):
                // 标准幅面标签和当前尺寸都如实保留;"用户定义"这类叫法没有信息量,只报尺寸
                name = wanted != null ? label.Trim().ToUpperInvariant() : null;
                foreach (double[] c in candidates)
                {
                    if (c != null)
                    {
                        chosen = c;
                        break;
                    }
                }
            }

            m.FormatSize = name;
            if (chosen != null)
            {
                m.PaperWidthMetres = chosen[0];
                m.PaperHeightMetres = chosen[1];
            }
        }

        private static void ReadFromSummary(Dictionary<int, object> props, DrawingMetadata m)
        {
            object value;
            if (props.TryGetValue(8, out value))
                m.SavedBy = m.SavedBy ?? value as string;
            if (props.TryGetValue(4, out value))
                m.Author = value as string;
            if (props.TryGetValue(13, out value) && value is DateTime)
                m.ModifiedUtc = (DateTime)value;
            if (props.TryGetValue(12, out value) && value is DateTime)
                m.CreatedUtc = (DateTime)value;
        }

        private static void ReadCustomProperties(List<KeyValuePair<string, string>> props, DrawingMetadata m)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> p in props)
            {
                if (string.IsNullOrWhiteSpace(p.Key) || string.IsNullOrWhiteSpace(p.Value))
                    continue;
                if (!seen.Add(p.Key))
                    continue;
                m.Properties.Add(new KeyValuePair<string, string>(p.Key, p.Value.Trim()));
            }
        }

        private static void ReadCoreProperties(List<KeyValuePair<string, string>> props, DrawingMetadata m)
        {
            m.SavedBy = m.SavedBy ?? Find(props, "lastModifiedBy");
            m.Author = m.Author ?? Find(props, "creator");

            DateTime t;
            string created = Find(props, "created");
            string modified = Find(props, "modified");
            if (DateTime.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
                m.CreatedUtc = t;
            if (DateTime.TryParse(modified, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
                m.ModifiedUtc = t;
        }

        /// <summary>属性名可能是原文、带括号的本地化写法("SW-Total Sheets(…)")或纯本地化写法。</summary>
        private static string Find(List<KeyValuePair<string, string>> props, params string[] names)
        {
            if (props == null)
                return null;
            foreach (string name in names)
            {
                foreach (KeyValuePair<string, string> p in props)
                {
                    if (!string.IsNullOrEmpty(p.Value)
                        && (p.Key == name || p.Key.StartsWith(name + "(", StringComparison.OrdinalIgnoreCase)))
                        return p.Value.Trim();
                }
            }
            return null;
        }

        private static void MergeSheetNames(DrawingMetadata m, IEnumerable<string> names)
        {
            if (names == null)
                return;
            foreach (string name in names)
            {
                if (!string.IsNullOrWhiteSpace(name) && !m.SheetNames.Contains(name))
                    m.SheetNames.Add(name);
            }
        }

        private static IEnumerable<string> SplitSheetNames(string text)
        {
            if (string.IsNullOrEmpty(text))
                return new string[0];
            var names = new List<string>();
            foreach (string part in text.Split('@'))
            {
                if (!string.IsNullOrWhiteSpace(part))
                    names.Add(part.Trim());
            }
            return names;
        }

        /// <summary>
        /// 属性 SW-Config-Model-View-Sheet-List 是以 "N:" 开头、'@' 分隔的视图清单,
        /// 每项依次是配置名、0、模型路径、视图名、图纸名。只认路径以 SolidWorks 扩展名结尾的字段,其余不解读。
        /// </summary>
        private static void ParseModelViewList(string text, DrawingMetadata m)
        {
            if (string.IsNullOrEmpty(text) || text.Length > MaxListChars)
                return;

            string[] f = text.Split('@');
            for (int i = 0; i + 2 < f.Length; i++)
            {
                if (!IsSolidWorksPath(f[i]))
                    continue;

                int cut = f[i].LastIndexOfAny(new[] { '\\', '/' });
                string model = f[i].Substring(cut + 1);
                if (model.Length > 0 && !m.ReferencedModels.Contains(model))
                    m.ReferencedModels.Add(model);
                m.ViewCount++;
            }
        }

        private static bool IsSolidWorksPath(string s)
        {
            // 不用 Path.GetExtension:文件里的字符串可能带非法路径字符,Path 会直接抛异常
            return s.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase)
                   || s.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase)
                   || s.EndsWith(".slddrw", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryNumber(string text, out double value)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static string FormatNumber(double value)
        {
            return value.ToString("0.####", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// 标准图纸幅面表:名字与毫米尺寸互查,方向无关。
    /// 收录 ISO A/B 系列和 SolidWorks 自带图纸格式里的美制 ANSI、ARCH 幅面;
    /// 容差 3 mm,足以把 A4(210×297)和美制 A(216×279)分开。
    /// </summary>
    internal static class PaperNames
    {
        private const double ToleranceMm = 3;

        private struct Paper
        {
            public readonly string Name;
            public readonly int Long;
            public readonly int Short;

            public Paper(string name, int longSide, int shortSide)
            {
                Name = name;
                Long = longSide;
                Short = shortSide;
            }
        }

        private static readonly Paper[] Table =
        {
            new Paper("A0", 1189, 841), new Paper("A1", 841, 594), new Paper("A2", 594, 420),
            new Paper("A3", 420, 297), new Paper("A4", 297, 210), new Paper("A5", 210, 148),
            new Paper("A6", 148, 105),
            new Paper("B0", 1414, 1000), new Paper("B1", 1000, 707), new Paper("B2", 707, 500),
            new Paper("B3", 500, 353), new Paper("B4", 353, 250), new Paper("B5", 250, 176),
            // 美制幅面按英寸折算后取整
            new Paper("A", 279, 216), new Paper("B", 432, 280), new Paper("C", 559, 432),
            new Paper("D", 864, 559), new Paper("E", 1118, 864),
            new Paper("ARCH A", 305, 229), new Paper("ARCH B", 457, 305), new Paper("ARCH C", 610, 457),
            new Paper("ARCH D", 914, 610), new Paper("ARCH E", 1219, 914), new Paper("ARCH E1", 1067, 762),
        };

        /// <summary>
        /// 把标签规范成表里的名字:"a4-横向"、"A4 (Landscape)" 都算 "A4"。
        /// 不是标准幅面名("用户定义"、空)时返回 null。
        /// </summary>
        public static string Normalize(string label)
        {
            if (string.IsNullOrWhiteSpace(label))
                return null;

            label = label.Trim().ToUpperInvariant();
            int cut = label.IndexOfAny(new[] { '-', '(', '\uFF08' }); // 全角左括号
            if (cut > 0)
                label = label.Substring(0, cut).TrimEnd();

            foreach (Paper p in Table)
            {
                if (label == p.Name)
                    return p.Name;
            }
            return null;
        }

        /// <summary>按宽高(米)认标准幅面,认不出返回 null。</summary>
        public static string Identify(double widthMetres, double heightMetres)
        {
            double w = widthMetres * 1000;
            double h = heightMetres * 1000;
            foreach (Paper p in Table)
            {
                if (Matches(w, h, p) || Matches(h, w, p))
                    return p.Name;
            }
            return null;
        }

        private static bool Matches(double w, double h, Paper p)
        {
            return Math.Abs(w - p.Long) <= ToleranceMm && Math.Abs(h - p.Short) <= ToleranceMm;
        }
    }

    /// <summary>读 docProps 下的属性 XML:每个 property 元素带 name,值的文本在唯一的子元素里。</summary>
    internal static class XmlProperties
    {
        private const long MaxDocumentChars = 8L * 1024 * 1024;

        public static List<KeyValuePair<string, string>> Parse(byte[] bytes)
        {
            var result = new List<KeyValuePair<string, string>>();
            XmlDocument doc = Load(bytes);
            if (doc == null)
                return result;

            foreach (XmlNode node in doc.SelectNodes("//*[local-name()='property']"))
            {
                XmlAttribute name = node.Attributes != null ? node.Attributes["name"] : null;
                if (name == null || string.IsNullOrEmpty(name.Value))
                    continue;
                string value = node.FirstChild != null ? node.FirstChild.InnerText : null;
                result.Add(new KeyValuePair<string, string>(name.Value, value));
            }
            return result;
        }

        /// <summary>core.xml 里的元素名就是属性名(dc:creator、dcterms:created …)。</summary>
        public static List<KeyValuePair<string, string>> ParseCore(byte[] bytes)
        {
            var result = new List<KeyValuePair<string, string>>();
            XmlDocument doc = Load(bytes);
            if (doc == null || doc.DocumentElement == null)
                return result;

            foreach (XmlNode node in doc.DocumentElement.ChildNodes)
            {
                if (node.NodeType == XmlNodeType.Element)
                    result.Add(new KeyValuePair<string, string>(node.LocalName, node.InnerText));
            }
            return result;
        }

        private static XmlDocument Load(byte[] bytes)
        {
            // 文件来自外部,禁掉 DTD 和外部实体
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxDocumentChars,
            };
            var doc = new XmlDocument { XmlResolver = null };
            using (var stream = new MemoryStream(bytes ?? new byte[0]))
            using (var reader = XmlReader.Create(stream, settings))
            {
                doc.Load(reader);
            }
            return doc;
        }
    }

    /// <summary>
    /// 解析 SheetPreviews/SheetNames。实测布局是 u16 图纸数,后跟带标记字节的 UTF-16 图纸名,
    /// 多图纸的确切分隔方式没有样本可查,所以只把其中可读的 UTF-16 文字段抽出来当图纸名。
    /// </summary>
    internal static class SheetNamesStreamParser
    {
        private static bool IsReadable(char c)
        {
            return (c >= 0x20 && c <= 0x7E)
                   || (c >= 0x00A0 && c <= 0x036F)
                   || (c >= 0x0400 && c <= 0x052F)
                   || (c >= 0x2010 && c <= 0x205E)
                   || (c >= 0x3000 && c <= 0x30FF)
                   || (c >= 0x4E00 && c <= 0x9FFF)
                   || (c >= 0xFF00 && c <= 0xFFEF);
        }

        public static List<string> Parse(byte[] data)
        {
            var names = new List<string>();
            if (data == null || data.Length < 4 || data.Length > 1024 * 1024)
                return names;

            var current = new StringBuilder();
            for (int i = 2; i + 1 < data.Length; i += 2)
            {
                char c = (char)(data[i] | (data[i + 1] << 8));
                if (IsReadable(c))
                {
                    current.Append(c);
                }
                else
                {
                    Add(names, current);
                    current.Length = 0;
                }
            }
            Add(names, current);
            return names;
        }

        private static void Add(List<string> names, StringBuilder text)
        {
            string s = text.ToString().Trim();
            // 标记字节偶尔会凑成一个标点,要求至少有一个字母数字或汉字才算图纸名
            if (s.Length > 0 && HasLetterOrDigit(s) && !names.Contains(s))
                names.Add(s);
        }

        private static bool HasLetterOrDigit(string s)
        {
            foreach (char c in s)
            {
                if (char.IsLetterOrDigit(c))
                    return true;
            }
            return false;
        }
    }
}
