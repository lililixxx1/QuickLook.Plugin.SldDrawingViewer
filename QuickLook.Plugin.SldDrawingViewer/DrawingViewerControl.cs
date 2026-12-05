using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuickLook.Common.Helpers;
using QuickLook.Common.Plugin;

namespace QuickLook.Plugin.SldDrawingViewer
{
    /// <summary>
    /// 工程图查看器:可缩放平移的图纸、底部工具条、可收起的属性面板;打不开时显示原因。
    /// 界面用代码搭建(只有 ScrollViewer 和滚动条的模板是两小段 XAML 字符串),不依赖宿主窗口的样式资源,
    /// 所以离开 QuickLook 放进测试窗口里也能跑。
    /// </summary>
    internal sealed class DrawingViewerControl : UserControl, IDisposable
    {
        internal enum ZoomMode
        {
            Fit,      // 跟着窗口大小走
            Actual,   // 100%:一个图像像素对一个屏幕像素
            Manual,   // 用户用滚轮缩放过
        }

        private const double MinZoom = 0.02;
        private const double MaxZoom = 16;
        private const double ToolbarHeight = 34;
        private const double StagePadding = 8;
        private const double PanelWidth = 290;

        // 滚轮每格(Delta = 120)放大约 1.2 倍。写成指数形式,高分辨率滚轮和触控板的小步进才平滑
        private const double ZoomExponent = 0.1823215568;

        private const string SettingFolder = "QuickLook.Plugin.SldDrawingViewer";

        // 以下画刷整个控件共用,切主题时只改颜色
        private readonly SolidColorBrush _textBrush = new SolidColorBrush();
        private readonly SolidColorBrush _mutedBrush = new SolidColorBrush();
        private readonly SolidColorBrush _stageBrush = new SolidColorBrush();
        private readonly SolidColorBrush _barBrush = new SolidColorBrush();
        private readonly SolidColorBrush _lineBrush = new SolidColorBrush();
        private readonly SolidColorBrush _panelBrush = new SolidColorBrush();
        private readonly SolidColorBrush _hoverBrush = new SolidColorBrush();
        private readonly SolidColorBrush _activeBrush = new SolidColorBrush();
        private readonly SolidColorBrush _activeTextBrush = new SolidColorBrush();

        private readonly DrawingDocument _document;
        private readonly ContextObject _context;
        private readonly string _filePath;
        private readonly bool _hasImage;

        private ScrollViewer _scroll;
        private Image _image;
        private readonly ScaleTransform _scale = new ScaleTransform(1, 1);
        private TextBlock _zoomText;
        private TextBlock _sizeText;
        private readonly List<ToggleButton> _buttons = new List<ToggleButton>();
        private Border _propertiesPanel;
        private ToggleButton _buttonFit;
        private ToggleButton _buttonActual;

        private ZoomMode _mode = ZoomMode.Fit;
        private bool _inverted;
        private bool _updatingButtons;
        private Point? _dragOrigin;
        private bool _disposed;

        // _pixels 是当前显示的像素(已裁掉空白边);_plain 是按屏幕 DPI 建的显示用位图,复制、导出一律用
        // 96 DPI 的 _exportBitmap;反色只影响显示
        private DecodedImage _pixels;
        private BitmapSource _plain;
        private BitmapSource _invertedBitmap;
        private BitmapSource _exportBitmap;

        private static readonly ControlTemplate ToolButtonTemplate = CreateToolButtonTemplate();

        /// <param name="document">已经加载好的工程图;没有预览图时显示原因。</param>
        /// <param name="context">QuickLook 的上下文,用来跟宿主主题保持一致;测试窗口里可以为 null。</param>
        public DrawingViewerControl(DrawingDocument document, string filePath, ContextObject context)
        {
            _document = document ?? throw new ArgumentNullException(nameof(document));
            _filePath = filePath;
            _context = context;
            _hasImage = document.Preview != null;

            Focusable = false;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            Resources["SldScrollBarStyle"] = ScrollBarStyle;

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.ColumnDefinitions.Add(new ColumnDefinition());
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Content = root;

            if (_hasImage)
            {
                // 先读反色设置,再搭工具条:按钮的选中状态要和保存的选择一致
                _inverted = GetSetting("InvertImage", false);
                root.Children.Add(BuildStage());
                _propertiesPanel = BuildPropertiesPanel();
                root.Children.Add(_propertiesPanel);
                FrameworkElement toolbar = BuildToolbar();
                Grid.SetRow(toolbar, 1);
                Grid.SetColumnSpan(toolbar, 2);
                root.Children.Add(toolbar);

                SetPropertiesVisible(GetSetting("ShowProperties", false), false);
            }
            else
            {
                _scroll = null;
                _image = null;
                _zoomText = null;
                _sizeText = null;
                _propertiesPanel = null;
                FrameworkElement message = BuildErrorMessage();
                Grid.SetColumnSpan(message, 2);
                root.Children.Add(message);
            }

            ApplyTheme(IsDarkTheme());
            if (_hasImage)
            {
                RebuildImage();
                if (_context != null)
                    _context.PropertyChanged += OnContextPropertyChanged;
            }
        }

