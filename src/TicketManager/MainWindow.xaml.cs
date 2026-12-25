using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClosedXML.Excel;
using Microsoft.Win32;
using TicketManager.Models;
using TicketManager.Services;
using TicketManager.ViewModels;

namespace TicketManager;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private Views.LogWindow? _logWindow; // 运行日志窗口（单例，关闭后置空）
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private System.Drawing.Icon? _trayBaseIcon; // 原始托盘图标（无角标）
    private System.Windows.Threading.DispatcherTimer? _trayBadgeTimer;
    private int _lastBadgeCount = -1;
    private IntPtr _trayBadgeHIcon; // 当前角标图标的句柄（需 DestroyIcon 释放）
    private bool _trayHintShown;
    // 两种组织模式的树顶层数据源：树形=客户/产品/线索，平铺=线索一级（标题前带“公司 · 产品”）
    private System.Windows.Data.CompositeCollection? _treeItems;
    private System.Windows.Data.CompositeCollection? _flatItems;

    // “忽略此邮件”/“重新纳入分析”共用菜单项的两种状态图标：
    // 忽略 = 眼睛划掉（红）；重新纳入分析 = 眼睛+加号（绿，恢复关注语义）
    private static readonly Geometry IconGeometryIgnore =
        Geometry.Parse("M11.83,9L15,12.16C15,12.11 15,12.05 15,12A3,3 0 0,0 12,9C11.94,9 11.89,9 11.83,9M7.53,9.8L9.08,11.35C9.03,11.56 9,11.77 9,12A3,3 0 0,0 12,15C12.22,15 12.44,14.97 12.65,14.92L14.2,16.47C13.53,16.8 12.79,17 12,17A5,5 0 0,1 7,12C7,11.21 7.2,10.47 7.53,9.8M2,4.27L4.28,6.55L4.73,7C3.08,8.3 1.78,10 1,12C2.73,16.39 7,19.5 12,19.5C13.55,19.5 15.03,19.2 16.38,18.66L16.81,19.08L19.73,22L21,20.73L3.27,3M12,7A5,5 0 0,1 17,12C17,12.64 16.87,13.26 16.64,13.82L19.57,16.75C21.07,15.5 22.27,13.86 23,12C21.27,7.61 17,4.5 12,4.5C10.6,4.5 9.26,4.75 8,5.2L10.17,7.35C10.74,7.13 11.35,7 12,7Z");
    private static readonly Geometry IconGeometryRestore =
        Geometry.Parse("M12,4.5C7,4.5 2.73,7.61 1,12C2.73,16.39 7,19.5 12,19.5C12.36,19.5 12.72,19.5 13.08,19.45C13.03,19.13 13,18.82 13,18.5C13,17.94 13.08,17.38 13.24,16.84C12.83,16.94 12.42,17 12,17C9.24,17 7,14.76 7,12C7,9.24 9.24,7 12,7C14.76,7 17,9.24 17,12C17,12.29 16.97,12.59 16.92,12.88C17.58,12.63 18.29,12.5 19,12.5C20.17,12.5 21.31,12.84 22.37,13.5C22.82,12.67 23,11.33 23,11.33C21.27,7.61 17,4.5 12,4.5M12,9A3,3 0 0,0 9,12A3,3 0 0,0 12,15A3,3 0 0,0 15,12A3,3 0 0,0 12,9M18,14.5V17.5H15V19.5H18V22.5H20V19.5H23V17.5H20V14.5H18Z");
    private static readonly Brush IconBrushIgnore = new SolidColorBrush(Color.FromRgb(0xD9, 0x53, 0x4F)); // 红：忽略
    private static readonly Brush IconBrushRestore = new SolidColorBrush(Color.FromRgb(0x43, 0xA0, 0x47)); // 绿：恢复关注

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(App.Workflow);
        DataContext = _vm;
        // 树顶层 = 正常客户分组（Customers）+ 树最底部的“已忽略的邮件”大类（IgnoredGroups）。
        // 必须在 DataContext 就绪后于代码中构建 CompositeCollection 并直接赋集合引用：
        // XAML 内联绑定时 InitializeComponent 阶段 DataContext 尚为 null，CollectionContainer 绑定会失效，
        // 表现为整棵客户树空白。代码中构建则两集合的增删各自实时反映，且不受绑定时机影响。
        _treeItems = new System.Windows.Data.CompositeCollection();
        _treeItems.Add(new System.Windows.Data.CollectionContainer { Collection = _vm.Customers });
        _treeItems.Add(new System.Windows.Data.CollectionContainer { Collection = _vm.IgnoredGroups });
        _flatItems = new System.Windows.Data.CompositeCollection();
        _flatItems.Add(new System.Windows.Data.CollectionContainer { Collection = _vm.FlatThreads });
        _flatItems.Add(new System.Windows.Data.CollectionContainer { Collection = _vm.IgnoredGroups });
        TreeView.ItemsSource = _treeItems;
        _vm.Load();
        TreeView.ItemsSource = _vm.FlatThreadMode ? _flatItems : _treeItems; // 恢复上次的平铺/树形模式
        SetupTray();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.EmailBodyDisplay) or nameof(MainViewModel.SelectedEmailBody))
                RenderEmailBody();
            else if (e.PropertyName == nameof(MainViewModel.FlatThreadMode))
            {
                // 切换组织模式：换顶层数据源，并在容器生成后恢复选中项
                TreeView.ItemsSource = _vm.FlatThreadMode ? _flatItems : _treeItems;
                RestoreSelectionInTree();
            }
        };
        _vm.JumpToNewMailRequested += JumpNewMail;
        _vm.SelectionRestoredAfterMerge += RestoreSelectionInTree;
        _vm.ClosedThreadFadeOutRequested += OnClosedThreadFadeOut;
        _vm.IgnoreFadeOutRequested += OnIgnoreFadeOut;
        _vm.NewMailCountChanged += UpdateTrayBadge; // 已读后即时刷新托盘角标（无新邮件即清除）
        TreeView.Loaded += (_, _) => HookStickyHeaders(); // 滚动时钉住上层各级（客户/产品/线索）
        _stickyTimer.Tick += StickyTimer_Tick;
        RenderEmailBody(); // 初始（空）正文
        _vm.StartAutoSyncAndListen(); // 启动后自动同步，随后进入自动收取新邮件模式
    }

    /// <summary>把正文渲染进 RichTextBox：当前正文黑色，引用默认折叠为可展开链接，展开后灰色斜体显示。
    /// 正文中的内嵌图片占位符会替换为实际图片（文本保持纯文本风格）。</summary>
    private void RenderEmailBody()
    {
        if (EmailBodyBox == null) return;
        _pendingQuote = null; // 重置待展开引用（切换邮件/显示切换时）
        var text = _vm.EmailBodyDisplay;
        if (string.IsNullOrWhiteSpace(text))
        {
            EmailBodyBox.Document = new FlowDocument();
            return;
        }

        int idx = FindQuoteStart(text);
        var normal = idx > 0 ? text[..idx] : text;
        var quote = idx > 0 ? text[idx..] : "";

        var doc = new FlowDocument { PagePadding = new Thickness(0) };
        doc.Blocks.Add(BuildBodyParagraph(normal, _vm.EmailFontColorBrush));

        if (!string.IsNullOrEmpty(quote))
        {
            // 引用默认折叠：正文上方显示“展开引用”按钮，点击后插入完整引用（含嵌套引用）
            _pendingQuote = quote;
            ExpandQuoteButton.Visibility = Visibility.Visible;
        }
        else
        {
            ExpandQuoteButton.Visibility = Visibility.Collapsed;
        }
        EmailBodyBox.Document = doc;
    }

    /// <summary>把正文文本（含内嵌图片占位符）构建为段落：普通文字用 Run，占位符处插入图片。文本颜色由参数指定。</summary>
    private Paragraph BuildBodyParagraph(string text, Brush foreground)
    {
        var para = new Paragraph { Foreground = foreground, LineHeight = 1.25 };
        if (string.IsNullOrEmpty(text))
        {
            para.Inlines.Add(new Run(""));
            return para;
        }
        var emailId = _vm.SelectedEmail?.Email.Id ?? 0;
        var files = _vm.SelectedEmail?.Email.InlineImages ?? new List<string>();
        int pos = 0;
        foreach (System.Text.RegularExpressions.Match m in TicketManager.Models.InlineImage.Pattern.Matches(text))
        {
            if (m.Index > pos) para.Inlines.Add(new Run(text[pos..m.Index]));
            if (int.TryParse(m.Groups[1].Value, out var idx) &&
                emailId > 0 && idx >= 0 && idx < files.Count && !string.IsNullOrEmpty(files[idx]))
            {
                var path = TicketManager.Services.InlineImageStorage.FilePath(emailId, files[idx]);
                if (File.Exists(path) && TryLoadImage(path) is Image img)
                {
                    para.Inlines.Add(new InlineUIContainer(img));
                    pos = m.Index + m.Length;
                    continue;
                }
            }
            // 图片缺失/加载失败：忽略该占位符（不显示乱码）
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) para.Inlines.Add(new Run(text[pos..]));
        return para;
    }

    /// <summary>正文正则的超时上限（50ms）：超长邮件里回溯型模式宁可放弃匹配，也不能卡住 UI。</summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>内嵌图片按文件路径缓存（同一封邮件反复选中/滚动时不必重复解码），最多 200 张。</summary>
    private static readonly Dictionary<string, BitmapImage> ImageCache = new();

    /// <summary>加载图片文件为 Image 控件（内嵌图片展示，等比缩放，失败返回 null）。</summary>
    private static Image? TryLoadImage(string path)
    {
        try
        {
            BitmapImage? bmp;
            lock (ImageCache)
            {
                if (!ImageCache.TryGetValue(path, out bmp))
                {
                    bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(path);
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 960;   // 只保留显示所需分辨率，避免每张图都按原图解码（几十 MB）
                    bmp.EndInit();
                    bmp.Freeze();                 // 跨线程共享/重复使用必须冻结
                    if (ImageCache.Count > 200) ImageCache.Clear();
                    ImageCache[path] = bmp;
                }
            }
            return new Image
            {
                Source = bmp,
                MaxWidth = 480,
                MaxHeight = 480,
                Margin = new Thickness(0, 4, 0, 4),
                Stretch = Stretch.Uniform
            };
        }
        catch (Exception ex)
        {
            App.Log("InlineImage", ex);
            return null;
        }
    }

    /// <summary>点击“展开引用”按钮：把完整引用（含嵌套）以灰色斜体插入正文之后，并隐藏按钮。</summary>
    private void ExpandQuote_Click(object sender, RoutedEventArgs e)
    {
        var quote = _pendingQuote;
        _pendingQuote = null;
        ExpandQuoteButton.Visibility = Visibility.Collapsed;
        if (string.IsNullOrEmpty(quote)) return;
        if (EmailBodyBox.Document is not FlowDocument doc) return;
        var gray = new SolidColorBrush(Color.FromRgb(0x85, 0x85, 0x85));
        var quotePara = BuildBodyParagraph(quote, gray);
        quotePara.FontStyle = FontStyles.Italic;
        doc.Blocks.Add(quotePara);
    }

    /// <summary>定位邮件正文中“引用部分”的起始位置；没有引用返回 -1。</summary>
    private static int FindQuoteStart(string body)
    {
        int best = -1;
        string[] markers =
        {
            "-----Original Message-----", "----- 原始邮件 -----", "-----原始邮件-----",
            "---- 原始邮件 ----", "--- 原始邮件 ---", "---- 原始消息 ----",
            "----- 原始邮件内容 -----", "----- 原始邮件附件 -----"
        };
        foreach (var mk in markers)
        {
            int i = body.IndexOf(mk, StringComparison.OrdinalIgnoreCase);
            if (i >= 0 && (best < 0 || i < best)) best = i;
        }

        // 各类引用起始模式（含英文 On...wrote、日期+wrote、Outlook From/Sent、中文 在...写道、分隔线等）
        string[] patterns =
        {
            @"(?m)^\s*(?:>\s*)?On\s+.+?wrote",                          // 英文：On Wed, Aug 19, 2026 ... wrote:
            @"(?m)^\s*(?:>\s*)?.*?\b(?:19|20)\d{2}\b.*?\bwrote\b",      // 英文：Aug 2026 07:06:07 +0530 "x"<y> wrote ----
            @"(?m)^\s*(?:>\s*)?Sent:\s+",                               // Outlook 引用头
            @"(?m)^\s*(?:>\s*)?From:\s+.+?\n\s*Sent:",                  // Outlook From: + Sent:
            @"(?m)^\s*在\s+.+?写道",                                    // 中文：在 ... 写道
            @"(?m)^-{3,}\s*$",                                          // ---- 分隔线
            @"(?m)^\s*[-—]{3,}\s*[-—]?\s*[一二三四五六日]?,?\s*\d{1,2}\s*\S+\s*\d{4}.*?(?:写|wrote)", // 中文客户端
            @"(?m)^\s*>[-—]{3,}",                                       // > ---- 分隔
            @"(?m)^\s*发件人\s*:",                                      // 中文客户端：发件人: xxx
            @"(?m)^\s*(?:收件人|抄送|日期|主题)\s*:",                    // 中文客户端：收件人/抄送/日期/主题:
            @"(?m)^\s*[-—–][\s\-—–]*$",                                 // 分隔线（含空格的连字符/破折号，如 - - - -）
            @"(?m)^\s*[-—]{3,}\s*(?:Replied|Original|Forwarded|Transferred|回复|转发|原始)\s*(?:Message|邮件)?\s*[-—]{3,}" // ---- Replied Message ---- 等
        };
        foreach (var p in patterns)
        {
            // 超时保护：正文里 `.+?`/`.*?` 这类模式在超长 HTML 上可能回溯爆炸，
            // 一旦超时就当成“没找到引用”，绝不让它卡住选中/渲染。
            var m = Regex.Match(body, p, RegexOptions.None, RegexTimeout);
            if (m.Success && (best < 0 || m.Index < best)) best = m.Index;
        }
        return best;
    }

    /// <summary>当前邮件未展开的引用文本（展开后置空）。</summary>
    private string? _pendingQuote;

    /// <summary>初始化系统托盘图标（常驻显示，最小化时窗口隐藏但图标仍在）。</summary>
    private void SetupTray()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon();
        try
        {
            using var s = Application.GetResourceStream(new Uri("pack://application:,,,/TicketManager.ico"))?.Stream;
            if (s != null)
            {
                _trayBaseIcon = new System.Drawing.Icon(s);
                _trayIcon.Icon = _trayBaseIcon;
            }
        }
        catch (Exception ex)
        {
            App.Log("TrayIcon", ex); // 图标加载失败不影响托盘功能，但要留痕
        }
        _trayIcon.Text = "工单邮件管理器";
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => RestoreFromTray());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitApplication());
        _trayIcon.ContextMenuStrip = menu;
        // 单击左键即恢复主窗口（新邮件角标见 UpdateTrayBadge）
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left) RestoreFromTray();
        };
        _trayIcon.Visible = true; // 常驻显示（无论是否最小化）
        // 托盘角标：定时刷新新邮件数量（开销极小）
        _trayBadgeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _trayBadgeTimer.Tick += (_, _) => UpdateTrayBadge();
        _trayBadgeTimer.Start();
    }

    /// <summary>最小化时隐藏窗口到系统托盘（托盘图标常驻，后台仍监听新邮件）。</summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && _trayIcon != null)
        {
            Hide();
            UpdateTrayBadge(); // 立即刷新角标（含新邮件数量）
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _trayIcon.ShowBalloonTip(1500, "工单邮件管理器",
                    "程序已最小化到系统托盘，仍在后台监听新邮件。", System.Windows.Forms.ToolTipIcon.Info);
            }
        }
    }

    /// <summary>新邮件数量变化 → 刷新托盘角标（红点+数量）；无新邮件时恢复原图标。</summary>
    private void UpdateTrayBadge()
    {
        if (_trayIcon == null || !_trayIcon.Visible || _trayBaseIcon == null) return;
        var n = _vm.NewEmailCount;
        if (n == _lastBadgeCount) return;
        _lastBadgeCount = n;
        if (_trayBadgeHIcon != IntPtr.Zero) { DestroyIcon(_trayBadgeHIcon); _trayBadgeHIcon = IntPtr.Zero; }
        if (n > 0)
        {
            var (icon, h) = MakeBadgeIcon(_trayBaseIcon, n);
            _trayIcon.Icon = icon;
            _trayBadgeHIcon = h;
        }
        else
        {
            _trayIcon.Icon = _trayBaseIcon;
        }
    }

    /// <summary>在基础图标右下角绘制亮黄色数字角标，返回图标与其句柄（句柄需 DestroyIcon 释放）。</summary>
    private static (System.Drawing.Icon Icon, IntPtr HIcon) MakeBadgeIcon(System.Drawing.Icon baseIcon, int count)
    {
        using var bmp = baseIcon.ToBitmap();
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var sz = Math.Max(11, bmp.Width / 2); // 角标尺寸（相对图标大小）
        var x = bmp.Width - sz - 1;
        var y = bmp.Height - sz - 1;
        using (var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(235, 255, 214, 0))) // 明亮黄色背景（与红色图标区分）
            g.FillEllipse(brush, x, y, sz, sz);
        using (var pen = new System.Drawing.Pen(System.Drawing.Color.White, 1))
            g.DrawEllipse(pen, x, y, sz, sz);
        var text = count > 99 ? "99+" : count.ToString();
        using var font = new System.Drawing.Font("Segoe UI", sz * 0.5f, System.Drawing.FontStyle.Bold);
        using var fmt = new System.Drawing.StringFormat
        {
            Alignment = System.Drawing.StringAlignment.Center,
            LineAlignment = System.Drawing.StringAlignment.Center
        };
        using var dark = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 62, 39, 35)); // 深色数字，亮黄底上清晰可读
        g.DrawString(text, font, dark, new System.Drawing.RectangleF(x, y, sz, sz), fmt);
        var h = bmp.GetHicon();
        return (System.Drawing.Icon.FromHandle(h), h);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>挂窗口消息钩子，响应第二个实例的“显示主窗口”请求（窗口在托盘/最小化时也能自行恢复）。</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource src)
            src.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == App.ShowMainMessage)
        {
            RestoreFromTray();
            Topmost = true;
            Topmost = false; // 强制置顶一次，确保抢到前台焦点
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>视图菜单“运行日志…”：打开（或激活已打开的）运行日志窗口，显示状态栏消息历史。</summary>
    private void OpenLogWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_logWindow is { IsLoaded: true })
        {
            _logWindow.Activate();
            return;
        }
        _logWindow = new Views.LogWindow(_vm) { Owner = this };
        _logWindow.Closed += (_, _) => _logWindow = null;
        _logWindow.Show();
    }

    /// <summary>是否真正退出程序（托盘/主菜单“退出”时置位）；为 false 时点关闭按钮只缩到托盘。</summary>
    private bool _isRealClosing;

    /// <summary>真正退出程序：置位退出标志后关闭窗口（区别于点击右上角 X 的“最小化到托盘”）。</summary>
    private void ExitApplication()
    {
        _isRealClosing = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 点击窗口关闭按钮（右上角 X）：不退出，改为最小化到托盘（后台仍监听新邮件）
        if (!_isRealClosing)
        {
            e.Cancel = true;
            WindowState = WindowState.Minimized; // 触发 OnStateChanged → Hide 到托盘
            return;
        }
        // 真正退出（托盘/主菜单“退出”）：停止后台自动收取并清理托盘资源
        _vm.StopAutoSync();
        _trayBadgeTimer?.Stop();
        _trayBadgeTimer = null;
        if (_trayBadgeHIcon != IntPtr.Zero) { DestroyIcon(_trayBadgeHIcon); _trayBadgeHIcon = IntPtr.Zero; }
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        base.OnClosing(e);
    }

    private void TreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // 记录当前选中的范围（客户/产品），主菜单“导出”据此动态决定导出范围并更新菜单文本
        _exportScopeTag = e.NewValue switch
        {
            CustomerGroupViewModel cg => cg,
            ProductGroupViewModel pg => pg,
            _ => null
        };
        UpdateExportMenuText();

        // 原有跳转：点击线索/邮件 → 右侧详情
        switch (e.NewValue)
        {
            case ThreadViewModel tv:
                _vm.SelectThread(tv);
                break;
            case EmailNodeViewModel ev:
                _vm.SelectEmail(ev);
                break;
        }

        // Ctrl/Shift 多选：仅在原生选中变化时维护多选集合（不干预 TreeView 原生选中）。
        // 已忽略邮件不属于任何线索（ThreadId=0），不参与多选，避免批量设置产品/客户作用到无效线索。
        if (e.NewValue is EmailNodeViewModel ev2 && ev2.IsRoot && !ev2.IsIgnored)
        {
            var mods = Keyboard.Modifiers;
            if (mods.HasFlag(ModifierKeys.Control))
            {
                var ids = _vm.SelectedThreadIds.ToHashSet();
                if (!ids.Remove(ev2.Email.ThreadId)) ids.Add(ev2.Email.ThreadId);
                _selectionAnchorThreadId = ev2.Email.ThreadId;
                _vm.ApplySelection(ids);
            }
            else if (mods.HasFlag(ModifierKeys.Shift))
            {
                var ids = _vm.SelectedThreadIds.ToHashSet();
                if (_selectionAnchorThreadId is long anchor && anchor != ev2.Email.ThreadId)
                {
                    var siblings = SiblingRoots(ev2.Email.ThreadId);
                    int a = siblings.FindIndex(x => x.Email.ThreadId == anchor);
                    int b = siblings.FindIndex(x => x.Email.ThreadId == ev2.Email.ThreadId);
                    if (a >= 0 && b >= 0)
                        for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++)
                            ids.Add(siblings[i].Email.ThreadId);
                    else
                        ids.Add(ev2.Email.ThreadId);
                }
                else
                {
                    ids.Add(ev2.Email.ThreadId);
                }
                _selectionAnchorThreadId = ev2.Email.ThreadId;
                _vm.ApplySelection(ids);
            }
            else
            {
                // 普通点击：清空多选集合与高亮（原生选中已由 TreeView 处理，右侧正常跳转）
                _selectionAnchorThreadId = ev2.Email.ThreadId;
                _vm.ClearSelection();
            }
        }
    }

    private long? _selectionAnchorThreadId; // Shift 范围选择的锚点

    /// <summary>最近一次被鼠标点中的树行、以及点击时刻：用来把“展开”区分成用户操作（点箭头 / 双击行）。</summary>
    private TreeViewItem? _lastClickedRow;
    private long _lastClickedTicks;

    /// <summary>点击到展开的允许间隔（双击包含两次点击，留宽一些）。</summary>
    private const long ClickToExpandWindowMs = 1000;

    /// <summary>
    /// 鼠标按下某行：只记录“刚刚点过这一行”。双击展开的第二次按下也会走到这里，
    /// 因此点左侧三角（ToggleButton）与双击行两种展开方式都能被下面的 Expanded 识别为用户展开。
    /// </summary>
    private void TreeViewItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TreeViewItem tvi) return;
        _lastClickedRow = tvi;
        _lastClickedTicks = Environment.TickCount64;
    }

    /// <summary>
    /// 树行展开时：若是用户刚点了这一行导致的展开（点箭头 / 双击），且该行是线索根节点且线索内有新邮件，
    /// 则自动选中并滚动到线索中的第 1 封新邮件（按发送时间最早的那封；选中后走“延迟 1 秒置为已读”）。
    /// 不认程序化展开（展开层次、展开上级带出、过滤重建等）：那些时候没人在点这一行，不会出现整树乱跳。
    /// </summary>
    private void TreeViewItem_Expanded(object sender, RoutedEventArgs e)
    {
        // Expanded 是冒泡事件：祖先行也会收到，用 sender 是否为“刚点的那一行”过滤
        if (sender is not TreeViewItem tvi || tvi.DataContext is not EmailNodeViewModel ev || !ev.IsRoot) return;
        if (!ReferenceEquals(tvi, _lastClickedRow)) return;
        if (Environment.TickCount64 - _lastClickedTicks > ClickToExpandWindowMs) return;
        _lastClickedRow = null; // 一次点击只响应一次展开
        if (!ev.ThreadOwner.HasNewMail) return;   // 线索内没有新邮件
        var firstNew = ev.ThreadOwner.Thread.Emails
            .Where(x => x.IsNew).OrderBy(x => x.DateSent).FirstOrDefault();
        if (firstNew == null) return;
        if (_vm.FindEmailNode(firstNew.Id) is { } node) SelectAndScrollToEmail(node);
    }

    /// <summary>返回包含指定线程 Id 的产品分组内的全部线索根节点（用于 Shift 范围选择）。</summary>
    private List<EmailNodeViewModel> SiblingRoots(long threadId)
    {
        if (_vm.FlatThreadMode) return _vm.FlatThreads.ToList(); // 平铺模式：全部线索一级排列，范围为整个平铺列表
        foreach (var cust in _vm.Customers)
            foreach (var prod in cust.Products)
                if (prod.Threads.Any(t => t.Email.ThreadId == threadId))
                    return prod.Threads.ToList();
        return new List<EmailNodeViewModel>();
    }

    // ===== 滚动时把上层各级“钉”在树顶部（客户/产品/线索不随邮件滚出屏幕）=====
    // 做法：把已滚出视口的祖先行复制到树顶部的浮层（StickyHost）里钉住，它们下面的邮件照常滚动、从浮层下面穿过去。
    // 位置按“逐级卷出”算：每个槽位（高度 = 该行高度）把行裁掉，行在槽位里上滑，
    // 滑出距离 = 自身高度，滑完正好被裁没；且自内向外串行——线索滑完才轮到产品，产品滑完才轮到客户。

    private ScrollViewer? _treeScrollViewer;                        // 树内部滚动容器（取行坐标用）
    private const int StickyThrottleMs = 40;                        // 浮层重算的最小间隔（约 25 次/秒）
    private const double StickyScanLimit = 400;                     // 行收集下界：视口顶部往下这么多像素
    private readonly DispatcherTimer _stickyTimer = new() { Interval = TimeSpan.FromMilliseconds(StickyThrottleMs) };
    private bool _stickyDirty;
    private long _stickyLastTick;
    private readonly List<(Border Slot, Border Wrap, TreeViewItem Row)> _stickyPool = new();
    private double _stickyStackHeight;     // 当前钉住区总高（滚轮按整行滚动时要用）
    private readonly List<object?> _stickyVms = new();              // 当前钉住的各级数据（外层 → 内层）
    private readonly List<double> _stickyHeights = new();           // 与上面一一对应的各级行高（收起回滚要算“上面几级多高”）

    /// <summary>钉住行的底色（必须不透明）：比内容区略深的浅灰，一眼能看出“这几行是钉在上面的”。</summary>
    private static readonly Brush StickyRowBackground = new SolidColorBrush(Color.FromRgb(0xF0, 0xF0, 0xF0));

    /// <summary>浮层里的一行：容器、表头矩形（相对滚动容器）、层级深度。</summary>
    private readonly record struct StickyRowInfo(TreeViewItem Row, Rect Header, int Depth);

    /// <summary>挂上滚动/布局监听（TreeView 模板就绪后调用；容器未生成时自动重试）。
    /// LayoutUpdated 会非常频繁地触发，所以统一走 RequestStickyUpdate 做节流（最快 40ms 一次）。</summary>
    private void HookStickyHeaders()
    {
        _treeScrollViewer = FindScrollViewer(TreeView);
        if (_treeScrollViewer == null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(HookStickyHeaders));
            return;
        }
        _treeScrollViewer.ScrollChanged += (_, _) => RequestStickyUpdate();
        TreeView.PreviewMouseWheel += TreeView_PreviewMouseWheel;   // 滚轮改为“一格 = 一整行”，避免先冲后回造成的敌闪
        // 展开/折叠、过滤重建、增量合并都会改变行位置 → 用容器生成状态兜底。
        // 不再监听 LayoutUpdated：它每帧都触发，而钉住逻辑自己会调 ScrollToVerticalOffset，
        // 滚动又触发布局 → 形成 25Hz 的“布局→重算→滚动→布局”反馈环，整棵树每帧都要重新收集行。
        TreeView.ItemContainerGenerator.StatusChanged += (_, _) => RequestStickyUpdate();
        RequestStickyUpdate();
    }

    /// <summary>节流：滚动/布局变化先攒着，最快 40ms 重算一次（避免每帧跑一遍行收集）。</summary>
    private void RequestStickyUpdate()
    {
        _stickyDirty = true;
        if (_stickyTimer.IsEnabled) return;
        if (Environment.TickCount64 - _stickyLastTick >= StickyThrottleMs)
        {
            _stickyDirty = false;
            _stickyLastTick = Environment.TickCount64;
            UpdateStickyHeaders();
        }
        else
        {
            _stickyTimer.Start();
        }
    }

    private void StickyTimer_Tick(object? sender, EventArgs e)
    {
        _stickyTimer.Stop();
        if (!_stickyDirty) return;
        _stickyDirty = false;
        _stickyLastTick = Environment.TickCount64;
        UpdateStickyHeaders();
    }

    /// <summary>
    /// 滚轮：一格精确滚动一整行（以“钉住区下沿”为基准取相邻那一行的顶端），而不是让 WPF 先滚固定像素、
    /// 再被行对齐拉回来——那种“先冲后回”在滚动时看起来就是闪烁。
    /// </summary>
    private void TreeView_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = _treeScrollViewer;
        if (sv == null || e.Delta == 0) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt)) != 0) return; // 带修饰键时不接管

        var rows = new List<StickyRowInfo>();
        CollectRows(TreeView, sv, 0, StickyScanLimit, rows);
        if (rows.Count == 0) return;

        double offset = sv.VerticalOffset;
        double line = offset + _stickyStackHeight;   // 钉住区下沿在内容坐标里的位置
        double next = double.PositiveInfinity, prev = double.NegativeInfinity;
        foreach (var r in rows)
        {
            double t = r.Header.Top + offset;
            if (t > line + 0.5 && t < next) next = t;
            else if (t < line - 0.5 && t > prev) prev = t;
        }

        double targetTop = e.Delta > 0 ? prev : next;               // 向前滚一行 / 向后滚一行
        if (double.IsInfinity(targetTop) || double.IsNegativeInfinity(targetTop)) return; // 已到顶/到底，交给默认行为

        double want = targetTop - _stickyStackHeight;
        if (want < 0 || want > sv.ScrollableHeight) return;
        if (Math.Abs(want - offset) < 0.5) { e.Handled = true; return; } // 已对齐，不再动
        sv.ScrollToVerticalOffset(want);
        e.Handled = true;
    }

    private void TreeViewItem_Collapsed(object sender, RoutedEventArgs e)
    {
        if (e.Handled) return;   // 本事件会沿树上冒、每级容器都被叫到一次，只处理第一遍
        // 只处理真正被收起的那一行（事件会从它往上层冒泡，用 OriginalSource 定位）。
        // 注意：树里的容器会被虚拟化回收/重建，回收时也会报 Collapsed，所以判据必须收紧，
        // 否则会记下一个“垃圾目标”，一有刷新就把视图滚到别处（现象：随便点一下钉住行就飞出去）。
        if (e.OriginalSource is not TreeViewItem tvi || !tvi.IsVisible || !tvi.HasItems) return;
        // 它必须正是当前在浮层里显示的那一行（有可见的钉住副本），且表头已经压在钉住区里才算“正被钉住”
        bool pinnedCopy = _stickyPool.Any(p => p.Slot.Visibility == Visibility.Visible
                                               && ReferenceEquals(p.Row.DataContext, tvi.DataContext));
        if (!pinnedCopy) return;
        var sv = _treeScrollViewer;
        if (sv == null || !TryGetHeaderRect(tvi, sv, out var r)) return;
        if (r.Top >= _stickyStackHeight - 0.5) return;      // 表头还在钉住区下面 → 本来就是普通行，收起后自然留在原地

        int level = _stickyVms.FindIndex(v => ReferenceEquals(v, tvi.DataContext));
        if (level < 0) return;                              // 不在钉住链里，管不着

        // 收起后它的子项立刻消失，而它的真实行还在视口上方很远（它就是因此才被钉住的）。
        // 要让它重新出现在“钉住区下沿”那个位置 —— 并且必须当场滚：
        // 等下一次浮层重算（树重排完、可能已过几百毫秒）再滚，就是“先收起、过一会儿画面整块跳一下”，看着就是闪。
        double above = 0;                                   // 收起后新的钉住区高度 = 它上面各级之和
        for (int i = 0; i < level; i++) above += _stickyHeights[i];
        if (level > 0 && !(above > 0)) return;               // 还没量出行高，等下一次重算
        double target = r.Top + sv.VerticalOffset - above;
        if (target < 0 || target > sv.ScrollableHeight) return;   // 挪不过去（已经在最顶/最底），保持原状
        sv.ScrollToVerticalOffset(target);
        e.Handled = true;   // 已经在“被收起的那一行”处理过了，不必再让上层容器重算一遍
    }

    /// <summary>重算并刷新浮层（随滚动/布局变化调用）。</summary>
    private void UpdateStickyHeaders()
    {
        var sv = _treeScrollViewer;
        if (sv == null) return;

        // 只关心视口顶部往下一点的行：更靠下的行只会算出“不滑出”，用不着
        var rows = new List<StickyRowInfo>();
        CollectRows(TreeView, sv, 0, StickyScanLimit, rows);

        // 钉住链（外层 → 内层）：一级一级往下找“当前那一段”的组行。
        // 判据是“这一行的表头是否已经被钉住区盖住一部分”（顶端越过了它该待的槽位，槽位 = 上面已钉住各级高度之和）：
        // 还没越过 → 它在树里自己完整可见，不钉（钉了反而会盖住它、吃掉点击与左侧箭头）；
        // 越过了才钉住。每级取“同级里最后一个已越过的展开组行”，它必然是上一级那行的子孙，链自然有序嵌套。
        var chain = new List<StickyRowInfo>();
        double slotTop = 0;
        for (int depth = 0; rows.Count > 0; depth++)
        {
            StickyRowInfo? pick = null;
            foreach (var r in rows)
            {
                if (r.Depth != depth) continue;
                if (r.Header.Top >= slotTop - 0.5)
                {
                    // 顶端正好压在自己槽位下沿附近（收起钉住行后，它的祖级常常正好落到这个临界位置）：
                    // 如果这一行上一帧就钉在这里，就继续钉着它 —— 否则会在临界点上“脱钉→再钉”，
                    // 浮层因链变化整块隐藏/重建，看起来就是闪。它就在原位，副本与真行重合，看不出差别。
                    if (depth < _stickyVms.Count
                        && ReferenceEquals(r.Row.DataContext, _stickyVms[depth])
                        && r.Header.Top <= slotTop + 0.5)
                        pick = r;
                    break;                                  // 本行及后面都没被盖住 → 这一级不再往下找
                }
                if (!r.Row.HasItems || !r.Row.IsExpanded) continue;
                pick = r;
            }
            if (pick is null) break;                       // 这一级还没到，更深的级更到不了
            chain.Add(pick.Value);
            slotTop += pick.Value.Header.Height;
        }

        double stackH = slotTop;
        _stickyStackHeight = stackH;
        double offset = sv.VerticalOffset;
        double shift = 0;
        bool haveShift = false;

        if (rows.Count > 0)
        {
            // 行对齐（滚动以整行为单位）：把“钉住区下沿”对齐到最接近的某一行顶端，
            // 于是钉住区下面露出的总是整行，凑不满一屏时缺的那一行永远在窗口最下面。
            // 滚轮自己也会精确对齐（一格 = 一整行），这里主要兜住布局抖动留下的零头。
            // 注：收起钉住的行时“把它拉回钉住区下沿”是在 TreeViewItem_Collapsed 里当场做的。
            double bestTop = double.NaN, bestDist = double.MaxValue;
            foreach (var r in rows)
            {
                double d = Math.Abs(r.Header.Top - stackH);
                if (d < bestDist) { bestDist = d; bestTop = r.Header.Top; }
            }
            if (bestDist > 0.6) { shift = bestTop - stackH; haveShift = true; }
        }

        if (haveShift)
        {
            double target = offset + shift;
            // 阈值放宽到 0.5px：亚像素级的“对齐”没有视觉收益，却会反复触发滚动→布局→重算
            if (Math.Abs(shift) > 0.5 && target >= 0 && target <= sv.ScrollableHeight)
            {
                sv.ScrollToVerticalOffset(target);
                // 本帧还没重新布局，先把收集到的行整体平移，浮层位置当帧就是对的
                for (int i = 0; i < rows.Count; i++)
                    rows[i] = rows[i] with { Header = new Rect(rows[i].Header.X, rows[i].Header.Y - shift, rows[i].Header.Width, rows[i].Header.Height) };
                offset = target;
            }
        }
        ApplyStickyRows(rows, chain, sv);
    }

    /// <summary>读组行 VM 的“默认展开”标志（各类组 VM 同名属性，统一入口；非组行返回 null）。</summary>
    private static bool? GetExpandedFlag(object? vm) => vm switch
    {
        EmailNodeViewModel e => e.ExpandedByDefault,
        CustomerGroupViewModel c => c.ExpandedByDefault,
        ProductGroupViewModel p => p.ExpandedByDefault,
        IgnoredGroupViewModel i => i.ExpandedByDefault,
        _ => null
    };

    /// <summary>刷新浮层：内容变了才重建行；位置每次都按“顶出”公式重算。</summary>
    private void ApplyStickyRows(List<StickyRowInfo> rows, List<StickyRowInfo> chain, ScrollViewer sv)
    {
        if (chain.Count == 0)
        {
            if (_stickyVms.Count > 0)
            {
                _stickyVms.Clear();
                _stickyHeights.Clear();
                StickyRowsHost.Children.Clear();
            }
            StickyHost.Visibility = Visibility.Collapsed;
            return;
        }

        var vms = chain.Select(c => (object?)c.Row.DataContext).ToList();
        int common = 0;   // 与上一帧一致的前缀：这几个副本连元素都不动（“移除再插回”同样会有一帧空白 → 闪）
        while (common < vms.Count && common < _stickyVms.Count
               && ReferenceEquals(vms[common], _stickyVms[common])) common++;
        if (common < vms.Count || common < _stickyVms.Count)
        {
            _stickyVms.Clear();
            _stickyVms.AddRange(vms);
            if (StickyRowsHost.Children.Count > common)
                StickyRowsHost.Children.RemoveRange(common, StickyRowsHost.Children.Count - common);
            for (int i = common; i < vms.Count; i++)
            {
                var (slot, _, row) = GetStickyRow(i);
                row.DataContext = vms[i];
                row.Header = vms[i];
                // 展开状态绑到 VM（不能绑到树里那个容器：虚拟化会把容器回收复用，绑定就串到别的级别上去了）。
                // 点副本箭头 / 双击副本 → 写回 VM 的 ExpandedByDefault → 下面按 VM 把真实行同步过去。
                row.SetBinding(TreeViewItem.IsExpandedProperty, new Binding(nameof(EmailNodeViewModel.ExpandedByDefault))
                {
                    Source = vms[i],
                    Mode = BindingMode.TwoWay
                });
                StickyRowsHost.Children.Add(slot);
            }
        }

        double width = sv.ViewportWidth;
        double baseX = chain[0].Header.Left;
        int n = chain.Count;

        // 各槽位高度（= 真实行高）
        var heights = new double[n];
        for (int i = 0; i < n; i++) heights[i] = chain[i].Header.Height;
        _stickyHeights.Clear();
        _stickyHeights.AddRange(heights);

        // 各级“子树末尾”在视口里的位置：紧随其后的同级（或更外层）行的表头顶；
        // 找不到（子树还长、后面没有同级内容了）记 +∞，表示这一级不该动。
        var bounds = new double[n];
        for (int i = 0; i < n; i++)
        {
            int bi = FindBoundaryIndex(rows, chain[i]);
            bounds[i] = bi < 0 ? double.PositiveInfinity : rows[bi].Header.Top;
        }

        // 逐级卷出：三级→二级→一级依次上滑，滑出量正好等于自身行高（滑完被槽位裁掉）
        double[] slides = StickyLayout.ComputeSlides(heights, bounds);
        double slotTop = 0;
        for (int i = 0; i < n; i++)
        {
            var info = chain[i];
            double h = heights[i];
            double slide = slides[i];
            slotTop = i == 0 ? 0 : slotTop + heights[i - 1];

            var (slot, wrap, row) = GetStickyRow(i);
            // 副本上点箭头/双击改的是 VM，这里按 VM 找到树里当前那一行并把状态同步过去。
            // 不能直接用 chain[i].Row：虚拟化会把容器回收复用，那个容器对象可能已经代表别的行了。
            bool? wantExpanded = GetExpandedFlag(info.Row.DataContext);
            if (wantExpanded is bool we)
            {
                int ri = FindRowIndexByVm(rows, info.Row.DataContext);
                if (ri >= 0 && rows[ri].Row.IsExpanded != we)
                    rows[ri].Row.SetCurrentValue(TreeViewItem.IsExpandedProperty, we);
            }
            if (Math.Abs(slot.Width - width) > 0.5) slot.Width = width;
            if (Math.Abs(slot.Height - h) > 0.1) slot.Height = h;
            if (Math.Abs(wrap.Height - h) > 0.1) wrap.Height = h; // 白底正好盖住本行那一条
            slot.Margin = new Thickness(Math.Max(0, info.Header.Left - baseX), 0, 0, 0);
            // 最内层那行下面加一条分隔线，表示“钉住区到此为止”（滑出后线也一起收掉）
            wrap.BorderThickness = i == n - 1 && slide < h ? new Thickness(0, 0, 0, 1) : new Thickness(0);
            if (wrap.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform();
                wrap.RenderTransform = tt;
            }
            tt.Y = -slide;
            // 选中态要跟着真实行走：钉住行现在会盖住“刚爬到自己槽位”的真实行，只画自己的选中态才不会错位
            if (row.IsSelected != info.Row.IsSelected) row.IsSelected = info.Row.IsSelected;
            slot.Visibility = Visibility.Visible;
        }
        for (int i = chain.Count; i < _stickyPool.Count; i++)
            _stickyPool[i].Slot.Visibility = Visibility.Collapsed;
        StickyHost.Visibility = Visibility.Visible;
    }

    /// <summary>按 VM 在收集到的行里找序号（容器会被虚拟化回收，所以不能比容器对象）。</summary>
    private static int FindRowIndexByVm(List<StickyRowInfo> rows, object? vm)
    {
        if (vm == null) return -1;
        for (int i = 0; i < rows.Count; i++)
            if (ReferenceEquals(rows[i].Row.DataContext, vm)) return i;
        return -1;
    }

    /// <summary>
    /// 本行子树之后第一行（同级或更外层）在 rows 里的序号；没有（本行是最后一段内容）返回 -1。
    /// 它就是“把本行顶出去”的那一行：它滚到视口顶部时，本行刚好被顶得完全滚出。
    /// </summary>
    private static int FindBoundaryIndex(List<StickyRowInfo> rows, StickyRowInfo info)
    {
        int start = FindRowIndexByVm(rows, info.Row.DataContext);
        if (start < 0) return -1;
        for (int i = start + 1; i < rows.Count; i++)
            if (rows[i].Depth <= info.Depth) return i;
        return -1;
    }

    /// <summary>取（或新建）第 i 个浮层行：槽位（固定高度 + 裁剪）→ 不透明底色包装（随行一起上移）→ 与树中行同款样式的 TreeViewItem。
    /// 底色必须不透明：树里祖级行的行背景本身是透明的（只有根邮件/悬停/选中才有底色），
    /// 钉在顶上时下面的邮件会从字缝里透出来形成叠加感。包装跟着行走，所以卷出时空出的那段照旧露出下面的内容。</summary>
    private (Border Slot, Border Wrap, TreeViewItem Row) GetStickyRow(int i)
    {
        while (_stickyPool.Count <= i)
        {
            var row = new TreeViewItem
            {
                Style = (Style)FindResource("TreeViewItemGuideStyle"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                Focusable = false, // 浮层行只用于“看”和点选，不参与键盘焦点
                IsTabStop = false
            };
            row.PreviewMouseLeftButtonDown += StickyRow_PreviewMouseLeftButtonDown;
            // 模板靠 HasItems 决定左侧展开箭头是否显示：挂一个永远收起的占位子项，让副本也有箭头；
            // 真正的展开状态由下面 ApplyStickyRows 把 IsExpanded 双向绑到真实行，所以点箭头/双击副本都作用到真行。
            row.Items.Add(new TreeViewItem { Visibility = Visibility.Collapsed });
            var wrap = new Border
            {
                Background = StickyRowBackground, // 不透明：钉住行不能透出下面的滚动内容
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0xD9, 0xD9)),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SnapsToDevicePixels = true,
                Child = row
            };
            var slot = new Border
            {
                ClipToBounds = true,   // 行上滑时被自己的槽位裁掉
                Visibility = Visibility.Collapsed,
                Child = wrap
            };
            _stickyPool.Add((slot, wrap, row));
        }
        return _stickyPool[i];
    }

    /// <summary>点浮层行：同步选中对应的邮件/线索（右侧详情与“延迟已读”逻辑），但不滚动树——
    /// 真实行在视口上方，若把它滚回视野，刚钉住的行就又消失了。</summary>
    private void StickyRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TreeViewItem row) return;
        foreach (var (_, _, other) in _stickyPool) other.IsSelected = ReferenceEquals(other, row);
        if (row.DataContext is EmailNodeViewModel ev) _vm.SelectEmail(ev);
    }

    /// <summary>按文档顺序收集可见的行、表头矩形与层级深度。返回 true 表示已越过 limit、可以停止。
    /// 只走到表头在视口顶部以下 limit 像素处为止（更靠下的行永远只会算出 need=0，用不着）；
    /// 并跳过已隐藏（被虚拟化回收）的容器——它们的坐标是残留值，会把“边界行”算错。</summary>
    private static bool CollectRows(ItemsControl parent, Visual sv, int depth, double limit, List<StickyRowInfo> rows)
    {
        foreach (var item in parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem tvi) continue;
            if (tvi.IsVisible && TryGetHeaderRect(tvi, sv, out var r))
            {
                rows.Add(new StickyRowInfo(tvi, r, depth));
                if (r.Top > limit) return true; // 后面的行更靠下，不必再找
            }
            if (CollectRows(tvi, sv, depth + 1, limit, rows)) return true;
        }
        return false;
    }

    /// <summary>取某行“表头”（模板里的 Bd Border）相对滚动容器的矩形；未布局完成时返回 false。</summary>
    private static bool TryGetHeaderRect(TreeViewItem row, Visual ancestor, out Rect rect)
    {
        rect = Rect.Empty;
        if (row.Template?.FindName("Bd", row) is not FrameworkElement header || header.ActualHeight <= 0)
            return false;
        try
        {
            rect = new Rect(header.TransformToAncestor(ancestor).Transform(new Point(0, 0)), header.RenderSize);
            return true;
        }
        catch
        {
            return false; // 尚未连接到可视树
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        _vm.SearchText = "";
    }

    /// <summary>检索框中按 Esc：清空检索内容并停留在检索框，便于重新输入。</summary>
    private void SearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        if (!string.IsNullOrEmpty(_vm.SearchText)) _vm.SearchText = "";
    }

    /// <summary>菜单“检索…”：聚焦按键栏的检索框并全选，便于直接输入关键字。</summary>
    private void FocusSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    /// <summary>展开层次（视图 → 展开层次）：一次性动作，只展开到目标层次，不持久化、不勾选；之后由用户操作决定展开状态。</summary>
    private async void SetExpandDepth_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || !int.TryParse(mi.Tag as string, out var depth)) return;
        Mouse.OverrideCursor = Cursors.Wait; // 切换时显示等待光标
        try
        {
            await Task.Yield(); // 先让等待光标渲染出来
            // 一次性动作：只显式逐层应用展开状态，不写 _vm.ExpandDepth（不持久化为“当前层次”）
            // 等容器就绪后显式逐层应用展开状态，应用完成后再恢复光标
            // 这里刻意不 await（BeginInvoke 无异步等待）：用 _ = 显式丢弃以防后续误加 await
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                TreeView.UpdateLayout();
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    ApplyExpandDepth(depth);
                    Mouse.OverrideCursor = null;
                    _vm.StatusText = $"展开层次已设为：{depth switch { 1 => "只显示用户名称", 2 => "显示到产品名称", 3 => "显示到线索首邮件", _ => "显示所有邮件" }}";
                }));
            }));
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            App.Log("SetExpandDepth", ex);   // 展开层次失败：日志留痕，光标保持可用
        }
    }

    /// <summary>显式按展开层次设置各层节点的 IsExpanded（不依赖容器绑定的重新求值）。</summary>
    private void ApplyExpandDepth(int depth)
    {
        void Walk(ItemsControl parent)
        {
            foreach (var item in parent.Items)
            {
                if (parent.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem tvi) continue;
                tvi.IsExpanded = item switch
                {
                    CustomerGroupViewModel => depth >= 2,
                    ProductGroupViewModel => depth >= 3,
                    EmailNodeViewModel => depth >= 4,
                    _ => tvi.IsExpanded
                };
                Walk(tvi);
            }
        }
        Walk(TreeView);
    }

    /// <summary>右键菜单打开时，动态填充「设置产品/设置客户」子菜单的候选列表。</summary>
    private void ContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || menu.DataContext is not EmailNodeViewModel ev) return;
        ResetContextMenuState(menu);
        // 星标菜单项文字随当前状态切换（根与非根都适用）
        if (menu.FindName("StarMenuItem") is MenuItem starMi)
            starMi.Header = ev.IsStarred ? "取消星标" : "星标";
        // 忽略菜单项文字随当前状态切换（已忽略 → 重新纳入分析），图标同步切换：
        // 已忽略 = 眼睛+加号（绿，重新纳入分析）；未忽略 = 眼睛划掉（红，忽略此邮件）。
        // 注意：菜单定义在 DataTemplate 里，FindName 按 x:Name 可能找不到（与“上传日志”同理），
        // 失败时按 Header 遍历 Items（兼容菜单实例复用：header 可能已是“忽略此邮件”或“重新纳入分析”）。
        if (FindIgnoreMenuItem(menu) is MenuItem ignoreMi)
        {
            ignoreMi.Header = ev.IsIgnored ? "重新纳入分析" : "忽略此邮件";
            if (ignoreMi.Icon is System.Windows.Shapes.Path icon)
            {
                icon.Data = ev.IsIgnored ? IconGeometryRestore : IconGeometryIgnore;
                icon.Fill = ev.IsIgnored ? IconBrushRestore : IconBrushIgnore;
            }
        }
        // 上传日志：根/子邮件都可用（链接只用线索级信息：客服邮箱 + 工单号）
        // 注意：菜单定义在 DataTemplate 里，FindName 按 x:Name 可能找不到，改用按 Header 遍历 Items（更可靠）
        if (FindMenuItem(menu, "上传日志") is MenuItem uploadMi)
        {
            var supportEmail = ResolveSupportEmail(ev);
            var ticket = ev.ThreadOwner.TicketNumber;
            string? reason = null;
            if (string.IsNullOrWhiteSpace(ticket)) reason = "该线索没有工单号，无法上传日志";
            else if (string.IsNullOrEmpty(supportEmail)) reason = "未找到客服邮箱";
            else if (IsCnMailbox(supportEmail)) reason = "客服邮箱为 .cn 域名，不支持上传日志";
            uploadMi.IsEnabled = reason == null;
            uploadMi.ToolTip = reason ?? $"打开上传链接给 {supportEmail}（工单 {ticket}）";
            if (reason != null) _vm.StatusText = $"[上传日志] {reason}"; // 诊断：置灰时在状态栏提示原因
        }
        // 子邮件 或 已忽略邮件：只保留通用项（回复此邮件/复制工单号/星标/上传日志/忽略，前 5 项），
        // 其余线索级项（设置状态/全部已读/设置产品客户/清空元数据）隐藏。
        // 已忽略邮件不属于任何线索，线索级操作无意义。
        // 注意：ContextMenu 实例会被虚拟化容器复用，不能 Remove（会被永久删掉），每次打开先由
        // ResetContextMenuState 统一复位可见性，这里只做 Collapsed。
        if (!ev.IsRoot || ev.IsIgnored)
        {
            foreach (var it in menu.Items.Cast<object>().Skip(5))
                if (it is System.Windows.FrameworkElement fe) fe.Visibility = Visibility.Collapsed;
            return;
        }
        // 目标集合：右键线索在 Ctrl/Shift 选中集内 → 应用到整个选中集；否则仅当前线索
        var targets = _vm.SelectedThreadIds.Contains(ev.Email.ThreadId)
            ? _vm.SelectedThreadIds.ToList()
            : new List<long> { ev.Email.ThreadId };
        // 无工单号的线索（多为自动回复/通知，非正式工单）：状态存不住且无意义，禁用“手工设置状态”，
        // 只保留 AI 总结 与 忽略（忽略在通用项区，本就不受影响）
        if (string.IsNullOrWhiteSpace(ev.ThreadOwner.TicketNumber))
            DisableManualStatusItems(menu);
        var setProduct = FindMenuItem(menu, "设置产品");
        var setEnterprise = FindMenuItem(menu, "设置客户");
        if (setProduct != null) PopulateMetaMenu(setProduct, targets, ev, isProduct: true);
        if (setEnterprise != null) PopulateMetaMenu(setEnterprise, targets, ev, isProduct: false);
    }

    private static MenuItem? FindMenuItem(ItemsControl parent, string header) =>
        parent.Items.OfType<MenuItem>().FirstOrDefault(m => (string?)m.Header == header);

    /// <summary>右键菜单会被虚拟化容器复用：每次打开先把上一次的隐藏/置灰状态全部复位，
    /// 否则子邮件上隐藏过的线索级菜单项会在根邮件上永久消失、置灰过的“设置状态”会一直点不了。</summary>
    private static void ResetContextMenuState(ContextMenu menu)
    {
        foreach (var item in menu.Items)
        {
            if (item is not System.Windows.FrameworkElement fe) continue;
            fe.Visibility = Visibility.Visible;
            if (fe is MenuItem mi)
            {
                mi.IsEnabled = true;
                mi.ToolTip = null;
                if (string.Equals((string?)mi.Header, "设置状态", StringComparison.Ordinal))
                    foreach (var sub in mi.Items.OfType<MenuItem>())
                    {
                        if (string.Equals((string?)sub.Header, "✍ 手工输入…", StringComparison.Ordinal)) continue;
                        sub.IsEnabled = true;
                        sub.ToolTip = null;
                    }
                if (string.Equals((string?)mi.Header, "上传日志", StringComparison.Ordinal)) mi.ToolTip = null;
            }
        }
    }

    /// <summary>无工单号线索：禁用“设置状态”子菜单下除 AI 总结外的状态项（AI 总结与忽略仍可用）。</summary>
    private static void DisableManualStatusItems(ContextMenu menu)
    {
        var setStatus = FindMenuItem(menu, "设置状态");
        if (setStatus == null) return;
        const string tip = "该线索没有工单号（非正式工单），无法手工设置状态；可 AI 总结或忽略";
        foreach (var it in setStatus.Items.OfType<MenuItem>())
        {
            if (string.Equals((string?)it.Header, "AI 总结", StringComparison.Ordinal)) continue;
            it.IsEnabled = false;
            it.ToolTip = tip;
        }
    }

    /// <summary>在右键菜单中定位“忽略此邮件/重新纳入分析”项：优先按 x:Name（模板作用域内可用时），
    /// 失败则按 Header 遍历（兼容 DataTemplate 中 ContextMenu 的 FindName 失效，以及实例复用后 header 已变化）。</summary>
    private static MenuItem? FindIgnoreMenuItem(ContextMenu menu)
    {
        if (menu.FindName("IgnoreMenu") is MenuItem byName) return byName;
        return menu.Items.OfType<MenuItem>().FirstOrDefault(m =>
            (string?)m.Header == "忽略此邮件" || (string?)m.Header == "重新纳入分析");
    }

    private void PopulateMetaMenu(MenuItem sub, List<long> targets, EmailNodeViewModel ev, bool isProduct)
    {
        sub.Items.Clear();
        var names = isProduct ? App.Workflow.GetKnownProducts() : App.Workflow.GetKnownEnterprises();
        var current = isProduct ? ev.Email.Product : ev.Email.Enterprise;
        var multi = targets.Count > 1;
        if (multi)
            sub.Header = (isProduct ? "设置产品" : "设置客户") + $"（{targets.Count} 条）";

        // 顶部提供“手工输入…”，允许输入候选列表里没有的自定义名称
        var manual = new MenuItem { Header = "✍ 手工输入…", Tag = (targets, isProduct) };
        manual.Click += SetMetaManual_Click;
        sub.Items.Add(manual);
        if (names.Count > 0) sub.Items.Add(new Separator());

        foreach (var name in names)
        {
            var mi = new MenuItem
            {
                Header = name,
                IsCheckable = true,
                IsChecked = string.Equals(name, current, StringComparison.Ordinal),
                Tag = (targets, name, isProduct)
            };
            mi.Click += SetMetaDirect_Click;
            sub.Items.Add(mi);
        }
        sub.IsEnabled = true; // 手工输入兜底：即使没有候选名称也允许设置
    }

    /// <summary>
    /// async void 事件处理器的统一兵底：捕获未预期异常 → 写日志 + 状态栏提示。
    /// 否则异常只能冒到全局 DispatcherUnhandledException，用户既看不到提示也难定位。
    /// </summary>
    private async Task RunUiHandlerAsync(string name, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            App.Log(name, ex);
            _vm.StatusText = $"操作失败：{ex.Message}";
        }
    }

    /// <summary>点击候选列表中的名称：直接设置。</summary>
    private async void SetMetaDirect_Click(object sender, RoutedEventArgs e)
    {
        await RunUiHandlerAsync("SetMetaDirect", async () =>
        {
            if (sender is not MenuItem mi || mi.Tag is not (List<long> targets, string name, bool isProduct)) return;
            await ApplyMetaAsync(targets, name, isProduct);
        });
    }

    /// <summary>点击“手工输入…”：弹出输入框，用自定义名称设置。</summary>
    private async void SetMetaManual_Click(object sender, RoutedEventArgs e)
    {
        await RunUiHandlerAsync("SetMetaManual", async () =>
        {
            if (sender is not MenuItem mi || mi.Tag is not (List<long> targets, bool isProduct)) return;
            var win = new TicketManager.Views.MetaInputWindow(isProduct) { Owner = this };
            if (win.ShowDialog() != true) return;
            var name = win.InputName.Trim();
            if (string.IsNullOrEmpty(name))
            {
                _vm.StatusText = "未输入名称，已取消设置";
                return;
            }
            await ApplyMetaAsync(targets, name, isProduct);
        });
    }

    /// <summary>把目标线索的产品/客户设置为指定名称（直接设置与手工输入共用）。</summary>
    private async Task ApplyMetaAsync(List<long> targets, string name, bool isProduct)
    {
        try
        {
            // 先记录被设置线索的根邮件 Id（线程重建后 ThreadId 会变，邮件 Id 稳定），用于保持选中
            var rootEmailIds = _vm.GetRootEmailIds(targets);
            MetaLog($"开始: targets=[{string.Join(",", targets)}] name={name} isProduct={isProduct} rootEmailIds=[{string.Join(",", rootEmailIds)}]");
            var product = isProduct ? name : "";
            var enterprise = isProduct ? "" : name;
            // 后台：更新数据库（Emails + Threads 表，只动目标线程，不重建整个线程表）
            await Task.Run(() =>
            {
                foreach (var id in rootEmailIds)
                    App.Workflow.SetThreadMetaByRootEmail(id, product, enterprise);
            });
            // UI 线程：在现有树中增量移动线索节点，不重建整棵树（避免窗口跳转/闪烁），并保持选中
            _vm.MoveThreadsToGroups(rootEmailIds, product, enterprise);
            // 若被移动的线索就是“当前选中”线索：保持选中不变，并把 TreeView 高亮拉回、滚动到它的新显示位置
            // （从旧分组 Remove 时 TreeView 会自动把选中跳到下一个节点，需要重新定位选中）
            var curRootId = _vm.SelectedThread?.Children.FirstOrDefault(c => c.IsRoot)?.Email.Id ?? 0;
            if (curRootId > 0 && rootEmailIds.Contains(curRootId) && _vm.SelectedEmail is { } sel)
                SelectAndScrollToEmail(sel);
            MetaLog($"移动后 目标分组=" + (rootEmailIds.Count > 0 ? FindGroupOfRoot(rootEmailIds[0]) : "无"));
            _vm.StatusText = $"已为 {targets.Count} 条线索设置 {(isProduct ? "产品：" + name : "客户：" + name)}";
        }
        catch (Exception ex)
        {
            App.Log("SetMeta", ex);
            _vm.StatusText = "设置失败：" + ex.Message;
        }
    }

    /// <summary>返回指定根邮件所在客户分组名（诊断用；找不到返回 ?）。</summary>
    private string FindGroupOfRoot(long rootEmailId)
    {
        foreach (var cust in _vm.Customers)
            foreach (var prod in cust.Products)
                foreach (var r in prod.Threads)
                    if (r.IsRoot && r.Email.Id == rootEmailId)
                        return cust.Name + "/" + prod.Name;
        return "?";
    }

    /// <summary>写设置诊断日志到 %AppData%\TicketManager\metaset.log。</summary>
    private void MetaLog(string msg)
    {
        try
        {
            File.AppendAllText(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "TicketManager", "metaset.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n");
        }
        catch
        {
            // 写日志失败只能忽略：不能再调 App.Log（同样会写文件，失败会递归）
        }
    }

    /// <summary>设置产品/客户后：定位指定根邮件所在线索并滚动选中（复用跳转新邮件的容器就绪机制）。</summary>
    private void SelectRootEmailById(long rootEmailId)
    {
        if (rootEmailId <= 0) return;
        EmailNodeViewModel? target = null;
        foreach (var cust in _vm.Customers)
            foreach (var prod in cust.Products)
                foreach (var root in prod.Threads)
                    if (root.IsRoot && root.Email.Id == rootEmailId)
                    {
                        target = root;
                        break;
                    }
        if (target == null) return;
        SelectAndScrollToEmail(target);
    }



    private async void ClearMeta_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.Tag is not EmailNodeViewModel ev) return;
        var emailId = ev.Email.Id;
        // SetEmailMeta 会重建线索并写库（几百毫秒到数秒），放后台线程，避免右键菜单点完界面僵住。
        try
        {
            await Task.Run(() => App.Workflow.SetEmailMeta(emailId, "", ""));
            ReloadPreservingExpansion();
        }
        catch (Exception ex)
        {
            App.Log("ClearMeta", ex);
            MessageBox.Show(this, $"清除元数据失败：{ex.Message}", "清空元数据", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetStatus_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not EmailNodeViewModel ev) return;
        var status = (string)mi.Header;
        // 手工设置状态：弹出输入框填写理由（AI 归纳意见作为默认内容，可修改；下次选中该线索时显示）
        var win = new TicketManager.Views.StatusReasonWindow(status, ev.ThreadOwner?.Thread.StatusReason ?? "", ev.ThreadOwner?.Thread.StatusSummary ?? "")
        {
            Owner = this
        };
        if (win.ShowDialog() == true)
            _vm.SetThreadStatusByRootEmail(ev.Email.Id, status, win.Reason);
    }

    /// <summary>导出右键范围（客户/产品）内的所有线索为 CSV：工单号/名称/客户/产品/开始时间/最后更新/AI状态/AI详情。</summary>
    private async void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi) return;
        var threads = CollectScopeThreads(mi.Tag, out var scopeName);
        if (threads == null) return;
        await ExportCsvCoreAsync(threads, scopeName);
    }

    /// <summary>主菜单：按当前选中范围（客户/产品）导出线索为 CSV，无选中则全部。</summary>
    private async void ExportAllCsv_Click(object sender, RoutedEventArgs e)
        => await ExportCsvCoreAsync(ResolveExportScope(out var scopeName), scopeName);

    /// <summary>CSV 导出主体：对话框 + 写文件 + 完成提示。写盘放后台线程，期间窗口显示等待光标。</summary>
    private async Task ExportCsvCoreAsync(List<TicketThread> threads, string scopeName)
    {
        if (threads.Count == 0)
        {
            MessageBox.Show(this, "该范围内没有线索可导出。", "导出 CSV", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "导出线索为 CSV",
            Filter = "CSV 文件 (*.csv)|*.csv",
            FileName = $"线索导出_{ExportService.SanitizeFileName(scopeName)}_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        if (dlg.ShowDialog(this) != true) return;

        var previousCursor = Cursor;
        Cursor = Cursors.Wait;
        IsEnabled = false;
        try
        {
            // 文件写入交给 ExportService（与 Excel 导出共用表头/取值）；写完后才弹提示
            await Task.Run(() => ExportService.WriteCsv(threads, dlg.FileName));
            ShowExportComplete(dlg.FileName, threads.Count);
        }
        catch (Exception ex)
        {
            App.Log("ExportCsv", ex);
            MessageBox.Show(this, $"导出失败：{ex.Message}", "导出 CSV", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsEnabled = true;
            Cursor = previousCursor;
        }
    }

    /// <summary>收集右键范围（客户/产品）内的所有线索；scopeName 为文件名范围名（产品时含上级企业名）。</summary>
    private List<TicketThread>? CollectScopeThreads(object? tag, out string scopeName)
    {
        scopeName = "";
        var threads = new List<TicketThread>();
        switch (tag)
        {
            case CustomerGroupViewModel cust:
                scopeName = cust.Name;
                foreach (var p in cust.Products)
                    foreach (var root in p.Threads)
                        threads.Add(root.ThreadOwner.Thread);
                break;
            case ProductGroupViewModel prod:
                scopeName = prod.Name;
                foreach (var root in prod.Threads)
                    threads.Add(root.ThreadOwner.Thread);
                // 产品名前面带上所属上级企业名，便于区分不同企业下的同名产品
                foreach (var cust in _vm.Customers)
                    if (cust.Products.Contains(prod))
                    {
                        scopeName = $"{cust.Name}_{prod.Name}";
                        break;
                    }
                break;
            default:
                return null;
        }
        return threads.Distinct().OrderByDescending(t => t.LastActivity).ToList();
    }

    /// <summary>收集当前树中全部线索（主菜单“导出全部”用）。</summary>
    private List<TicketThread> CollectAllThreads(out string scopeName)
    {
        scopeName = "全部";
        var threads = new List<TicketThread>();
        foreach (var cust in _vm.Customers)
            foreach (var p in cust.Products)
                foreach (var root in p.Threads)
                    threads.Add(root.ThreadOwner.Thread);
        return threads.Distinct().OrderByDescending(t => t.LastActivity).ToList();
    }

    /// <summary>当前选中的客户/产品节点（主菜单导出范围用）；选中其他节点则为 null（导出全部）。</summary>
    private object? _exportScopeTag;

    /// <summary>主菜单导出范围：当前选中客户/产品 → 该范围；否则全部线索。</summary>
    private List<TicketThread> ResolveExportScope(out string scopeName)
    {
        if (_exportScopeTag is CustomerGroupViewModel or ProductGroupViewModel)
            return CollectScopeThreads(_exportScopeTag, out scopeName)!;
        return CollectAllThreads(out scopeName);
    }

    /// <summary>主菜单“导出”菜单项文本随当前选中范围动态更新。</summary>
    private void UpdateExportMenuText()
    {
        var (csv, xlsx) = _exportScopeTag switch
        {
            CustomerGroupViewModel cg => ($"导出该企业（{cg.Name}）的线索为 CSV", $"导出该企业（{cg.Name}）的线索为 Excel"),
            ProductGroupViewModel pg => ($"导出该产品（{pg.Name}）的线索为 CSV", $"导出该产品（{pg.Name}）的线索为 Excel"),
            _ => ("导出全部线索为 CSV", "导出全部线索为 Excel")
        };
        ExportCsvMenuItem.Header = csv;
        ExportExcelMenuItem.Header = xlsx;
    }

    /// <summary>导出右键范围（客户/产品）内的所有线索为 Excel，按状态给整行着色。</summary>
    private async void ExportExcel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi) return;
        var threads = CollectScopeThreads(mi.Tag, out var scopeName);
        if (threads == null) return;
        await ExportExcelCoreAsync(threads, scopeName);
    }

    /// <summary>主菜单：按当前选中范围（客户/产品）导出线索为 Excel，无选中则全部。</summary>
    private async void ExportAllExcel_Click(object sender, RoutedEventArgs e)
        => await ExportExcelCoreAsync(ResolveExportScope(out var scopeName), scopeName);

    /// <summary>Excel 导出主体：对话框 + 写 xlsx（按状态整行着色）+ 完成提示；写盘放后台线程。</summary>
    private async Task ExportExcelCoreAsync(List<TicketThread> threads, string scopeName)
    {
        if (threads.Count == 0)
        {
            MessageBox.Show(this, "该范围内没有线索可导出。", "导出 Excel", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "导出线索为 Excel",
            Filter = "Excel 文件 (*.xlsx)|*.xlsx",
            FileName = $"线索导出_{ExportService.SanitizeFileName(scopeName)}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
        };
        if (dlg.ShowDialog(this) != true) return;

        var previousCursor = Cursor;
        Cursor = Cursors.Wait;
        IsEnabled = false;
        try
        {
            await Task.Run(() => ExportService.WriteExcel(threads, dlg.FileName));
            ShowExportComplete(dlg.FileName, threads.Count);
        }
        catch (Exception ex)
        {
            App.Log("ExportExcel", ex);
            MessageBox.Show(this, $"导出失败：{ex.Message}", "导出 Excel", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsEnabled = true;
            Cursor = previousCursor;
        }
    }


    /// <summary>导出成功提示框：显示导出条数与路径，可点击“打开文件”直接打开 CSV。</summary>
    private void ShowExportComplete(string file, int count)
    {
        var win = new Window
        {
            Title = "导出完成",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    new TextBlock
                    {
                        Text = $"已导出 {count} 条线索到：\n{file}",
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 18)
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children =
                        {
                            new Button
                            {
                                Content = "打开文件", Width = 90, Padding = new Thickness(6, 3, 6, 3),
                                IsDefault = true, Margin = new Thickness(0, 0, 10, 0)
                            },
                            new Button { Content = "关闭", Width = 80, Padding = new Thickness(6, 3, 6, 3), IsCancel = true }
                        }
                    }
                }
            }
        };
        // 给按钮挂事件
        if (win.Content is StackPanel panel &&
            panel.Children[1] is StackPanel buttons)
        {
            if (buttons.Children[0] is Button openBtn)
                openBtn.Click += (_, _) => OpenExportedFile(file);
            if (buttons.Children[1] is Button closeBtn)
                closeBtn.Click += (_, _) => win.Close();
        }
        win.ShowDialog();
    }

    /// <summary>用系统默认程序打开导出的文件。</summary>
    private static void OpenExportedFile(string path)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开文件：{ex.Message}", "打开文件", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>上次跳转的新邮件 Id（用于从其后继续，避免清除 IsNew 后集合缩短导致跳过）。</summary>
    private long _lastJumpedEmailId;

    /// <summary>收集树中所有新同步的邮件节点（按当前树遍历顺序）。</summary>
    private List<EmailNodeViewModel> CollectNewMailNodes()
    {
        var list = new List<EmailNodeViewModel>();
        if (_vm.FlatThreadMode)
        {
            foreach (var root in _vm.FlatThreads) CollectNew(root, list);
        }
        else
        {
            foreach (var cust in _vm.Customers)
                foreach (var prod in cust.Products)
                    foreach (var root in prod.Threads)
                        CollectNew(root, list);
        }
        return list;
    }

    private static void CollectNew(EmailNodeViewModel n, List<EmailNodeViewModel> list)
    {
        if (n.IsNew) list.Add(n);
        foreach (var c in n.Children) CollectNew(c, list);
    }

    /// <summary>“仅打开工单”开启且线索被手工标记为已结束（已解决/已关闭/已合并）：对根节点播放淡出+行高收缩，
    /// 让下方内容平滑上移而非瞬间跳位，完成后就地移除（隐藏）。</summary>
    private void OnClosedThreadFadeOut(EmailNodeViewModel node)
    {
        var tvi = FindTreeViewItem(TreeView, node);
        if (tvi == null) { _vm.ApplyFilterInPlace(); return; } // 容器未生成（极少见）→ 直接移除
        PlayCollapseAnimation(tvi, () =>
        {
            // 收缩结束：不匹配当前过滤的线索被就地移除；若期间状态被改回（应保留）则恢复显示
            _vm.ApplyFilterInPlace();
            if (_vm.IsThreadDisplayed(node.ThreadOwner.Thread))
            {
                tvi.BeginAnimation(UIElement.OpacityProperty, null);
                tvi.Opacity = 1.0;
            }
        });
    }

    /// <summary>右键“忽略此邮件”：先对该邮件行播放与关闭一致的淡出+行收缩动画，动画结束再真正落库并就地合并。</summary>
    private void OnIgnoreFadeOut(EmailNodeViewModel node)
    {
        var tvi = FindTreeViewItem(TreeView, node);
        if (tvi == null) { _vm.ConfirmIgnoreEmail(node); return; }
        PlayCollapseAnimation(tvi, () => _vm.ConfirmIgnoreEmail(node));
    }

    /// <summary>对指定行播放“淡出 + 行高收缩到 0”动画（下方内容随之平滑上移）；动画结束（属性已复位）回调 onCompleted。</summary>
    private static void PlayCollapseAnimation(TreeViewItem tvi, Action onCompleted)
    {
        double h = tvi.ActualHeight;
        // 行内容先快速淡出，掩盖收缩过程中的裁切残影
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(150));
        if (h <= 1)
        {
            fade.Completed += (_, _) => onCompleted();
            tvi.BeginAnimation(UIElement.OpacityProperty, fade);
            return;
        }

        // 固定当前行高并裁掉溢出，再把行高从 h 平滑收缩到 0 → 下方行随之平滑上移
        tvi.Height = h;
        tvi.ClipToBounds = true;
        var collapse = new System.Windows.Media.Animation.DoubleAnimation(h, 0.0, TimeSpan.FromMilliseconds(520))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn
            }
        };
        collapse.Completed += (_, _) =>
        {
            tvi.BeginAnimation(FrameworkElement.HeightProperty, null);
            tvi.ClearValue(FrameworkElement.HeightProperty);
            tvi.ClipToBounds = false;
            onCompleted();
        };
        tvi.BeginAnimation(UIElement.OpacityProperty, fade);
        tvi.BeginAnimation(FrameworkElement.HeightProperty, collapse);
    }

    /// <summary>按 DataContext 在 TreeView 中递归查找对应的 TreeViewItem 容器。</summary>
    private static TreeViewItem? FindTreeViewItem(ItemsControl parent, object data)
    {
        if (parent.ItemContainerGenerator.ContainerFromItem(data) is TreeViewItem direct) return direct;
        foreach (var item in parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem tvi) continue;
            if (FindTreeViewItem(tvi, data) is { } found) return found;
        }
        return null;
    }

    /// <summary>增量合并（同步/排序）后：重新在 TreeView 中选中并滚动到恢复的选中节点，保持选中不变。</summary>
    private void RestoreSelectionInTree()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_vm.SelectedEmail is { } ev) SelectAndScrollToEmail(ev);
        }));
    }

    /// <summary>执行“跳转新邮件”：跳到下一条新同步的邮件并滚动选中（选中后延迟 1 秒自动清除其新标记）。</summary>
    private void JumpNewMail()
    {
        var nodes = CollectNewMailNodes();
        if (nodes.Count == 0)
        {
            _lastJumpedEmailId = 0;
            _vm.StatusText = "没有新同步的邮件";
            return;
        }
        // 从上一次跳转的邮件之后继续（按邮件 Id 定位）：跳转会清除该邮件 IsNew、集合随之缩短，
        // 若用“下标 +1”会因为列表变短而错位跳过一个（隔一个跳一个）
        var start = nodes.FindIndex(n => n.Email.Id == _lastJumpedEmailId);
        var next = (start + 1) % nodes.Count;
        var node = nodes[next];
        _lastJumpedEmailId = node.Email.Id;
        SelectAndScrollToEmail(node);
        _vm.StatusText = $"已跳转到新邮件（{next + 1}/{nodes.Count}）";
    }

    /// <summary>展开所在 客户/产品 分组（或“已忽略的邮件”大类）并滚动选中指定邮件节点。</summary>
    private void SelectAndScrollToEmail(EmailNodeViewModel node)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            // 被忽略邮件：位于“已忽略的邮件”顶层大类下，展开该大类即可
            foreach (var g in _vm.IgnoredGroups)
            {
                if (!g.Emails.Any(e => ReferenceEquals(e, node))) continue;
                if (TreeView.ItemContainerGenerator.ContainerFromItem(g) is TreeViewItem gTvi)
                    gTvi.IsExpanded = true;
                break;
            }
            foreach (var cust in _vm.Customers)
            {
                bool found = false;
                foreach (var prod in cust.Products)
                {
                    if (!prod.Threads.Any(t => ContainsNode(t, node))) continue;
                    found = true;
                    if (TreeView.ItemContainerGenerator.ContainerFromItem(cust) is TreeViewItem cTvi)
                    {
                        cTvi.IsExpanded = true;
                        if (cTvi.ItemContainerGenerator.ContainerFromItem(prod) is TreeViewItem pTvi)
                            pTvi.IsExpanded = true;
                    }
                    break;
                }
                if (found) break;
            }
            // 展开分组后，子节点的 TreeViewItem 容器是异步生成的：
            // 逐轮展开目标邮件节点的祖先链、强制布局并定位选中；容器未就绪时重试数轮，
            // 直到定位成功（树刚重建后容器生成需要多轮布局），否则新分组折叠、用户看不到变化
            RetrySelectAndScroll(node, 8);
        }));
    }

    /// <summary>展开目标邮件祖先链 + 强制布局 + 定位选中；容器未就绪时重试，确保最终定位成功。</summary>
    private void RetrySelectAndScroll(EmailNodeViewModel node, int attemptsLeft)
    {
        if (attemptsLeft <= 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            ExpandEmailAncestors(TreeView, node);
            TreeView.UpdateLayout();
            if (!SelectAndScroll(TreeView, node))
                RetrySelectAndScroll(node, attemptsLeft - 1);
        }));
    }

    /// <summary>展开包含目标邮件的祖先邮件节点，确保其子容器生成、目标可见可定位。</summary>
    private static void ExpandEmailAncestors(ItemsControl parent, EmailNodeViewModel target)
    {
        foreach (var item in parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem tvi) continue;
            if (item is EmailNodeViewModel ev && !ReferenceEquals(ev, target) && ContainsNode(ev, target))
            {
                tvi.IsExpanded = true;
                ExpandEmailAncestors(tvi, target);
                return;
            }
            ExpandEmailAncestors(tvi, target);
        }
    }

    private static bool ContainsNode(EmailNodeViewModel root, EmailNodeViewModel target)
    {
        if (ReferenceEquals(root, target)) return true;
        return root.Children.Any(c => ContainsNode(c, target));
    }

    /// <summary>在 TreeView 中定位并选中、滚动到指定邮件节点。</summary>
    private static bool SelectAndScroll(ItemsControl parent, EmailNodeViewModel target)
    {
        foreach (var item in parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem tvi) continue;
            if (item is EmailNodeViewModel ev && ReferenceEquals(ev, target))
            {
                if (tvi.Parent is TreeViewItem ptvi) ptvi.IsExpanded = true;
                tvi.IsSelected = true;
                // 仅当目标不在可视区域内才滚动：已可见的节点保持原位，避免重建后抖动/位置变化
                ScrollIntoViewIfNeeded(tvi);
                return true;
            }
            if (SelectAndScroll(tvi, target)) return true;
        }
        return false;
    }

    /// <summary>仅当目标 TreeViewItem 不在 TreeView 可视区域内时才 BringIntoView（保持已可见节点的显示位置）。</summary>
    private static void ScrollIntoViewIfNeeded(TreeViewItem tvi)
    {
        var sv = FindTreeScrollViewer(tvi);
        if (sv == null) { tvi.BringIntoView(); return; }
        try
        {
            tvi.UpdateLayout();
            var p = tvi.TransformToAncestor(sv).Transform(new Point(0, 0));
            double top = p.Y;
            double bottom = top + tvi.ActualHeight;
            if (top >= 0 && bottom <= sv.ViewportHeight) return; // 已完整可见 → 不滚动
        }
        catch { /* 布局未就绪，按需滚动兜底 */ }
        tvi.BringIntoView();
    }

    /// <summary>从节点向上查找最近的 ScrollViewer（TreeView 内部的滚动容器）。</summary>
    private static ScrollViewer? FindTreeScrollViewer(DependencyObject d)
    {
        while (d != null && d is not ScrollViewer)
            d = VisualTreeHelper.GetParent(d);
        return d as ScrollViewer;
    }



    private async void RegenerateStatus_Click(object sender, RoutedEventArgs e)
    {
        await RunUiHandlerAsync("RegenerateStatus", async () =>
        {
            if (sender is not MenuItem mi || mi.Tag is not EmailNodeViewModel ev) return;
            await _vm.RegenerateThreadStatusAsync(ev.Email.Id);
        });
    }

    /// <summary>右键“回复此邮件”：打开回复窗口（可选收信人=客服/客户接口人，另一个自动作为抄送）。</summary>
    private void ReplyTicket_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not EmailNodeViewModel ev) return;
        var win = new Views.ReplyTicketWindow(App.Workflow, ev.Email);
        win.Owner = this;
        win.ShowDialog();
    }

    /// <summary>右键“全部已读”：把该线索内所有新同步邮件标记为已读。</summary>
    /// <summary>视图菜单“智能整理”：已结束的线索/产品/企业收起，进行中的（需关注的）展开。</summary>
    private void SmartCollapse_Click(object sender, RoutedEventArgs e)
    {
        Mouse.OverrideCursor = Cursors.Wait; // 智能整理/展开较耗时，先显示忙碌光标
        try
        {
            void Walk(ItemsControl parent)
            {
                foreach (var item in parent.Items)
                {
                    if (parent.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem tvi) continue;
                    bool? expand = item switch
                    {
                        CustomerGroupViewModel c => !IsCustomerAllClosed(c),   // 有进行中 → 展开；全部结束 → 收起
                        ProductGroupViewModel p => !IsProductAllClosed(p),
                        // 线索：仅“未结束 且 有新邮件”才展开；无新邮件的进行中线索也保持折叠
                        EmailNodeViewModel ev when ev.IsRoot => !MainViewModel.IsThreadInactive(ev.ThreadOwner.Thread) && ev.ThreadOwner.HasNewMail,
                        _ => null
                    };
                    if (expand.HasValue) tvi.IsExpanded = expand.Value;
                    Walk(tvi);
                }
            }
            Walk(TreeView);
            _vm.StatusText = "已智能整理：结束的收起、进行中的展开";
            // 等布局/渲染完成后再恢复光标（展开大量节点时渲染较耗时）
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                TreeView.UpdateLayout();
                Mouse.OverrideCursor = null;
            }));
        }
        catch
        {
            Mouse.OverrideCursor = null;
        }
    }

    /// <summary>产品下所有线索都已结束。</summary>
    private static bool IsProductAllClosed(ProductGroupViewModel p)
        => p.Threads.Count > 0 && p.Threads.All(r => MainViewModel.IsThreadInactive(r.ThreadOwner.Thread));

    /// <summary>企业下所有产品都已结束。</summary>
    private static bool IsCustomerAllClosed(CustomerGroupViewModel c)
        => c.Products.Count > 0 && c.Products.All(IsProductAllClosed);

    /// <summary>企业行右键“重新获取 Logo”：忽略失败缓存，重新联网按域名抓取该客户的 Logo。</summary>
    private void RefreshCompanyLogo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not CustomerGroupViewModel cust) return;
        _vm.RefreshCompanyLogos(force: true, onlyCompany: cust.Name);
        _vm.StatusText = $"正在联网获取「{cust.Name}」的 Logo…";
    }

    /// <summary>企业行右键“重命名企业”：先让 AI 推断正式名称候选供选择，再把该企业下所有线索的企业名称改为新名称（产品不变）。</summary>
    private async void RenameEnterprise_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not CustomerGroupViewModel cust) return;
        var roots = cust.Products.SelectMany(p => p.Threads).ToList();
        if (roots.Count == 0) return;
        var rootEmailIds = roots.Select(r => r.Email.Id).ToList();

        // 用 AI 查询该企业可能对应的正式名称候选（连同相关域名一并提供，失败则无候选，仍可手动输入）
        var suggestions = new List<string>();
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            _vm.StatusText = "正在查询企业正式名称候选…";
            await Task.Yield();
            var relatedDomains = CollectDomainsForEnterprise(cust);
            using var ai = new TicketManager.Services.DeepSeekService(App.Workflow.Config);
            var list = await ai.SuggestEnterpriseNamesAsync(cust.Name, relatedDomains);
            if (list != null) suggestions = list;
        }
        catch (Exception ex)
        {
            App.Log("RenameEnterprise.Suggest", ex); // AI 建议失败则无候选（仍可手输），但要留痕
        }
        finally { Mouse.OverrideCursor = null; }

        var box = new TextBox { Text = cust.Name, Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(4) };
        var listBox = new ListBox
        {
            Margin = new Thickness(0, 6, 0, 0),
            MaxHeight = 150,
            ItemsSource = suggestions,
            Visibility = suggestions.Count > 0 ? Visibility.Visible : Visibility.Collapsed
        };
        listBox.SelectionChanged += (_, _) => { if (listBox.SelectedItem is string s) box.Text = s; };
        var okBtn = new Button { Content = "确定", Width = 80, Padding = new Thickness(6, 3, 6, 3), IsDefault = true };
        var cancelBtn = new Button { Content = "取消", Width = 80, Padding = new Thickness(6, 3, 6, 3), IsCancel = true, Margin = new Thickness(10, 0, 0, 0) };
        var win = new Window
        {
            Title = "重命名企业",
            Width = 400,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    new TextBlock { Text = $"将把企业名称「{cust.Name}」改为：", TextWrapping = TextWrapping.Wrap },
                    new TextBlock
                    {
                        Text = "AI 建议的正式名称（点选自动填入）：",
                        Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2B7DE9")),
                        Margin = new Thickness(0, 12, 0, 0),
                        Visibility = suggestions.Count > 0 ? Visibility.Visible : Visibility.Collapsed
                    },
                    listBox,
                    box,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Children = { okBtn, cancelBtn } }
                }
            }
        };
        okBtn.Click += (_, _) => win.DialogResult = true;
        cancelBtn.Click += (_, _) => win.DialogResult = false;
        if (win.ShowDialog() != true) return;
        var newName = box.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, cust.Name, StringComparison.Ordinal)) return;

        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            await Task.Yield();
            // product 传空串 → 只更新企业，不改产品
            await Task.Run(() => _vm.SetMetaForThreads(rootEmailIds, "", newName));
            ReloadPreservingExpansion();
            _vm.StatusText = $"已把企业「{cust.Name}」更名为「{newName}」（{roots.Count} 条线索）";
        }
        catch (Exception ex)
        {
            _vm.StatusText = "更名失败：" + ex.Message;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    /// <summary>收集某企业相关的邮箱域名：域名→企业映射表反查 + 该企业下所有线索邮件参与者的域名（去重）。</summary>
    private static List<string> CollectDomainsForEnterprise(CustomerGroupViewModel cust)
    {
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 1) 域名→企业 映射表反查（该企业对应的域名）
        foreach (var kv in App.Workflow.Config.DomainEnterpriseMappings)
            if (string.Equals(kv.Value, cust.Name, StringComparison.OrdinalIgnoreCase))
                domains.Add(kv.Key);
        // 2) 该企业下所有线索邮件的参与者域名
        foreach (var p in cust.Products)
            foreach (var root in p.Threads)
                foreach (var email in root.ThreadOwner.Thread.Emails)
                {
                    AddAddressDomains(domains, email.FromAddress);
                    AddAddressDomains(domains, email.ToAddresses);
                    AddAddressDomains(domains, email.CcAddresses);
                }
        return domains.OrderBy(x => x).Take(20).ToList();
    }

    /// <summary>把地址串（分号/逗号分隔）中的邮箱域名加入集合。</summary>
    private static void AddAddressDomains(HashSet<string> set, string addresses)
    {
        if (string.IsNullOrWhiteSpace(addresses)) return;
        foreach (var addr in addresses.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var at = addr.IndexOf('@');
            if (at >= 0 && at < addr.Length - 1)
            {
                var d = addr[(at + 1)..].Trim().ToLowerInvariant();
                if (d.Length > 0) set.Add(d);
            }
        }
    }

    /// <summary>客户/产品右键菜单打开时：填充“设置产品/设置客户”子菜单，统一应用到该范围内所有线索。</summary>
    private void GroupContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var roots = new List<EmailNodeViewModel>();
        switch (menu.DataContext)
        {
            case CustomerGroupViewModel cust:
                foreach (var p in cust.Products)
                    foreach (var root in p.Threads) roots.Add(root);
                break;
            case ProductGroupViewModel prod:
                foreach (var root in prod.Threads) roots.Add(root);
                break;
            default:
                return;
        }
        if (roots.Count == 0) return;
        var targets = roots.Select(r => r.Email.ThreadId).ToList();
        var ev = roots[0]; // 用首个线索作为“当前值”参考（勾选显示）
        var setProduct = FindMenuItem(menu, "设置产品");
        var setEnterprise = FindMenuItem(menu, "设置客户");
        if (setProduct != null) PopulateMetaMenu(setProduct, targets, ev, isProduct: true);
        if (setEnterprise != null) PopulateMetaMenu(setEnterprise, targets, ev, isProduct: false);
    }

    /// <summary>客户/产品右键“全部已读”：把该范围内所有线索的所有邮件标记为已读。</summary>
    private void GroupSeen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi) return;
        var roots = new List<EmailNodeViewModel>();
        switch (mi.Tag)
        {
            case CustomerGroupViewModel cust:
                foreach (var p in cust.Products)
                    foreach (var root in p.Threads) roots.Add(root);
                break;
            case ProductGroupViewModel prod:
                foreach (var root in prod.Threads) roots.Add(root);
                break;
            default:
                return;
        }
        if (roots.Count == 0) return;
        _vm.MarkGroupSeen(roots);
        _vm.StatusText = "已将该范围内的所有线索标记为已读";
    }

    private void MarkThreadSeen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not EmailNodeViewModel ev) return;
        _vm.MarkThreadSeen(ev.Email.ThreadId);
        _vm.StatusText = "已将该线索全部邮件标记为已读";
    }

    /// <summary>右键“复制工单号”：把当前线索的工单号复制到剪贴板。</summary>
    private void CopyTicketNumber_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not EmailNodeViewModel ev) return;
        var ticket = ev.ThreadOwner.TicketNumber;
        if (string.IsNullOrWhiteSpace(ticket))
        {
            _vm.StatusText = "该线索没有工单号";
            return;
        }
        // 剪贴板可能被其它进程独占，SetText 会抛 COMException；失败时提示而不是让右键菜单崩掉
        try
        {
            Clipboard.SetText(ticket);
            _vm.StatusText = $"已复制工单号：{ticket}";
        }
        catch (Exception ex)
        {
            App.Log("CopyTicket", ex);
            _vm.StatusText = "复制失败：剪贴板被其它程序占用，请重试";
        }
    }

    /// <summary>右键“上传日志”：打开客服的上传日志链接（代入客服邮箱与工单号），
    /// 形如 https://bonitas.zohocorp.com/#to=客服邮箱&amp;ticketid=工单号。仅客服邮箱为非 .cn 域名时可用。</summary>
    private void UploadLog_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not EmailNodeViewModel ev) return;
        var email = ResolveSupportEmail(ev);
        var ticket = ev.ThreadOwner.TicketNumber;
        if (string.IsNullOrWhiteSpace(ticket) || string.IsNullOrEmpty(email) || IsCnMailbox(email))
        {
            _vm.StatusText = "该线索不支持上传日志（客服邮箱为 .cn 域名或无工单号）";
            return;
        }
        try
        {
            var url = $"https://bonitas.zohocorp.com/#to={email}&ticketid={ticket}";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            _vm.StatusText = $"已打开上传日志链接：{email}（工单 {ticket}）";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开链接：{ex.Message}", "上传日志", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>线索的客服邮箱：取线索邮件里出现的客服邮箱（发件/收件/抄送都算），
    /// 优先级为“客服发给我们的（From）＞我们发给客服的（To）＞只是被抄送的（Cc）”，同级取时间上最后出现的那个。
    /// 不能笼统地“取最后出现的那个”：抄送里常混进别名/别国支持（例如 support@manageengine.cn 只是被抄在 Cc 里），
    /// 会把本单真正的客服邮箱顶掉 —— 现象就是“上传日志”被误判成 .cn 而置灰。
    /// 客服邮箱 = 关注的客服邮箱，或未关注但符合厂商支持邮箱规则（@前含 support、@后含 manageengine/zohocorp）。</summary>
    private static string ResolveSupportEmail(EmailNodeViewModel ev)
    {
        var support = App.Workflow.MonitoredAddresses;
        var byFrom = new List<string>();   // 客服发给我们的（最可信：本单的客服就是用这个邮箱在跟我们谈）
        var byTo = new List<string>();     // 我们发给客服的
        var byCc = new List<string>();     // 只是被抄送的（多为别名/别国支持，不代表本单客服）
        foreach (var email in ev.ThreadOwner.Thread.Emails.OrderBy(x => x.DateSent))
        {
            if (IsSupportAddress(email.FromAddress, support)) byFrom.Add(email.FromAddress);
            foreach (var a in SplitAddresses(email.ToAddresses))
                if (IsSupportAddress(a, support)) byTo.Add(a);
            foreach (var a in SplitAddresses(email.CcAddresses))
                if (IsSupportAddress(a, support)) byCc.Add(a);
        }
        if (byFrom.Count > 0) return byFrom[^1];
        if (byTo.Count > 0) return byTo[^1];
        return byCc.Count > 0 ? byCc[^1] : "";
    }

    /// <summary>是否客服邮箱：关注的客服邮箱，或未关注但符合厂商支持邮箱规则（@前含 support、@后含 manageengine/zohocorp）。</summary>
    private static bool IsSupportAddress(string addr, IReadOnlyList<string> monitored)
    {
        if (string.IsNullOrWhiteSpace(addr)) return false;
        if (monitored.Any(m => string.Equals(m, addr, StringComparison.OrdinalIgnoreCase))) return true;
        var at = addr.IndexOf('@');
        if (at <= 0 || at == addr.Length - 1) return false;
        var domain = addr[(at + 1)..];
        return addr[..at].Contains("support", StringComparison.OrdinalIgnoreCase) &&
               (domain.Contains("manageengine", StringComparison.OrdinalIgnoreCase) ||
                domain.Contains("zohocorp", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SplitAddresses(string s) =>
        (s ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>邮箱域名是否以 .cn 结尾（.cn/.com.cn 等中文域名；上传日志仅对非 .cn 客服邮箱有效）。</summary>
    private static bool IsCnMailbox(string email)
    {
        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1) return false;
        return email[(at + 1)..].EndsWith(".cn", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>点击邮件行星标图标：切换该邮件星标。</summary>
    private void ToggleStar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EmailNodeViewModel ev)
            _vm.ToggleStar(ev);
    }

    /// <summary>右键“星标/取消星标”：切换该邮件星标。</summary>
    private void ToggleStarMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is EmailNodeViewModel ev)
            _vm.ToggleStar(ev);
    }

    /// <summary>右键“忽略此邮件/取消忽略”：切换该邮件的忽略状态（忽略后不加入线索，收集到“被忽略的邮件”分组）。</summary>
    private void IgnoreEmail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is EmailNodeViewModel ev)
            _vm.ToggleIgnoreEmail(ev);
    }

    /// <summary>附件右键“打开”：下载并系统默认应用打开。</summary>
    private void OpenAttachmentMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string name)
            _vm.OpenAttachmentCommand.Execute(name);
    }

    /// <summary>附件右键“保存…”：弹出另存为对话框保存附件。</summary>
    private void SaveAttachmentMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string name)
            _vm.SaveAttachmentCommand.Execute(name);
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var asm = System.Reflection.Assembly.GetExecutingAssembly();
        var ver = asm.GetName().Version?.ToString(3) ?? "?";
        // 构建号：以可执行文件的编译时间作为构建时间戳
        var build = File.Exists(asm.Location)
            ? File.GetLastWriteTime(asm.Location).ToString("yyyyMMdd.HHmm")
            : "?";
        MessageBox.Show(this,
            "工单邮件管理器\n\n" +
            $"版本 {ver}（构建 {build}）\n\n" +
            "通过 Zoho Mail REST API 同步工单邮件，自动解析主题、按工单归组线程，" +
            "并用 AI 提炼标题、总结工单状态，按 客户/产品 组织展示。",
            "关于", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>重建树时保留各节点的展开/折叠状态、滚动位置，保持“当前选中”线索选中且显示位置不变。</summary>
    private void ReloadPreservingExpansion()
    {
        var expanded = new HashSet<string>();
        CaptureExpanded(TreeView, "", expanded);
        // 记录当前滚动位置：重建后恢复，保持原可视区域（不滚动到选中，避免窗口抖动/位置跳变）
        double prevOffset = -1;
        if (FindScrollViewer(TreeView) is { } sv) prevOffset = sv.VerticalOffset;
        _vm.Reload();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            RestoreExpanded(TreeView, "", expanded);
            // 展开状态恢复后，多轮把滚动位置恢复到原位，让当前窗口显示内容（含选中线索）保持不变
            RestoreScrollOffset(prevOffset);
        }));
    }

    /// <summary>在布局稳定后把 TreeView 滚动位置恢复到指定偏移（容器延迟生成，需多轮重试直到生效）。</summary>
    private void RestoreScrollOffset(double offset, int attempts = 8)
    {
        if (offset < 0 || attempts <= 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (FindScrollViewer(TreeView) is { } sv)
            {
                sv.ScrollToVerticalOffset(offset);
                // 目标偏移尚未生效（容器/布局未就绪），继续重试
                if (Math.Abs(sv.VerticalOffset - offset) > 0.5)
                    RestoreScrollOffset(offset, attempts - 1);
            }
        }));
    }

    /// <summary>向下查找第一个 ScrollViewer（TreeView 的滚动容器）。</summary>
    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found)
                return found;
        return null;
    }

    private static string KeyOf(object item) => item switch
    {
        CustomerGroupViewModel c => "c:" + c.Name,
        ProductGroupViewModel p => "p:" + p.Name,
        EmailNodeViewModel e => "e:" + e.Email.Id,
        _ => "?"
    };

    private static void CaptureExpanded(ItemsControl items, string prefix, HashSet<string> set)
    {
        foreach (var item in items.Items)
        {
            var key = prefix + "/" + KeyOf(item);
            if (items.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem tvi)
            {
                if (tvi.IsExpanded)
                {
                    set.Add(key);
                    CaptureExpanded(tvi, key, set);
                }
            }
        }
    }

    private static void RestoreExpanded(ItemsControl items, string prefix, HashSet<string> set)
    {
        foreach (var item in items.Items)
        {
            var key = prefix + "/" + KeyOf(item);
            if (items.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem tvi)
            {
                if (set.Contains(key)) tvi.IsExpanded = true;
                RestoreExpanded(tvi, key, set);
            }
        }
    }
}
