using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MoviePilot_V3.Services;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MessageBox = System.Windows.MessageBox;
using Orientation = System.Windows.Controls.Orientation;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace MoviePilot_V3.WpfUi
{
    /// <summary>
    /// 现代化面板主窗口（WPF，纯代码构建，不依赖 XAML 编译）。
    /// 与旧的 WinForms 面板共用同一套 Services 层：状态轮询走 ProcessProbe 快通道（毫秒以内），
    /// 日志走批量队列 + 虚拟化列表（不再逐行重绘），界面由 GPU 合成、按 DPI 自适应。
    /// </summary>
    public sealed class ModernShell : Window
    {
        // ---------- 配色（深色，单色系 + 一个蓝色强调色） ----------
        private static readonly Color Bg = Color.FromRgb(0x0B, 0x0E, 0x14);
        private static readonly Color SideBg = Color.FromRgb(0x0F, 0x13, 0x1A);
        private static readonly Color CardBg = Color.FromRgb(0x14, 0x19, 0x22);
        private static readonly Color CardBorder = Color.FromRgb(0x20, 0x2A, 0x38);
        private static readonly Color InsetBg = Color.FromRgb(0x0D, 0x13, 0x1C);
        private static readonly Color HoverBg = Color.FromRgb(0x1B, 0x25, 0x35);
        private static readonly Color TextMain = Color.FromRgb(0xE8, 0xEF, 0xF9);
        private static readonly Color TextMuted = Color.FromRgb(0x8B, 0x98, 0xAB);
        private static readonly Color Accent = Color.FromRgb(0x4C, 0x8D, 0xFF);
        private static readonly Color Green = Color.FromRgb(0x2B, 0xD9, 0x7C);
        private static readonly Color Amber = Color.FromRgb(0xF5, 0xA5, 0x24);
        private static readonly Color Red = Color.FromRgb(0xFF, 0x5C, 0x5C);

        private static SolidColorBrush B(Color c)
        {
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static readonly SolidColorBrush BgBrush = B(Bg);
        private static readonly SolidColorBrush SideBrush = B(SideBg);
        private static readonly SolidColorBrush CardBrush = B(CardBg);
        private static readonly SolidColorBrush CardLineBrush = B(CardBorder);
        private static readonly SolidColorBrush InsetBrush = B(InsetBg);
        private static readonly SolidColorBrush HoverBrush = B(HoverBg);
        private static readonly SolidColorBrush TextBrush = B(TextMain);
        private static readonly SolidColorBrush MutedBrush = B(TextMuted);
        private static readonly SolidColorBrush AccentBrush = B(Accent);
        private static readonly SolidColorBrush GreenBrush = B(Green);
        private static readonly SolidColorBrush AmberBrush = B(Amber);
        private static readonly SolidColorBrush RedBrush = B(Red);

        private const string UiFont = "Microsoft YaHei UI";
        private const string MonoFont = "Cascadia Mono, Consolas, Microsoft YaHei UI";

        // ---------- 运行状态 ----------
        private readonly ObservableCollection<LogEntry> logEntries = new ObservableCollection<LogEntry>();
        private readonly ConcurrentQueue<LogEntry> logQueue = new ConcurrentQueue<LogEntry>();
        private const int MaxLogEntries = 5000;

        private DispatcherTimer logFlushTimer;
        private DispatcherTimer statusTimer;
        private DispatcherTimer autoUpdateTimer;
        private bool statusQuerying;

        private bool busy;

        private ListBox logList;
        private Border nginxCard;
        private Border pythonCard;
        private TextBlock nginxState;
        private TextBlock pythonState;
        private Border nginxPill;
        private Border pythonPill;
        private System.Windows.Shapes.Ellipse nginxDot;
        private System.Windows.Shapes.Ellipse pythonDot;
        private TextBlock nginxDetail;
        private TextBlock pythonDetail;
        private TextBlock footerLeft;
        private TextBlock footerRight;
        private TextBlock subtitle;
        private Border logCard;
        private Button startBtn;
        private Button stopBtn;
        private Button restartBtn;
        private Button upgradeBtn;
        private CheckBox autoScrollBox;
        private TextBlock logEmptyHint;

        private System.Windows.Forms.NotifyIcon tray;
        private System.Drawing.Icon windowIcon;
        private System.Drawing.Icon trayIcon;
        private bool shotMode;
        private bool reallyExit;
        private DateTime lastAutoUpdateCheck = DateTime.MinValue;

        public ModernShell()
        {
            Title = "MoviePilot 控制台";
            Width = 1240;
            Height = 820;
            MinWidth = 1040;
            MinHeight = 680;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = BgBrush;
            FontFamily = new FontFamily(UiFont);
            FontSize = 13;
            Foreground = TextBrush;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);

            try
            {
                windowIcon = AppConfig.GetAppIcon();
                if (windowIcon != null)
                {
                    Icon = Imaging.CreateBitmapSourceFromHIcon(windowIcon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                }
            }
            catch
            {
                // 图标缺失不影响启动
            }

            Content = BuildLayout();
            Loaded += OnLoaded;
            Closing += OnClosing;
            Closed += OnClosed;
        }

        // ================= 布局 =================

        private UIElement BuildLayout()
        {
            Grid root = new Grid { Background = BgBrush };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            root.Children.Add(BuildHeader());
            UIElement body = BuildBody();
            Grid.SetRow(body, 1);
            root.Children.Add(body);
            UIElement footer = BuildFooter();
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);
            return root;
        }

        private UIElement BuildHeader()
        {
            Border bar = new Border
            {
                Background = SideBrush,
                BorderBrush = CardLineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(22, 14, 22, 14)
            };

            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 品牌块：渐变圆角方块 + 名称
            StackPanel brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Border logo = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(9),
                Background = new LinearGradientBrush(Accent, Color.FromRgb(0x6E, 0xE7, 0xF9), 45)
            };
            logo.Child = new TextBlock
            {
                Text = "MP",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            brand.Children.Add(logo);
            StackPanel nameStack = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock { Text = "MoviePilot 控制台", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = TextBrush });
            subtitle = new TextBlock { Text = "正在读取运行版本…", FontSize = 11.5, Foreground = MutedBrush, Margin = new Thickness(0, 2, 0, 0) };
            nameStack.Children.Add(subtitle);
            brand.Children.Add(nameStack);
            g.Children.Add(brand);

            // 右侧操作按钮
            StackPanel actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            startBtn = ChromeButton("启动服务", true, (s, e) => RunServices("start"));
            stopBtn = ChromeButton("停止", false, (s, e) => RunServices("stop"));
            restartBtn = ChromeButton("重启", false, (s, e) => RunServices("restart"));
            upgradeBtn = ChromeButton("升级 MP", false, (s, e) => RunUpgrade());
            actions.Children.Add(startBtn);
            actions.Children.Add(WithMargin(stopBtn, 8, 0, 0, 0));
            actions.Children.Add(WithMargin(restartBtn, 8, 0, 0, 0));
            actions.Children.Add(WithMargin(upgradeBtn, 8, 0, 0, 0));
            Grid.SetColumn(actions, 2);
            g.Children.Add(actions);

            bar.Child = g;

            // 顶部 2 像素渐变线：把标题栏和内容区分开，比整块纯色更精神
            Grid headerStack = new Grid();
            headerStack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2) });
            headerStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Border accentLine = new Border
            {
                Background = new LinearGradientBrush(Accent, Color.FromRgb(0x6E, 0xE7, 0xF9), 0)
                {
                    StartPoint = new System.Windows.Point(0, 0),
                    EndPoint = new System.Windows.Point(1, 0)
                }
            };
            headerStack.Children.Add(accentLine);
            Grid.SetRow(bar, 1);
            headerStack.Children.Add(bar);
            return headerStack;
        }

        private UIElement BuildBody()
        {
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(226) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            g.Children.Add(BuildSidebar());

            Grid main = new Grid { Margin = new Thickness(22, 20, 22, 14), Background = BgBrush };
            main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 三张状态卡用等宽列铺满，避免宽屏下右侧留白。
            Grid cards = new Grid();
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            nginxCard = StatusCard("N", Accent, "Nginx", "反向代理 · 前端静态资源", out nginxState, out nginxPill, out nginxDot, out nginxDetail);
            pythonCard = StatusCard("P", Green, "Python 后端", "MoviePilot · 应用接口", out pythonState, out pythonPill, out pythonDot, out pythonDetail);
            Border infoCard = InfoCard();
            Grid.SetColumn(nginxCard, 0);
            Grid.SetColumn(pythonCard, 2);
            Grid.SetColumn(infoCard, 4);
            cards.Children.Add(nginxCard);
            cards.Children.Add(pythonCard);
            cards.Children.Add(infoCard);
            main.Children.Add(cards);

            logCard = BuildLogCard();
            Grid.SetRow(logCard, 1);
            main.Children.Add(logCard);

            Grid.SetColumn(main, 1);
            g.Children.Add(main);
            return g;
        }

        private UIElement BuildSidebar()
        {
            Border side = new Border { Background = SideBrush, BorderBrush = CardLineBrush, BorderThickness = new Thickness(0, 0, 1, 0) };
            StackPanel stack = new StackPanel { Margin = new Thickness(16, 18, 16, 18) };

            stack.Children.Add(SideLabel("快捷操作"));
            stack.Children.Add(SideAction("打开 MoviePilot 首页", () => OpenUrl(AppConfig.SITE_URL)));
            stack.Children.Add(SideAction("打开程序目录", () => OpenPath(AppConfig.BASE_DIR)));
            stack.Children.Add(SideAction("打开后端日志目录", () => OpenPath(AppConfig.MP_LOG_DIR)));
            stack.Children.Add(SideAction("设置…", OpenSettings));
            stack.Children.Add(new Border { Height = 1, Background = CardLineBrush, Margin = new Thickness(2, 12, 2, 12) });

            stack.Children.Add(SideLabel("运行信息"));
            stack.Children.Add(InfoRow("版本", AppSettings.Current.RunVersion));
            stack.Children.Add(InfoRow("Nginx 端口", AppSettings.Current.NginxPort.ToString()));
            stack.Children.Add(InfoRow("后端端口", AppSettings.Current.BackendPort.ToString()));
            stack.Children.Add(InfoRow("状态间隔", AppSettings.Current.StatusMonitorSec + " 秒"));
            stack.Children.Add(InfoRow("定时升级", AppSettings.Current.AutoUpdatePeriodic
                ? "每 " + AppSettings.Current.AutoUpdateIntervalMinutes + " 分钟"
                : "已关闭"));

            Border hint = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x1A, Accent.R, Accent.G, Accent.B)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 14, 0, 0)
            };
            hint.Child = new TextBlock
            {
                Text = "命令行也可以用：MoviePilot-V3.exe -c start | stop | restart | autoupdate | selftest",
                FontSize = 11,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17
            };
            stack.Children.Add(hint);

            side.Child = stack;
            return side;
        }

        private UIElement BuildFooter()
        {
            Border bar = new Border
            {
                Background = SideBrush,
                BorderBrush = CardLineBrush,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(20, 8, 20, 8)
            };
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footerLeft = new TextBlock { Text = AppConfig.BASE_DIR, FontSize = 11, Foreground = MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis };
            footerRight = new TextBlock { Text = "就绪", FontSize = 11, Foreground = MutedBrush };
            g.Children.Add(footerLeft);
            Grid.SetColumn(footerRight, 1);
            g.Children.Add(footerRight);
            bar.Child = g;
            return bar;
        }

        private Border StatusCard(string glyph, Color glyphColor, string name, string sub,
            out TextBlock state, out Border pill, out System.Windows.Shapes.Ellipse dot, out TextBlock detail)
        {
            Border card = new Border
            {
                Background = CardBrush,
                BorderBrush = CardLineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(18, 16, 18, 16),
                MinHeight = 138
            };
            StackPanel s = new StackPanel();

            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Border badge = new Border
            {
                Width = 38,
                Height = 38,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(Color.FromArgb(0x1C, glyphColor.R, glyphColor.G, glyphColor.B))
            };
            badge.Child = new TextBlock
            {
                Text = glyph,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(glyphColor),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            head.Children.Add(badge);

            StackPanel titleStack = new StackPanel { Margin = new Thickness(12, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock { Text = name, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush });
            titleStack.Children.Add(new TextBlock { Text = sub, FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 3, 0, 0) });
            Grid.SetColumn(titleStack, 1);
            head.Children.Add(titleStack);

            pill = new Border
            {
                CornerRadius = new CornerRadius(99),
                Padding = new Thickness(10, 5, 10, 5),
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Color.FromArgb(0x18, TextMuted.R, TextMuted.G, TextMuted.B))
            };
            StackPanel pillContent = new StackPanel { Orientation = Orientation.Horizontal };
            dot = new System.Windows.Shapes.Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = MutedBrush,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            state = new TextBlock { Text = "检测中", FontSize = 11, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center };
            pillContent.Children.Add(dot);
            pillContent.Children.Add(state);
            pill.Child = pillContent;
            Grid.SetColumn(pill, 2);
            head.Children.Add(pill);
            s.Children.Add(head);

            Border divider = new Border
            {
                Height = 1,
                Background = CardLineBrush,
                Margin = new Thickness(0, 14, 0, 11)
            };
            s.Children.Add(divider);

            detail = new TextBlock
            {
                Text = "—",
                FontSize = 11.5,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap
            };
            s.Children.Add(detail);
            card.Child = s;
            return card;
        }

        private Border InfoCard()
        {
            Border card = new Border
            {
                Background = CardBrush,
                BorderBrush = CardLineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(18, 16, 18, 16),
                MinHeight = 138
            };
            StackPanel s = new StackPanel();
            s.Children.Add(new TextBlock { Text = "加速与自动化", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush });
            s.Children.Add(new TextBlock
            {
                Text = "镜像从配置读取，可在设置里测速后选择。",
                FontSize = 11,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
            Border divider = new Border
            {
                Height = 1,
                Background = CardLineBrush,
                Margin = new Thickness(0, 14, 0, 9)
            };
            s.Children.Add(divider);
            s.Children.Add(InfoRow("GitHub 加速", MirrorService.DescribeGithubMirror(AppSettings.Current.GithubMirror)));
            s.Children.Add(InfoRow("Python 包源", MirrorService.DescribePackageMirror(AppSettings.Current.PypiMirror)));
            s.Children.Add(InfoRow("定时升级", AppSettings.Current.AutoUpdatePeriodic
                ? "每 " + AppSettings.Current.AutoUpdateIntervalMinutes + " 分钟"
                : "已关闭"));
            card.Child = s;
            return card;
        }

        private Border BuildLogCard()
        {
            Border card = new Border
            {
                Background = CardBrush,
                BorderBrush = CardLineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Margin = new Thickness(0, 14, 0, 0)
            };

            Grid g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Grid head = new Grid { Margin = new Thickness(18, 15, 14, 11) };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(new TextBlock { Text = "运行日志", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush });
            title.Children.Add(new TextBlock { Text = "命令行模式与后台输出都会汇总到这里", FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(10, 3, 0, 0) });
            head.Children.Add(title);

            StackPanel tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            autoScrollBox = FlatCheckBox("自动滚动");
            autoScrollBox.IsChecked = true;
            autoScrollBox.Margin = new Thickness(0, 0, 12, 0);
            tools.Children.Add(autoScrollBox);
            tools.Children.Add(SmallButton("打开日志目录", () => OpenPath(AppConfig.LOGS_DIR)));
            tools.Children.Add(WithMargin(SmallButton("复制", CopyLog), 8, 0, 0, 0));
            tools.Children.Add(WithMargin(SmallButton("清空", () =>
            {
                logEntries.Clear();
                UpdateLogEmptyHint();
            }), 8, 0, 0, 0));
            Grid.SetColumn(tools, 1);
            head.Children.Add(tools);
            g.Children.Add(head);

            Border logSurface = new Border
            {
                Background = InsetBrush,
                BorderBrush = B(Color.FromRgb(0x1A, 0x23, 0x30)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Margin = new Thickness(14, 0, 14, 14)
            };
            Grid surfaceGrid = new Grid();

            logList = new ListBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 10, 12, 10),
                Foreground = TextBrush,
                ItemsSource = logEntries,
                ItemTemplate = BuildLogTemplate(),
                ItemContainerStyle = BuildLogItemStyle()
            };
            VirtualizingPanel.SetIsVirtualizing(logList, true);
            VirtualizingPanel.SetVirtualizationMode(logList, VirtualizationMode.Recycling);
            ScrollViewer.SetCanContentScroll(logList, true);
            surfaceGrid.Children.Add(logList);

            // 空态提示：没有日志时不至于留一大片纯黑
            logEmptyHint = new TextBlock
            {
                Text = "暂无日志。启动服务、升级或执行命令行命令后，输出会实时汇总到这里。",
                FontSize = 12,
                Foreground = MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420,
                IsHitTestVisible = false
            };
            surfaceGrid.Children.Add(logEmptyHint);

            logSurface.Child = surfaceGrid;
            Grid.SetRow(logSurface, 1);
            g.Children.Add(logSurface);

            card.Child = g;
            return card;
        }

        private static CheckBox FlatCheckBox(string text)
        {
            CheckBox box = new CheckBox
            {
                Content = text,
                Foreground = MutedBrush,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = System.Windows.Input.Cursors.Hand
            };

            FrameworkElementFactory root = new FrameworkElementFactory(typeof(StackPanel));
            root.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            root.SetValue(System.Windows.Controls.Control.BackgroundProperty, Brushes.Transparent);

            FrameworkElementFactory bullet = new FrameworkElementFactory(typeof(Border));
            bullet.Name = "bullet";
            bullet.SetValue(Border.WidthProperty, 16.0);
            bullet.SetValue(Border.HeightProperty, 16.0);
            bullet.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            bullet.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            bullet.SetValue(Border.BorderBrushProperty, B(Color.FromRgb(0x3A, 0x47, 0x5A)));
            bullet.SetValue(Border.BackgroundProperty, B(Color.FromRgb(0x15, 0x1D, 0x29)));
            bullet.SetValue(Border.VerticalAlignmentProperty, VerticalAlignment.Center);

            FrameworkElementFactory check = new FrameworkElementFactory(typeof(TextBlock));
            check.Name = "check";
            check.SetValue(TextBlock.TextProperty, "✓");
            check.SetValue(TextBlock.FontSizeProperty, 11.0);
            check.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
            check.SetValue(TextBlock.ForegroundProperty, Brushes.White);
            check.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            check.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
            check.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            bullet.AppendChild(check);

            FrameworkElementFactory content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(ContentPresenter.MarginProperty, new Thickness(8, 0, 0, 0));
            content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);

            root.AppendChild(bullet);
            root.AppendChild(content);

            ControlTemplate template = new ControlTemplate(typeof(CheckBox)) { VisualTree = root };
            Trigger checkedTrigger = new Trigger
            {
                Property = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                Value = true
            };
            checkedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, AccentBrush, "bullet"));
            checkedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, AccentBrush, "bullet"));
            checkedTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "check"));
            template.Triggers.Add(checkedTrigger);

            Trigger hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, B(Color.FromRgb(0x5B, 0x8D, 0xF2)), "bullet"));
            template.Triggers.Add(hoverTrigger);

            box.Template = template;
            return box;
        }

        private static DataTemplate BuildLogTemplate()
        {
            FrameworkElementFactory text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding("Text"));
            text.SetBinding(TextBlock.ForegroundProperty, new Binding("Level") { Converter = LogLevelBrushConverter.Instance });
            text.SetValue(TextBlock.FontFamilyProperty, new FontFamily(MonoFont));
            text.SetValue(TextBlock.FontSizeProperty, 12.0);
            text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
            text.SetValue(TextBlock.LineHeightProperty, 18.0);
            text.SetValue(TextBlock.MarginProperty, new Thickness(8, 2, 8, 2));
            return new DataTemplate { VisualTree = text };
        }

        private static Style BuildLogItemStyle()
        {
            Style style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(Control.FocusableProperty, false));
            style.Setters.Add(new Setter(Control.TemplateProperty, BuildLogItemTemplate()));

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x14, Accent.R, Accent.G, Accent.B))));
            style.Triggers.Add(hover);
            return style;
        }

        private static ControlTemplate BuildLogItemTemplate()
        {
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            border.SetValue(Border.PaddingProperty, new Thickness(0));
            FrameworkElementFactory presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            border.AppendChild(presenter);
            return new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };
        }

        // ================= 控件工厂 =================

        private static UIElement WithMargin(UIElement element, double left, double top, double right, double bottom)
        {
            FrameworkElement fe = element as FrameworkElement;
            if (fe != null) fe.Margin = new Thickness(left, top, right, bottom);
            return element;
        }

        private static TextBlock SideLabel(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                Foreground = MutedBrush,
                Margin = new Thickness(4, 4, 0, 8),
                FontWeight = FontWeights.Medium
            };
        }

        private static UIElement InfoRow(string label, string value)
        {
            Grid g = new Grid { Margin = new Thickness(2, 4, 2, 4) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = MutedBrush });
            TextBlock v = new TextBlock { Text = value, FontSize = 11.5, Foreground = TextBrush, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 150 };
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            return g;
        }

        private UIElement SideAction(string text, Action onClick)
        {
            Button b = ChromeButton(text, false, (s, e) => onClick(), true);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Margin = new Thickness(0, 0, 0, 6);
            b.Padding = new Thickness(12, 8, 12, 8);
            return b;
        }

        private static Button SmallButton(string text, Action onClick)
        {
            Button b = ChromeButton(text, false, (s, e) => onClick());
            b.Padding = new Thickness(10, 4, 10, 4);
            b.FontSize = 11.5;
            return b;
        }

        private static Button ChromeButton(string text, bool primary, RoutedEventHandler onClick, bool ghost = false)
        {
            Button b = new Button
            {
                Content = text,
                Foreground = primary ? Brushes.White : TextBrush,
                FontFamily = new FontFamily(UiFont),
                FontSize = 12.5,
                Padding = new Thickness(16, 8, 16, 8),
                Cursor = System.Windows.Input.Cursors.Hand,
                BorderThickness = new Thickness(1),
                BorderBrush = primary || ghost
                    ? Brushes.Transparent
                    : B(Color.FromRgb(0x2A, 0x35, 0x46)),
                SnapsToDevicePixels = true
            };
            b.Template = ButtonTemplate(primary, ghost);
            if (onClick != null) b.Click += onClick;
            return b;
        }

        private static ControlTemplate ButtonTemplate(bool primary, bool ghost)
        {
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.Name = "border";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
            border.SetValue(Border.BackgroundProperty, primary
                ? (Brush)new LinearGradientBrush(Accent, Color.FromRgb(0x2F, 0x6B, 0xFF), 30)
                : ghost ? Brushes.Transparent : B(Color.FromRgb(0x18, 0x21, 0x2E)));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            border.SetValue(Border.SnapsToDevicePixelsProperty, true);
            FrameworkElementFactory presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);

            ControlTemplate template = new ControlTemplate(typeof(Button)) { VisualTree = border };

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, primary
                ? (Brush)new LinearGradientBrush(Color.FromRgb(0x5D, 0x9C, 0xFF), Color.FromRgb(0x3C, 0x7B, 0xFF), 30)
                : B(HoverBg), "border"));
            template.Triggers.Add(hover);

            Trigger pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(Border.BackgroundProperty, primary
                ? B(Color.FromRgb(0x2A, 0x60, 0xE8))
                : B(Color.FromRgb(0x24, 0x30, 0x42)), "border"));
            template.Triggers.Add(pressed);

            Trigger disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
            template.Triggers.Add(disabled);

            return template;
        }

        // ================= 生命周期 =================

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            logFlushTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
            logFlushTimer.Tick += (s, a) => FlushLogs();
            logFlushTimer.Start();

            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(3, AppSettings.Current.StatusMonitorSec)) };
            statusTimer.Tick += (s, a) => RefreshStatus();
            statusTimer.Start();
            RefreshStatus();

            autoUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            autoUpdateTimer.Tick += (s, a) => AutoUpdateTick();
            autoUpdateTimer.Start();

            SetupTrayIfNeeded();
            if (!shotMode) StartPipeServer();

            BuildInfo();
            Log("控制台已就绪（WPF 界面）。状态查询使用进程内快通道，不再启动 PowerShell 子进程。", LogLevel.Info);
        }

        /// <summary>截图模式：不建托盘、不监听日志管道，只做离屏渲染。</summary>
        public void PrepareForShot()
        {
            shotMode = true;
            ShowInTaskbar = false;
        }

        private void SetupTrayIfNeeded()
        {
            if (shotMode) return;
            SetupTray();
        }

        private void BuildInfo()
        {
            subtitle.Text = AppSettings.Current.RunVersion + " · 前端 " + AppConfig.SITE_URL;
            footerLeft.Text = "程序目录  " + AppConfig.BASE_DIR;
            footerRight.Text = "状态刷新 " + AppSettings.Current.StatusMonitorSec + " 秒 · 定时升级 " +
                               (AppSettings.Current.AutoUpdatePeriodic ? AppSettings.Current.AutoUpdateIntervalMinutes + " 分钟" : "关闭");
        }

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (reallyExit)
            {
                return;
            }
            e.Cancel = true;
            Hide();
            if (tray != null)
            {
                tray.Visible = true;
                tray.ShowBalloonTip(1500, "MoviePilot 控制台", "已最小化到托盘，服务继续在后台运行。", System.Windows.Forms.ToolTipIcon.Info);
            }
        }

        private void OnClosed(object sender, EventArgs e)
        {
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
                tray = null;
            }
            if (trayIcon != null)
            {
                trayIcon.Dispose();
                trayIcon = null;
            }
            if (windowIcon != null)
            {
                windowIcon.Dispose();
                windowIcon = null;
            }
        }

        // ================= 状态 =================

        private void RefreshStatus()
        {
            if (statusQuerying) return;
            statusQuerying = true;
            Task.Run(() =>
            {
                List<StatusItem> status = ServiceManager.GetStatus();
                // PID 顺手带出来显示；快通道下两个调用加起来约十几微秒
                int nginxPid = status[0].Ok ? ServiceManager.GetServicePid("nginx") : 0;
                int pythonPid = status[1].Ok ? ServiceManager.GetServicePid("python") : 0;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statusQuerying = false;
                    ApplyStatus(status, nginxPid, pythonPid);
                }));
            });
        }

        private void ApplyStatus(List<StatusItem> status)
        {
            ApplyStatus(status, 0, 0);
        }

        private void ApplyStatus(List<StatusItem> status, int nginxPid, int pythonPid)
        {
            if (status == null || status.Count < 2) return;
            ApplyCard(status[0], nginxCard, nginxState, nginxPill, nginxDot, nginxDetail,
                "127.0.0.1:" + AppSettings.Current.NginxPort + (nginxPid > 0 ? "  ·  PID " + nginxPid : ""));
            ApplyCard(status[1], pythonCard, pythonState, pythonPill, pythonDot, pythonDetail,
                "127.0.0.1:" + AppSettings.Current.BackendPort + "  ·  " + AppSettings.Current.RunVersion +
                (pythonPid > 0 ? "  ·  PID " + pythonPid : ""));
            if (footerRight != null)
            {
                footerRight.Text = "状态刷新 " + AppSettings.Current.StatusMonitorSec + " 秒 · 定时升级 " +
                                   (AppSettings.Current.AutoUpdatePeriodic ? AppSettings.Current.AutoUpdateIntervalMinutes + " 分钟" : "关闭") +
                                   " · " + DateTime.Now.ToString("HH:mm:ss") + " 检查过";
            }
        }

        private static void ApplyCard(StatusItem item, Border card, TextBlock state, Border pill,
            System.Windows.Shapes.Ellipse dot, TextBlock detail, string extra)
        {
            bool ok = item.Ok;
            state.Text = ok ? "运行中" : "已停止";
            Color c = ok ? Green : TextMuted;
            SolidColorBrush statusBrush = B(c);
            state.Foreground = statusBrush;
            dot.Fill = statusBrush;
            pill.Background = new SolidColorBrush(Color.FromArgb(ok ? (byte)0x24 : (byte)0x16, c.R, c.G, c.B));
            card.BorderBrush = ok
                ? new SolidColorBrush(Color.FromArgb(0x46, Green.R, Green.G, Green.B))
                : CardLineBrush;
            detail.Text = extra;
        }

        // ================= 操作 =================

        private void RunServices(string action)
        {
            if (busy)
            {
                Log("有操作正在进行，请稍后再试。", LogLevel.Warn);
                return;
            }
            SetBusy(true);
            string label = action == "start" ? "启动" : action == "stop" ? "停止" : "重启";
            Log("开始" + label + "服务…", LogLevel.Info);
            Task.Run(() =>
            {
                try
                {
                    if (action == "start")
                    {
                        ServiceManager.StartServices(Log);
                    }
                    else if (action == "stop")
                    {
                        ServiceManager.StopServices(Log);
                    }
                    else
                    {
                        EnvironmentSetup.EnsureEnvironment(Log);
                        ServiceManager.StopServices(Log);
                        ServiceManager.StartServices(Log);
                    }
                }
                catch (Exception ex)
                {
                    Log("操作失败: " + ex.Message, LogLevel.Error);
                }
                finally
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        SetBusy(false);
                        ServiceManager.InvalidateBackendScan();
                        RefreshStatus();
                    }));
                }
            });
        }

        private void RunUpgrade()
        {
            if (busy) return;
            MessageBoxResult r = MessageBox.Show(this,
                "将检查并升级 MoviePilot 后端代码与依赖，过程中会停止并重新启动服务。是否继续？",
                "升级 MoviePilot", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK) return;

            SetBusy(true);
            Log("开始检查 MoviePilot 更新…", LogLevel.Info);
            Task.Run(() =>
            {
                try
                {
                    UpgradeService.Upgrade(Log, (success, message) =>
                    {
                        Log(message, success ? LogLevel.Info : LogLevel.Error);
                    });
                }
                catch (Exception ex)
                {
                    Log("升级失败: " + ex.Message, LogLevel.Error);
                }
                finally
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        SetBusy(false);
                        ServiceManager.InvalidateBackendScan();
                        RefreshStatus();
                    }));
                }
            });
        }

        private void AutoUpdateTick()
        {
            AppSettings s = AppSettings.Current;
            if (!s.AutoUpdatePeriodic) return;
            int minutes = Math.Min(AppSettings.MaxAutoUpdateIntervalMinutes, Math.Max(AppSettings.MinAutoUpdateIntervalMinutes, s.AutoUpdateIntervalMinutes));
            DateTime last;
            if (!DateTime.TryParse(s.LastAutoUpdateTime, out last)) last = DateTime.MinValue;
            if ((DateTime.Now - last).TotalMinutes < minutes) return;
            if (busy) return;

            // 服务没在跑就不去碰升级流程（避免打断用户手动操作）
            if (!ServiceManager.IsRunning("python"))
            {
                s.LastAutoUpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                s.Save();
                Log("定时检查：服务未运行，跳过自动升级（下次检查 " + minutes + " 分钟后）", LogLevel.Info);
                return;
            }

            s.LastAutoUpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            s.Save();
            Log("定时检查：开始检测 MoviePilot 更新…", LogLevel.Info);
            SetBusy(true);
            Task.Run(() =>
            {
                try
                {
                    UpgradeService.AutoUpdate(Log, (success, message) =>
                    {
                        Log(message, success ? LogLevel.Info : LogLevel.Error);
                    });
                }
                catch (Exception ex)
                {
                    Log("定时升级失败: " + ex.Message, LogLevel.Error);
                }
                finally
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        SetBusy(false);
                        RefreshStatus();
                    }));
                }
            });
        }

        private void SetBusy(bool value)
        {
            busy = value;
            startBtn.IsEnabled = !value;
            stopBtn.IsEnabled = !value;
            restartBtn.IsEnabled = !value;
            upgradeBtn.IsEnabled = !value;
        }

        private void OpenSettings()
        {
            try
            {
                using (ConfigForm form = new ConfigForm())
                {
                    form.ShowDialog();
                }
                AppSettings fresh = AppSettings.Current;
                statusTimer.Interval = TimeSpan.FromSeconds(Math.Max(3, fresh.StatusMonitorSec));
                BuildInfo();
                Log("设置已更新（端口 " + fresh.NginxPort + "/" + fresh.BackendPort + "，状态间隔 " + fresh.StatusMonitorSec + " 秒）", LogLevel.Info);
            }
            catch (Exception ex)
            {
                Log("打开设置失败: " + ex.Message, LogLevel.Error);
            }
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message);
            }
        }

        private static void OpenPath(string path)
        {
            try
            {
                if (Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\"");
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message);
            }
        }

        // ================= 托盘与日志管道 =================

        private void SetupTray()
        {
            tray = new System.Windows.Forms.NotifyIcon();
            try
            {
                trayIcon = AppConfig.GetAppIcon();
                tray.Icon = trayIcon ?? System.Drawing.SystemIcons.Application;
            }
            catch
            {
                tray.Icon = System.Drawing.SystemIcons.Application;
            }
            tray.Text = "MoviePilot 控制台";
            tray.Visible = true;
            tray.DoubleClick += (s, e) => RestoreFromTray();
            // 左键单击切换显示 / 隐藏（与旧版 WinForms 面板的交互保持一致）
            tray.MouseClick += (s, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Left)
                {
                    if (IsVisible && WindowState != WindowState.Minimized) Hide();
                    else RestoreFromTray();
                }
            };

            System.Windows.Forms.ContextMenuStrip menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("显示控制台", null, (s, e) => RestoreFromTray());
            menu.Items.Add("打开首页", null, (s, e) => OpenUrl(AppConfig.SITE_URL));
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("启动服务", null, (s, e) => RunServices("start"));
            menu.Items.Add("停止服务", null, (s, e) => RunServices("stop"));
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("退出", null, (s, e) => ExitApplication());
            tray.ContextMenuStrip = menu;
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        public void ExitApplication()
        {
            if (busy)
            {
                MessageBox.Show(this, "有操作正在进行，请等待完成后再退出。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            MessageBoxResult r = MessageBox.Show(this, "退出前是否停止 Nginx 与 Python 后端服务？\n\n是：停止服务后退出\n否：保持服务继续运行",
                "退出控制台", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;

            if (r == MessageBoxResult.Yes)
            {
                Log("正在停止服务…", LogLevel.Info);
                Task.Run(() =>
                {
                    try
                    {
                        ServiceManager.StopServices(Log);
                    }
                    catch (Exception ex)
                    {
                        Log("停止服务失败: " + ex.Message, LogLevel.Error);
                    }
                    Dispatcher.Invoke(new Action(() =>
                    {
                        reallyExit = true;
                        Close();
                        Application.Current.Shutdown();
                    }));
                });
            }
            else
            {
                reallyExit = true;
                Close();
                Application.Current.Shutdown();
            }
        }

        private void StartPipeServer()
        {
            Thread t = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        using (NamedPipeServerStream server = new NamedPipeServerStream(AppConfig.PANEL_LOG_PIPE, PipeDirection.In, 1))
                        {
                            server.WaitForConnection();
                            using (StreamReader reader = new StreamReader(server, Encoding.UTF8))
                            {
                                string line;
                                while ((line = reader.ReadLine()) != null)
                                {
                                    LogLine(line);
                                }
                            }
                        }
                    }
                    catch
                    {
                        Thread.Sleep(100);
                    }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void LogLine(string line)
        {
            LogLevel level = LogLevel.Info;
            if (line.IndexOf("[ERROR]", StringComparison.Ordinal) >= 0) level = LogLevel.Error;
            else if (line.IndexOf("[WARN]", StringComparison.Ordinal) >= 0) level = LogLevel.Warn;
            else if (line.IndexOf("[DEBUG]", StringComparison.Ordinal) >= 0) level = LogLevel.Debug;
            Log(line, level);
        }

        public void Log(string message)
        {
            Log(message, LogLevel.Info);
        }

        /// <summary>
        /// 线程安全写日志：只进队列，不碰 UI（UI 线程每 120 毫秒批量取一次），
        /// 高密度输出时不会出现"逐行封送把消息队列灌满"的卡顿。
        /// </summary>
        public void Log(string message, LogLevel level)
        {
            string text = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + message;
            logQueue.Enqueue(new LogEntry(text, level));
            WriteLogFile(level, message);
            if (logQueue.Count > MaxLogEntries * 2)
            {
                LogEntry drop;
                while (logQueue.Count > MaxLogEntries && logQueue.TryDequeue(out drop)) { }
            }
        }

        // ---------- 日志落盘：面板自己的日志也留一份文件，崩溃或退出后可回溯 ----------

        private static readonly object LogFileLock = new object();
        private static StreamWriter logFileWriter;
        private static string logFileDate;

        private static void WriteLogFile(LogLevel level, string message)
        {
            try
            {
                string today = DateTime.Now.ToString("yyyyMMdd");
                lock (LogFileLock)
                {
                    if (logFileWriter == null || logFileDate != today)
                    {
                        if (logFileWriter != null)
                        {
                            logFileWriter.Dispose();
                            logFileWriter = null;
                        }
                        Directory.CreateDirectory(AppConfig.LOGS_DIR);
                        logFileDate = today;
                        logFileWriter = new StreamWriter(
                            Path.Combine(AppConfig.LOGS_DIR, "panel-" + today + ".log"), true, new UTF8Encoding(false));
                        logFileWriter.AutoFlush = false;
                    }
                    string tag = level == LogLevel.Error ? "[ERROR] " : level == LogLevel.Warn ? "[WARN] " : level == LogLevel.Debug ? "[DEBUG] " : "[INFO] ";
                    logFileWriter.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + tag + message);
                }
            }
            catch
            {
                // 写盘失败（目录只读、磁盘满）不影响界面日志
            }
        }

        private void FlushLogs()
        {
            FlushLogFile();
            if (logQueue.IsEmpty) return;
            bool atBottom = autoScrollBox == null || autoScrollBox.IsChecked == true;
            List<LogEntry> batch = new List<LogEntry>(256);
            LogEntry entry;
            while (batch.Count < 600 && logQueue.TryDequeue(out entry))
            {
                batch.Add(entry);
            }
            for (int i = 0; i < batch.Count; i++)
            {
                logEntries.Add(batch[i]);
            }
            int overflow = logEntries.Count - MaxLogEntries;
            for (int i = 0; i < overflow; i++)
            {
                logEntries.RemoveAt(0);
            }
            UpdateLogEmptyHint();
            if (atBottom && logEntries.Count > 0 && logList != null)
            {
                logList.ScrollIntoView(logEntries[logEntries.Count - 1]);
            }
        }

        /// <summary>把日志文件缓冲刷到磁盘（由 120 毫秒的日志定时器调用，避免逐行 I/O）。</summary>
        private static void FlushLogFile()
        {
            lock (LogFileLock)
            {
                if (logFileWriter == null) return;
                try { logFileWriter.Flush(); } catch { }
            }
        }

        /// <summary>日志为空时显示提示文字，有日志时隐藏（避免大面积空白）。</summary>
        private void UpdateLogEmptyHint()
        {
            if (logEmptyHint == null) return;
            logEmptyHint.Visibility = logEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CopyLog()        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < logEntries.Count; i++) sb.AppendLine(logEntries[i].Text);
            try
            {
                System.Windows.Clipboard.SetText(sb.ToString());
                Log("已复制 " + logEntries.Count + " 行日志到剪贴板", LogLevel.Info);
            }
            catch (Exception ex)
            {
                Log("复制失败: " + ex.Message, LogLevel.Error);
            }
        }

        // ================= 离屏截图（-c shot 用） =================

        /// <summary>
        /// 把窗口内容渲染成 PNG（不依赖屏幕截图，DPI 可指定）：用于文档配图与改动前后对比。
        /// </summary>
        public void RenderToPng(string path, int width, int height, double dpi = 144)
        {
            PrepareForShot();
            Width = width;
            Height = height;
            Show();
            UpdateLayout();

            // 让定时器跑几拍：日志批量刷出、异步状态回填后再截图，避免拍到"检测中"
            PumpDispatcher(400);
            ApplyStatus(ServiceManager.GetStatus());
            PumpDispatcher(200);

            FrameworkElement root = Content as FrameworkElement;
            if (root == null) return;
            root.Measure(new System.Windows.Size(ActualWidth, ActualHeight));
            root.Arrange(new Rect(0, 0, ActualWidth, ActualHeight));
            root.UpdateLayout();

            RenderTargetBitmap bitmap = new RenderTargetBitmap(
                (int)(ActualWidth * dpi / 96.0), (int)(ActualHeight * dpi / 96.0), dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(root);

            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                encoder.Save(fs);
            }
        }

        /// <summary>在截图流程里跑一段消息循环，让 DispatcherTimer 与异步状态有时间落地。</summary>
        private void PumpDispatcher(int milliseconds)
        {
            DispatcherFrame frame = new DispatcherFrame();
            DispatcherTimer timer = new DispatcherTimer(TimeSpan.FromMilliseconds(milliseconds), DispatcherPriority.Background,
                (s, e) => frame.Continue = false, Dispatcher);
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
    }

    /// <summary>日志条目：UI 只读，级别决定颜色。</summary>
    public sealed class LogEntry
    {
        public LogEntry(string text, LogLevel level)
        {
            Text = text;
            Level = level;
        }

        public string Text { get; private set; }

        public LogLevel Level { get; private set; }
    }

    /// <summary>级别 → 颜色（ERROR 红、WARN 琥珀、DEBUG 灰、INFO 常规）。</summary>
    public sealed class LogLevelBrushConverter : IValueConverter
    {
        public static readonly LogLevelBrushConverter Instance = new LogLevelBrushConverter();

        private static readonly SolidColorBrush Info = Freeze(Color.FromRgb(0xD4, 0xDE, 0xEC));
        private static readonly SolidColorBrush Warn = Freeze(Color.FromRgb(0xF5, 0xA5, 0x24));
        private static readonly SolidColorBrush Error = Freeze(Color.FromRgb(0xFF, 0x6B, 0x6B));
        private static readonly SolidColorBrush DebugBrush = Freeze(Color.FromRgb(0x74, 0x82, 0x96));

        private static SolidColorBrush Freeze(Color c)
        {
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is LogLevel)
            {
                switch ((LogLevel)value)
                {
                    case LogLevel.Error: return Error;
                    case LogLevel.Warn: return Warn;
                    case LogLevel.Debug: return DebugBrush;
                    default: return Info;
                }
            }
            return Info;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}