        /// <summary>
        /// 希望 QuickLook 窗口取的内容尺寸(单位 DIP):正好容下裁掉空白边之后的图,加上四周留白和工具条,
        /// 这样开窗时图是 1:1 的;超屏的部分由宿主按比例缩。每个方向多留 1 DIP:宿主把尺寸换算成
        /// 像素时可能向下取整,不留余量的话图会差一点点放不下。
        /// </summary>
        public Size PreferredSize
        {
            get
            {
                if (!_hasImage)
                    return new Size(560, 300);
                DecodedImage shown = _document.Preview.Crop(_document.CropRect);
                double k = Math.Max(1, SystemDpiFactor());
                return new Size(
                    Math.Max(420, Math.Ceiling(shown.Width / k) + 1 + StagePadding * 2),
                    Math.Max(240, Math.Ceiling(shown.Height / k) + 1 + StagePadding * 2) + ToolbarHeight);
            }
        }

        // ---------------------------------------------------------------- 对外接口

        public bool Inverted => _inverted;

        public bool PropertiesVisible => _propertiesPanel != null && _propertiesPanel.Visibility == Visibility.Visible;

        /// <summary>当前缩放比例,1 表示一个图像像素对一个屏幕像素。</summary>
        public double Zoom => _scale.ScaleX;

        /// <summary>
        /// 复制和导出用的图:正常颜色(不管界面有没有反色),已经裁掉空白边,固定 96 DPI。
        /// 显示用的位图是按所在屏幕的 DPI 建的,这里不用它:这样在不同缩放的屏幕上导出的 PNG 一模一样,
        /// 带出去的 DPI 元数据(打印、插入文档时决定物理尺寸)也不随屏幕变。
        /// </summary>
        public BitmapSource GetImage()
        {
            if (_exportBitmap == null && _pixels != null)
                _exportBitmap = _pixels.ToBitmapSource(96, 96);
            return _exportBitmap;
        }

        public void ZoomToFit()
        {
            if (!_hasImage)
                return;
            _mode = ZoomMode.Fit;
            ApplyScale(FitScale);
            _scroll.UpdateLayout();
            UpdateChrome();
            _scroll.UpdateLayout();   // 滚动条可能刚被收起,再走一遍布局让视口稳定下来
        }

        public void ZoomToActual()
        {
            if (!_hasImage)
                return;
            ZoomAround(CenterAnchor(), 1, ZoomMode.Actual);
        }

        public void ApplyTheme(bool dark)
        {
            if (dark)
            {
                SetColour(_stageBrush, 0x1A, 0x1A, 0x1A);
                SetColour(_barBrush, 0x25, 0x25, 0x25);
                SetColour(_lineBrush, 0x33, 0x33, 0x33);
                SetColour(_panelBrush, 0x2B, 0x2B, 0x2B);
                SetColour(_textBrush, 0xF2, 0xF2, 0xF2);
                SetColour(_mutedBrush, 0xA6, 0xA6, 0xA6);
                SetColour(_hoverBrush, 0x3C, 0x3C, 0x3C);
                SetColour(_activeBrush, 0x40, 0x40, 0x40);
                SetColour(_activeTextBrush, 0x4C, 0xC2, 0xFF);
                SetScrollBrush("SldScrollThumb", 0x6E, 0x6E, 0x6E);
                SetScrollBrush("SldScrollThumbHover", 0x99, 0x99, 0x99);
            }
            else
            {
                SetColour(_stageBrush, 0xD4, 0xD4, 0xD4);
                SetColour(_barBrush, 0xF3, 0xF3, 0xF3);
                SetColour(_lineBrush, 0xCC, 0xCC, 0xCC);
                SetColour(_panelBrush, 0xF9, 0xF9, 0xF9);
                SetColour(_textBrush, 0x1A, 0x1A, 0x1A);
                SetColour(_mutedBrush, 0x6E, 0x6E, 0x6E);
                SetColour(_hoverBrush, 0xE2, 0xE2, 0xE2);
                SetColour(_activeBrush, 0xFF, 0xFF, 0xFF);
                SetColour(_activeTextBrush, 0x00, 0x67, 0xC0);
                SetScrollBrush("SldScrollThumb", 0x9E, 0x9E, 0x9E);
                SetScrollBrush("SldScrollThumbHover", 0x5A, 0x5A, 0x5A);
            }
            Background = _stageBrush;
            foreach (ToggleButton button in _buttons)
                RefreshButtonLook(button);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_context != null)
                _context.PropertyChanged -= OnContextPropertyChanged;
            if (_image != null)
                _image.Source = null;
            _plain = null;
            _invertedBitmap = null;
            _exportBitmap = null;
            _pixels = null;
            _document.Dispose();
        }

        // ---------------------------------------------------------------- 搭界面

        private FrameworkElement BuildStage()
        {
            _image = new Image
            {
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true,
            };
            RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);

            // 图比滚动区小时居中显示(靠 ScrollViewer 的 ContentAlignment);缩放用 LayoutTransform,
            // 它参与布局,所以放大后滚动条知道内容有多大
            _image.LayoutTransform = _scale;

            // 滚动条出不出由 UpdateScrollBars 决定,一开始先不出
            _scroll = new ScrollViewer
            {
                Content = _image,
                Margin = new Thickness(StagePadding),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Focusable = false,
                Background = _stageBrush,
                Template = ScrollViewerTemplate,
            };

            _scroll.PreviewMouseWheel += OnPreviewMouseWheel;
            _scroll.MouseLeftButtonDown += OnMouseLeftButtonDown;
            _scroll.MouseLeftButtonUp += OnMouseLeftButtonUp;
            _scroll.MouseMove += OnMouseMove;
            _scroll.SizeChanged += OnStageSizeChanged;
            Loaded += (sender, e) =>
            {
                // 挂到窗口上之后 DPI 才是所在屏幕的,和建位图时取的不一样就重建
                RebuildImage();
                if (_mode == ZoomMode.Fit)
                    ZoomToFit();
            };
            return _scroll;
        }

        private FrameworkElement BuildToolbar()
        {
            // 适应 / 1:1 两个按钮:被选中时切换模式。点了已经选中的那个(选中状态被取消)就保持现状,
            // UpdateChrome 会把勾选改回去,视图不跟着跳。
            _buttonFit = MakeToolButton(
                Strings.Get("SV_Fit", "Fit"),
                Strings.Get("SV_FitTip", "Fit the drawing to the window (double-click the drawing to switch)"),
                on =>
                {
                    if (on)
                        ZoomToFit();
                    else
                        UpdateChrome();
                });
            _buttonActual = MakeToolButton(
                "1:1",
                Strings.Get("SV_ActualSizeTip", "Show at 100%: one image pixel per screen pixel (double-click the drawing to switch)"),
                on =>
                {
                    if (on)
                        ZoomToActual();
                    else
                        UpdateChrome();
                });
            ToggleButton invert = MakeToolButton(
                Strings.Get("SV_Invert", "Invert"),
                Strings.Get("SV_InvertTip", "Invert colours: light lines on a dark background"),
                SetInverted);
            ToggleButton properties = MakeToolButton(
                Strings.Get("SV_Properties", "Properties"),
                Strings.Get("SV_PropertiesTip", "Show sheet and file properties"),
                on => SetPropertiesVisible(on, true));
            invert.IsChecked = _inverted;

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(_buttonFit);
            buttons.Children.Add(_buttonActual);
            buttons.Children.Add(invert);
            buttons.Children.Add(properties);

            _zoomText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = _textBrush };
            _sizeText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = _mutedBrush, Margin = new Thickness(8, 1, 0, 0) };
            var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            status.Children.Add(_zoomText);
            status.Children.Add(_sizeText);

            var dock = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(buttons, Dock.Right);
            dock.Children.Add(buttons);
            DockPanel.SetDock(status, Dock.Left);
            dock.Children.Add(status);

            return new Border
            {
                Height = ToolbarHeight,
                Padding = new Thickness(12, 0, 6, 0),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Background = _barBrush,
                BorderBrush = _lineBrush,
                Child = dock,
            };
        }

        /// <summary>
        /// 工具条按钮都是开关按钮,动作由选中状态的变化触发,而不是 Click。
        /// 鼠标点击、键盘空格、辅助功能和自动化客户端最终都是改 IsChecked,挂 Click 会漏掉后面几种。
        /// </summary>
        private ToggleButton MakeToolButton(string text, string tooltip, Action<bool> onToggled)
        {
            var button = new ToggleButton
            {
                Content = text,
                ToolTip = tooltip,
                Cursor = Cursors.Hand,
                Focusable = false,
                Padding = new Thickness(9, 3, 9, 3),
                MinWidth = 32,
                FontSize = 12.5,
                Template = ToolButtonTemplate,
            };
            button.Checked += (sender, e) => OnToggled(button, onToggled, true);
            button.Unchecked += (sender, e) => OnToggled(button, onToggled, false);
            button.MouseEnter += (sender, e) => RefreshButtonLook(button);
            button.MouseLeave += (sender, e) => RefreshButtonLook(button);
            _buttons.Add(button);
            return button;
        }

        private void OnToggled(ToggleButton button, Action<bool> onToggled, bool on)
        {
            RefreshButtonLook(button);
            // UpdateChrome 按当前模式回写选中状态时不触发动作
            if (!_updatingButtons)
                onToggled(on);
        }

        /// <summary>扁平方块:只有一层带圆角的边框。悬停和选中的配色在代码里改,模板不放触发器。</summary>
        private static ControlTemplate CreateToolButtonTemplate()
        {
            var border = new FrameworkElementFactory(typeof(Border), "border");
            border.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            border.SetBinding(Border.MarginProperty, new Binding("Padding") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));

            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);

            return new ControlTemplate(typeof(ToggleButton)) { VisualTree = border };
        }

        // 细滚动条(竖向那份;横向的由它替换几个属性得来)。颜色是控件资源里的画刷(见 SetScrollBrush),
        // 不依赖宿主窗口的样式资源,深浅两种主题下都是这一套样子。
        private const string ScrollBarTemplateXaml = @"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ScrollBar'>
  <Grid Background='Transparent'>
    <Track x:Name='PART_Track' Orientation='Vertical' IsDirectionReversed='True'>
      <Track.DecreaseRepeatButton>
        <RepeatButton Command='ScrollBar.PageUpCommand' Focusable='False'>
          <RepeatButton.Template>
            <ControlTemplate TargetType='RepeatButton'>
              <Rectangle Fill='Transparent' />
            </ControlTemplate>
          </RepeatButton.Template>
        </RepeatButton>
      </Track.DecreaseRepeatButton>
      <Track.Thumb>
        <Thumb MinHeight='24'>
          <Thumb.Template>
            <ControlTemplate TargetType='Thumb'>
              <Border x:Name='thumb' Background='{DynamicResource SldScrollThumb}' CornerRadius='3' Margin='2' />
              <ControlTemplate.Triggers>
                <Trigger Property='IsMouseOver' Value='True'>
                  <Setter TargetName='thumb' Property='Background' Value='{DynamicResource SldScrollThumbHover}' />
                </Trigger>
                <Trigger Property='IsDragging' Value='True'>
                  <Setter TargetName='thumb' Property='Background' Value='{DynamicResource SldScrollThumbHover}' />
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
          </Thumb.Template>
        </Thumb>
      </Track.Thumb>
      <Track.IncreaseRepeatButton>
        <RepeatButton Command='ScrollBar.PageDownCommand' Focusable='False'>
          <RepeatButton.Template>
            <ControlTemplate TargetType='RepeatButton'>
              <Rectangle Fill='Transparent' />
            </ControlTemplate>
          </RepeatButton.Template>
        </RepeatButton>
      </Track.IncreaseRepeatButton>
    </Track>
  </Grid>
</ControlTemplate>";

        private const double ScrollBarThickness = 10;

        private static ControlTemplate CreateScrollBarTemplate(bool vertical)
        {
            string xaml = ScrollBarTemplateXaml;
            if (!vertical)
            {
                xaml = xaml.Replace("Orientation='Vertical'", "Orientation='Horizontal'")
                           .Replace("IsDirectionReversed='True'", "IsDirectionReversed='False'")
                           .Replace("PageUpCommand", "PageLeftCommand")
                           .Replace("PageDownCommand", "PageRightCommand")
                           .Replace("MinHeight='24'", "MinWidth='24'");
            }
            return (ControlTemplate)XamlReader.Parse(xaml);
        }

        private static Style CreateScrollBarStyle()
        {
            var style = new Style(typeof(ScrollBar));
            // 系统主题样式给滚动条设了 17 的最小宽度,不归零的话这里设的宽度不生效
            style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0.0));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0.0));
            style.Setters.Add(new Setter(FrameworkElement.WidthProperty, ScrollBarThickness));
            style.Setters.Add(new Setter(Control.TemplateProperty, CreateScrollBarTemplate(true)));

            var horizontal = new Trigger { Property = ScrollBar.OrientationProperty, Value = Orientation.Horizontal };
            horizontal.Setters.Add(new Setter(Control.TemplateProperty, CreateScrollBarTemplate(false)));
            horizontal.Setters.Add(new Setter(FrameworkElement.WidthProperty, double.NaN));
            horizontal.Setters.Add(new Setter(FrameworkElement.HeightProperty, ScrollBarThickness));
            style.Triggers.Add(horizontal);
            return style;
        }

        // 图纸区的 ScrollViewer 模板:结构和系统默认的一样(内容 + 两个滚动条),区别只有两处:
        // 滚动条明确用上面那套样式,右下角没有那块系统颜色的方块(深色主题下很扎眼)。
        private const string ScrollViewerTemplateXaml = @"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='ScrollViewer'>
  <Grid Background='{TemplateBinding Background}'>
    <Grid.ColumnDefinitions>
      <ColumnDefinition Width='*' />
      <ColumnDefinition Width='Auto' />
    </Grid.ColumnDefinitions>
    <Grid.RowDefinitions>
      <RowDefinition Height='*' />
      <RowDefinition Height='Auto' />
    </Grid.RowDefinitions>
    <ScrollContentPresenter x:Name='PART_ScrollContentPresenter' />
    <ScrollBar x:Name='PART_VerticalScrollBar' Grid.Column='1' Style='{DynamicResource SldScrollBarStyle}'
               Orientation='Vertical' Cursor='Arrow' Minimum='0' Maximum='{TemplateBinding ScrollableHeight}'
               ViewportSize='{TemplateBinding ViewportHeight}'
               Value='{Binding VerticalOffset, Mode=OneWay, RelativeSource={RelativeSource TemplatedParent}}'
               Visibility='{TemplateBinding ComputedVerticalScrollBarVisibility}' />
    <ScrollBar x:Name='PART_HorizontalScrollBar' Grid.Row='1' Style='{DynamicResource SldScrollBarStyle}'
               Orientation='Horizontal' Cursor='Arrow' Minimum='0' Maximum='{TemplateBinding ScrollableWidth}'
               ViewportSize='{TemplateBinding ViewportWidth}'
               Value='{Binding HorizontalOffset, Mode=OneWay, RelativeSource={RelativeSource TemplatedParent}}'
               Visibility='{TemplateBinding ComputedHorizontalScrollBarVisibility}' />
  </Grid>
</ControlTemplate>";

        private static readonly Style ScrollBarStyle = CreateScrollBarStyle();

        private static readonly ControlTemplate ScrollViewerTemplate = (ControlTemplate)XamlReader.Parse(ScrollViewerTemplateXaml);

        private void RefreshButtonLook(ToggleButton button)
        {
            bool active = button.IsChecked == true;
            button.Background = active ? _activeBrush : button.IsMouseOver ? _hoverBrush : Brushes.Transparent;
            button.Foreground = active ? _activeTextBrush : _textBrush;
        }

        private Border BuildPropertiesPanel()
        {
            var stack = new StackPanel();
            DrawingMetadata m = _document.Metadata;

            stack.Children.Add(new TextBlock
            {
                Text = Strings.Get("SV_Properties", "Properties"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textBrush,
                Margin = new Thickness(0, 0, 0, 6),
            });

            AddSection(Strings.Get("SV_SectionDrawing", "Drawing"));
            AddRow(Strings.Get("SV_Paper", "Paper size"), m.PaperDescription);
            AddRow(Strings.Get("SV_Scale", "Scale"), m.SheetScale);
            AddRow(Strings.Get("SV_Sheets", "Sheets"), DescribeSheets(m));
            AddRow(Strings.Get("SV_Models", "References"), m.ReferencedModels.ToArray());
            if (m.ViewCount > 0)
                AddRow(Strings.Get("SV_Views", "Views"), Strings.Format("SV_ViewCount", "{0} views", m.ViewCount));
            AddRow(Strings.Get("SV_Preview", "Preview"), Strings.Get("SV_EmbeddedPreview", "Embedded image saved by SOLIDWORKS"));

            AddSection(Strings.Get("SV_SectionFile", "File"));
            AddRow(Strings.Get("SV_SavedBy", "Last saved by"), m.SavedBy);
            AddRow(Strings.Get("SV_Modified", "Modified"), m.ModifiedLocalText);
            AddRow(Strings.Get("SV_Created", "Created"), FormatLocal(m.CreatedUtc));
            AddRow(Strings.Get("SV_FileSize", "Size"), FormatFileSize(_filePath));

            if (m.Properties.Count > 0)
            {
                AddSection(Strings.Get("SV_CustomProperties", "Custom properties"));
                foreach (KeyValuePair<string, string> p in m.Properties)
                    AddProperty(p.Key, p.Value);
            }

            // 属性多到一屏放不下时可以滚动;滚动条和图纸区是同一套细的
            var scroll = new ScrollViewer
            {
                Content = stack,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(14, 10, 12, 10),
                Template = ScrollViewerTemplate,
            };
            var panel = new Border
            {
                Width = PanelWidth,
                Margin = new Thickness(0, StagePadding, StagePadding, StagePadding),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Background = _panelBrush,
                BorderBrush = _lineBrush,
                Child = scroll,
                Visibility = Visibility.Collapsed,
            };
            Grid.SetColumn(panel, 1);
            return panel;

            void AddSection(string title)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = title,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _mutedBrush,
                    Margin = new Thickness(0, 12, 0, 2),
                });
            }

            void AddRow(string label, params string[] lines)
            {
                if (lines == null || lines.Length == 0)
                    return;
                var shown = new List<string>();
                foreach (string line in lines)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        shown.Add(line.Trim());
                }
                if (shown.Count == 0)
                    return;

                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
                row.ColumnDefinitions.Add(new ColumnDefinition());

                var caption = new TextBlock { Text = label, FontSize = 12, Foreground = _mutedBrush, Margin = new Thickness(0, 0, 8, 0), TextWrapping = TextWrapping.Wrap };
                row.Children.Add(caption);

                var cell = new StackPanel();
                foreach (string line in shown)
                    cell.Children.Add(new TextBlock { Text = line, FontSize = 12, Foreground = _textBrush, TextWrapping = TextWrapping.Wrap });
                Grid.SetColumn(cell, 1);
                row.Children.Add(cell);

                stack.Children.Add(row);
            }

            // 自定义属性的名字可能很长,不放进定宽的标签列,而是和值写成一段,按词自然换行
            void AddProperty(string name, string value)
            {
                var block = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
                block.Inlines.Add(new Run(name) { Foreground = _mutedBrush });
                block.Inlines.Add(new Run("  "));
                block.Inlines.Add(new Run(value.Trim()) { Foreground = _textBrush });
                stack.Children.Add(block);
            }
        }

        /// <summary>图纸行:第一行是张数,后面每行一个图纸名。什么都读不出来时返回空数组。</summary>
        private static string[] DescribeSheets(DrawingMetadata m)
        {
            int total = m.SheetTotal;
            var lines = new List<string>();
            if (total > 0 || m.SheetNames.Count > 0)
                lines.Add(Strings.Format("SV_SheetCount", "{0} sheet(s)", Math.Max(total, 1)));
            lines.AddRange(m.SheetNames);
            return lines.ToArray();
        }

        private static string FormatLocal(DateTime? utc)
        {
            return utc.HasValue ? utc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) : null;
        }

        private static string FormatFileSize(string path)
        {
            try
            {
                long bytes = new System.IO.FileInfo(path).Length;
                string[] units = { "B", "KB", "MB", "GB" };
                double value = bytes;
                int unit = 0;
                while (value >= 1024 && unit < units.Length - 1)
                {
                    value /= 1024;
                    unit++;
                }
                return unit == 0 ? bytes.ToString(CultureInfo.InvariantCulture) + " B"
                    : value.ToString("0.#", CultureInfo.InvariantCulture) + " " + units[unit];
            }
            catch (Exception)
            {
                return null;
            }
        }

        private FrameworkElement BuildErrorMessage()
        {
            string reason;
            string hint = null;
            switch (_document.Error)
            {
                case DrawingError.NotDrawing:
                    reason = Strings.Get("SV_ErrNotDrawing", "This is not a SOLIDWORKS drawing, or the file is damaged.");
                    break;
                case DrawingError.NoPreview:
                    reason = Strings.Get("SV_ErrNoPreview", "This drawing contains no preview image.");
                    hint = Strings.Get("SV_ErrNoPreviewHint", "Open it in SOLIDWORKS and save it again. The preview image is generated when the drawing is saved.");
                    break;
                case DrawingError.NotFound:
                    reason = Strings.Get("SV_ErrNotFound", "The file does not exist or has been moved.");
                    break;
                case DrawingError.AccessDenied:
                    reason = Strings.Get("SV_ErrAccessDenied", "Access to this file is denied.");
                    break;
                case DrawingError.ReadFailed:
                    reason = Strings.Get("SV_ErrReadFailed", "The file could not be read.") + " " + _document.ErrorDetail;
                    break;
                default:
                    reason = Strings.Get("SV_ErrParseFailed", "The file could not be interpreted.") + " " + _document.ErrorDetail;
                    break;
            }

            var panel = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 440,
                Margin = new Thickness(28),
            };
            panel.Children.Add(new TextBlock
            {
                Text = Strings.Get("SV_CannotPreview", "This drawing can't be previewed"),
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = _textBrush,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            });
            panel.Children.Add(new TextBlock
            {
                Text = reason.Trim(),
                FontSize = 13,
                Foreground = _mutedBrush,
                Margin = new Thickness(0, 10, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            });
            if (!string.IsNullOrEmpty(hint))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = hint,
                    FontSize = 12,
                    Foreground = _mutedBrush,
                    Margin = new Thickness(0, 16, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                });
            }
            return panel;
        }

        // ---------------------------------------------------------------- 图像与缩放

        /// <summary>按当前裁剪、反色设置和所在屏幕的 DPI 生成显示用的位图。</summary>
        private void RebuildImage()
        {
            if (!_hasImage)
                return;

            DpiScale dpi = CurrentDpi();
            _pixels = _document.Preview.Crop(_document.CropRect);
            _plain = _pixels.ToBitmapSource(dpi.PixelsPerInchX, dpi.PixelsPerInchY);
            _invertedBitmap = null;
            _exportBitmap = null;
            ShowImage();
            _sizeText.Text = _pixels.Width.ToString(CultureInfo.InvariantCulture) + " × "
                             + _pixels.Height.ToString(CultureInfo.InvariantCulture);
        }

        private void ShowImage()
        {
            if (_inverted)
            {
                if (_invertedBitmap == null)
                    _invertedBitmap = _pixels.Inverted().ToBitmapSource(_plain.DpiX, _plain.DpiY);
                _image.Source = _invertedBitmap;
            }
            else
            {
                _image.Source = _plain;
            }
        }

        internal void SetInverted(bool inverted)
        {
            if (!_hasImage || _inverted == inverted)
                return;
            _inverted = inverted;
            ShowImage();
            SetSetting("InvertImage", inverted);
        }

        /// <param name="remember">是不是用户点的;是的话把选择记下来,下次打开沿用。</param>
        internal void SetPropertiesVisible(bool visible, bool remember)
        {
            _propertiesPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (remember)
                SetSetting("ShowProperties", visible);
        }

        private double SourceWidth => _image.Source != null ? _image.Source.Width : 0;
        private double SourceHeight => _image.Source != null ? _image.Source.Height : 0;

        /// <summary>
        /// 刚好放进滚动区的缩放比例(位图的 Width/Height 已经是 DIP)。
        /// 按滚动区的整个大小算,而不是按视口(ViewportWidth):适应模式下不该有滚动条,而滚动条收起之前
        /// 视口会小一圈,按视口算出来图会缩得过小。做法与 QuickLook 官方图片插件一致。
        /// </summary>
        private double FitScale
        {
            get
            {
                if (_image.Source == null || _scroll.ActualWidth <= 0 || _scroll.ActualHeight <= 0)
                    return 1;
                double fit = Math.Min(_scroll.ActualWidth / _image.Source.Width, _scroll.ActualHeight / _image.Source.Height);
                // 窗口按图的尺寸打开时,这里算出来常比 1 大零点几个百分点(像素取整)。差别看不出来,
                // 但位图会被重新采样,线条发糊;所以 1:1 放得下(比例不超过 1.01)时一律按 1:1 显示
                if (fit > 1 && fit < 1.01)
                    return 1;
                return ClampZoom(fit);
            }
        }

        private Point CenterAnchor()
        {
            return new Point(_scroll.ViewportWidth / 2, _scroll.ViewportHeight / 2);
        }

        private static double ClampZoom(double zoom)
        {
            return Math.Max(MinZoom, Math.Min(MaxZoom, zoom));
        }

        private void ApplyScale(double zoom)
        {
            _scale.ScaleX = zoom;
            _scale.ScaleY = zoom;
            _scroll.ScrollToHorizontalOffset(0);
            _scroll.ScrollToVerticalOffset(0);
        }

        /// <summary>把缩放改成 target 并进入 mode,让 anchor(相对滚动区左上角)所指的图像点原地不动。</summary>
        internal void ZoomAround(Point anchor, double target, ZoomMode mode)
        {
            target = ClampZoom(target);
            Point fixedImagePoint = _scroll.TranslatePoint(anchor, _image);

            _mode = mode;
            ApplyScale(target);
            UpdateScrollBars();      // 滚动条出没会改变视口,要在算新的滚动偏移之前定下来
            _scroll.UpdateLayout();

            // 滚动偏移归零后,刚才那个图像点落在了 here;把它推回 anchor
            Point here = _image.TranslatePoint(fixedImagePoint, _scroll);
            _scroll.ScrollToHorizontalOffset(here.X - anchor.X);
            _scroll.ScrollToVerticalOffset(here.Y - anchor.Y);
            _scroll.UpdateLayout();
            UpdateChrome();
        }

        /// <summary>
        /// 滚动条出不出由这里决定,不交给 ScrollViewer 的 Auto:窗口缩小的时候有一帧过渡布局里内容显得偏大,
        /// Auto 滚动条会立刻弹出;弹出后视口变小,本来放得下的图变得放不下,滚动条就再也收不回去了。
        /// 判断用的是滚动区的整个大小,与滚动条当前的状态无关。返回图现在能不能滚动。
        /// </summary>
        private bool UpdateScrollBars()
        {
            bool scrollable = SourceWidth * _scale.ScaleX > _scroll.ActualWidth + 0.5
                              || SourceHeight * _scale.ScaleY > _scroll.ActualHeight + 0.5;
            ScrollBarVisibility visibility = scrollable ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            if (_scroll.HorizontalScrollBarVisibility != visibility)
            {
                _scroll.HorizontalScrollBarVisibility = visibility;
                _scroll.VerticalScrollBarVisibility = visibility;
            }
            return scrollable;
        }

        private void UpdateChrome()
        {
            if (!_hasImage)
                return;
            _zoomText.Text = Math.Round(_scale.ScaleX * 100).ToString(CultureInfo.InvariantCulture) + "%";

            // 按钮的选中状态跟着模式走;这是代码回写,不该再触发按钮的动作
            _updatingButtons = true;
            try
            {
                _buttonFit.IsChecked = _mode == ZoomMode.Fit;
                _buttonActual.IsChecked = _mode == ZoomMode.Actual;
            }
            finally
            {
                _updatingButtons = false;
            }

            _scroll.Cursor = UpdateScrollBars() ? Cursors.ScrollAll : Cursors.Arrow;
        }

        // ---------------------------------------------------------------- 鼠标交互

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!_hasImage)
                return;
            e.Handled = true;

            Point anchor = e.GetPosition(_scroll);
            double current = _scale.ScaleX;
            double target = current * Math.Exp(e.Delta / 120.0 * ZoomExponent);
            double fit = FitScale;

            // 跨过"适应窗口"和"100%"这两档时先停在上面,再滚一格才继续
            if (current < fit && target > fit || current > fit && target < fit)
            {
                ZoomToFit();
            }
            else if (current < 1 && target > 1 || current > 1 && target < 1)
            {
                ZoomAround(anchor, 1, ZoomMode.Actual);
            }
            else
            {
                ZoomAround(anchor, target, ZoomMode.Manual);
            }
        }

        private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 双击在这里自己认(ClickCount),不挂 MouseDoubleClick:第一下按下已经被标成 Handled
            if (e.ClickCount == 2)
            {
                _dragOrigin = null;
                if (_mode == ZoomMode.Fit)
                    ZoomToActual();
                else
                    ZoomToFit();
                e.Handled = true;
                return;
            }

            // 记下"鼠标位置 + 当时的滚动偏移",之后拖动时两者相减就是新的偏移
            Point p = e.GetPosition(_scroll);
            _dragOrigin = new Point(p.X + _scroll.HorizontalOffset, p.Y + _scroll.VerticalOffset);
            _scroll.CaptureMouse();
            e.Handled = true;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragOrigin.HasValue)
                return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _dragOrigin = null;
                return;
            }
            Point p = e.GetPosition(_scroll);
            _scroll.ScrollToHorizontalOffset(_dragOrigin.Value.X - p.X);
            _scroll.ScrollToVerticalOffset(_dragOrigin.Value.Y - p.Y);
        }

        private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragOrigin.HasValue)
                return;
            _dragOrigin = null;
            _scroll.ReleaseMouseCapture();
            e.Handled = true;
        }

        private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_mode == ZoomMode.Fit)
                ZoomToFit();
            else
                UpdateChrome();   // 窗口大小变了,滚动条该出该收重新判断
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);

            // 窗口被挪到了缩放比例不同的屏幕上:位图要按新 DPI 重建,1:1 才还是像素对像素
            RebuildImage();
            if (_mode == ZoomMode.Fit)
                ZoomToFit();
            else
                UpdateChrome();
        }

        // ---------------------------------------------------------------- 主题、设置与 DPI

        private bool IsDarkTheme()
        {
            Themes theme = Themes.None;
            if (_context != null)
                theme = _context.Theme;
            if (theme != Themes.None)
                return theme == Themes.Dark;

            try
            {
                return OSThemeHelper.AppsUseDarkTheme();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void OnContextPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "Theme")
                ApplyTheme(IsDarkTheme());
        }

        private static void SetColour(SolidColorBrush brush, byte r, byte g, byte b)
        {
            brush.Color = Color.FromRgb(r, g, b);
        }

        /// <summary>
        /// 滚动条模板是通过 DynamicResource 取画刷的,而模板里取到的 Freezable 会被 WPF 冻结,改不了颜色。
        /// 所以滚动条不共用上面那几把画刷,切主题时换成新的放回资源,引用它的地方自动跟着换。
        /// </summary>
        private void SetScrollBrush(string key, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            Resources[key] = brush;
        }

        private DpiScale CurrentDpi()
        {
            try
            {
                return VisualTreeHelper.GetDpi(_image);
            }
            catch (Exception)
            {
                return new DpiScale(1, 1);
            }
        }

        /// <summary>
        /// 估算控件所在屏幕的 DPI 比例(96 → 1,120 → 1.25)。用的是 QuickLook 给窗口定位时同一套换算,
        /// 所以窗口内容区的尺寸和图片对得上。
        /// </summary>
        private double SystemDpiFactor()
        {
            try
            {
                return DisplayDeviceHelper.GetCurrentScaleFactor().Horizontal;
            }
            catch (Exception)
            {
                return 1;
            }
        }

        internal static bool SettingsEnabled = true;

        private static bool GetSetting(string key, bool fallback)
        {
            if (!SettingsEnabled)
                return fallback;
            try
            {
                return SettingHelper.Get(key, fallback, SettingFolder);
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        private static void SetSetting(string key, bool value)
        {
            if (!SettingsEnabled)
                return;
            try
            {
                SettingHelper.Set(key, value, SettingFolder);
            }
            catch (Exception)
            {
                // 设置存不下不影响本次使用
            }
        }

        // ---------------------------------------------------------------- 供冒烟测试读取的状态

        internal DpiScale Dpi => CurrentDpi();

        internal double BitmapDpiX => _plain != null ? _plain.DpiX : 0;

        internal double ViewportWidth => _scroll.ViewportWidth;

        internal double ViewportHeight => _scroll.ViewportHeight;

        /// <summary>滚动区的整个大小(含滚动条占的位置)。</summary>
        internal double StageWidth => _scroll.ActualWidth;

        internal double StageHeight => _scroll.ActualHeight;

        internal double HorizontalOffset => _scroll.HorizontalOffset;

        internal double VerticalOffset => _scroll.VerticalOffset;

        internal bool IsFitMode => _mode == ZoomMode.Fit;

        internal bool IsActualMode => _mode == ZoomMode.Actual;

        /// <summary>滚动区里某个点落在图像的哪个位置(未缩放的图像坐标,单位 DIP)。</summary>
        internal Point ViewportToImage(Point viewportPoint)
        {
            return _scroll.TranslatePoint(viewportPoint, _image);
        }

        /// <summary>图在窗口里的实际显示尺寸(DIP)。</summary>
        internal Size RenderedImageSize => new Size(SourceWidth * _scale.ScaleX, SourceHeight * _scale.ScaleY);

        /// <summary>当前显示的位图(反色时是取反后的那份)。</summary>
        internal BitmapSource CurrentSource => (BitmapSource)_image.Source;

        // ---------------------------------------------------------------- 仅供冒烟测试

        internal bool FitButtonChecked => _buttonFit.IsChecked == true;

        internal bool ActualButtonChecked => _buttonActual.IsChecked == true;

        /// <summary>从滚动区发一格滚轮事件(Delta = 120 是一格),走真实的滚轮处理路径。</summary>
        internal void SimulateWheel(int delta)
        {
            var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            _scroll.RaiseEvent(args);
        }

        /// <summary>
        /// 像自动化客户端那样切换工具条按钮:只改选中状态,不经过鼠标点击。
        /// 找不到按钮时返回 false。
        /// </summary>
        internal bool SimulateToggle(string text)
        {
            foreach (ToggleButton button in _buttons)
            {
                if ((button.Content as string) == text)
                {
                    button.IsChecked = button.IsChecked != true;
                    return true;
                }
            }
            return false;
        }
    }
}
