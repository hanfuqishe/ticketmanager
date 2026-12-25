using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TicketManager.Models;
using TicketManager.Services;

namespace TicketManager.ViewModels;

public enum TreeSortMode { Time, Product, Customer }

public record SortOption(string Label, TreeSortMode Mode);

/// <summary>运行日志条目：状态栏（窗口最下行）显示过的消息 + 时间戳，供“运行日志”窗口回看。</summary>
public record LogEntry(string Time, string Message);

public class MainViewModel : ViewModelBase
{
    private readonly WorkflowService _workflow;
    private List<TicketThread> _threads = new();
    private TreeSortMode _sortMode = TreeSortMode.Time;
    private SortOption _selectedSort = null!;

    /// <summary>根邮件 Id → 所在客户/产品分组与根节点：合并新线索时用 O(1) 查找，
    /// 避免每个新线程都对整棵树扫一遍（原先首轮 1500 条线索 ≈ O(N²)）。</summary>
    private readonly Dictionary<long, RootLocation> _rootIndex = new();
    private sealed record RootLocation(CustomerGroupViewModel Customer, ProductGroupViewModel Product, EmailNodeViewModel Root);

    /// <summary>本次合并中被改过的分组：合并结束后统一重排，避免每插入一条线索就 Remove/Insert 三层集合。</summary>
    private readonly HashSet<ProductGroupViewModel> _dirtyProducts = new();
    private readonly HashSet<CustomerGroupViewModel> _dirtyCustomers = new();

    /// <summary>客户 Logo：AI 推断官网域名 + 官网/favicon 下载 + 本地缩放缓存（AI 不直接生成图片）。</summary>
    private CompanyLogoService? _logoService;
    private DeepSeekService? _logoAi;
    private int _logoRefreshRunning;
    private int _logoRefreshPending;

    /// <summary>当前新邮件（未读）数量，托盘角标显示用。</summary>
    public int NewEmailCount => _threads.Sum(t => t.Emails.Count(e => e.IsNew));

    private ObservableCollection<CustomerGroupViewModel> _customers = new();
    public ObservableCollection<CustomerGroupViewModel> Customers => _customers;

    /// <summary>树最底部的“已忽略的邮件”顶层大类（独立于客户分组，用专门图标）。</summary>
    private ObservableCollection<IgnoredGroupViewModel> _ignoredGroups = new();
    public ObservableCollection<IgnoredGroupViewModel> IgnoredGroups => _ignoredGroups;

    /// <summary>平铺线索模式下的根节点集合（按线索最后更新时间/所选排序排列；与树形模式共用同一批节点对象）。</summary>
    private ObservableCollection<EmailNodeViewModel> _flatThreads = new();
    public ObservableCollection<EmailNodeViewModel> FlatThreads => _flatThreads;

    private bool _flatThreadMode;
    /// <summary>线索组织模式：false=树形（客户→产品→线索）；true=平铺（线索为一级，展开即邮件；标题前加“公司 · 产品”）。</summary>
    public bool FlatThreadMode
    {
        get => _flatThreadMode;
        set
        {
            if (_flatThreadMode == value) return;
            _flatThreadMode = value;
            _workflow.SetFlatThreadMode(value);
            RebuildTree();
            OnPropertyChanged();
        }
    }

    /// <summary>重建客户分组集合。必须在原集合实例上 Clear+Add（而非替换引用）：
    /// 树的 ItemsSource 是 CompositeCollection 中的 CollectionContainer，它持有的是本集合实例的固定引用，
    /// 替换引用（new ObservableCollection）会使其永远看不到新数据（树空白）。同批次内 Clear+Add 一起执行，
    /// UI 在下一个布局周期统一渲染，不会产生闪烁。</summary>
    private void ReplaceCustomers(IEnumerable<CustomerGroupViewModel> items)
    {
        _customers.Clear();
        foreach (var i in items) _customers.Add(i);
        // 整棵树换了对象：清空脏分组并重建根索引，否则旧索引会指向已被丢弃的节点
        _dirtyCustomers.Clear();
        _dirtyProducts.Clear();
        RebuildRootIndex();
    }

    public ObservableCollection<SortOption> SortOptions { get; } = new()
    {
        new("按时间（最新在前）", TreeSortMode.Time),
        new("按产品名称", TreeSortMode.Product),
        new("按客户名称", TreeSortMode.Customer),
    };

    private int _expandDepth = 3;
    /// <summary>默认展开层次：1=只显示用户名称，2=显示到产品名称，3=显示到线索首邮件（默认），4=显示所有邮件。</summary>
    public int ExpandDepth
    {
        get => _expandDepth;
        set
        {
            if (!Set(ref _expandDepth, Math.Clamp(value, 1, 4))) return;
            OnPropertyChanged(nameof(IsExpandDepth1));            OnPropertyChanged(nameof(IsExpandDepth2));
            OnPropertyChanged(nameof(IsExpandDepth3));
            OnPropertyChanged(nameof(IsExpandDepth4));
            _workflow.SetExpandDepth(_expandDepth); // 持久化，重启后保留
            ApplyExpandDepthToVm(); // 只更新现有 VM 的展开标志（不重建整棵树，更快）
        }
    }
    public bool IsExpandDepth1 => ExpandDepth == 1;
    public bool IsExpandDepth2 => ExpandDepth == 2;
    public bool IsExpandDepth3 => ExpandDepth == 3;
    public bool IsExpandDepth4 => ExpandDepth == 4;

    /// <summary>按当前展开层次更新树中所有节点的 ExpandedByDefault（复用现有 VM，避免重建树导致卡顿）。</summary>
    public void ApplyExpandDepthToVm()
    {
        foreach (var cust in Customers)
        {
            cust.ExpandedByDefault = ExpandDepth >= 2;
            foreach (var prod in cust.Products)
            {
                prod.ExpandedByDefault = ExpandDepth >= 3;
                foreach (var root in prod.Threads)
                    SetEmailExpandDepth(root, ExpandDepth);
            }
        }
    }

    public SortOption SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (value == null || !Set(ref _selectedSort, value)) return;
            _sortMode = value.Mode;
            RebuildTree();
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (Set(ref _isBusy, value))
                OnPropertyChanged(nameof(BusyVisibility));
        }
    }
    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;

    // ---- 进度条（百分比）----
    private double _progressValue;
    /// <summary>当前进度百分比 0-100（有具体进度时）。</summary>
    public double ProgressValue { get => _progressValue; set => Set(ref _progressValue, value); }

    private bool _progressIndeterminate = true;
    /// <summary>无具体进度（扫描/等待等）时为 true，进度条用持续滚动模式。</summary>
    public bool ProgressIndeterminate { get => _progressIndeterminate; set => Set(ref _progressIndeterminate, value); }

    /// <summary>进度条旁的百分比文字（如 “35%”）；无具体进度时为空。</summary>
    public string ProgressPercentText => ProgressIndeterminate ? "" : $"{Math.Round(ProgressValue)}%";

    private string _statusText = "就绪";
    public string StatusText
    {
        get => _statusText;
        set { if (Set(ref _statusText, value)) AppendLog(value); }
    }

    /// <summary>进度日志节流用：上次把进度消息写入运行日志的时间。下载阶段每封邮件都会上报一次进度，
    /// 若每次都追加日志，一次同步会往 Logs 里塞上千条无意义记录并持续刷新 UI。</summary>
    private DateTime _lastProgressLogAt = DateTime.MinValue;

    /// <summary>运行日志上限：长期运行时丢弃最旧条目，避免内存无限增长。</summary>
    private const int MaxLogEntries = 20000;

    /// <summary>状态栏消息的完整历史（供“运行日志”窗口查看；默认窗口不显示）。</summary>
    public ObservableCollection<LogEntry> Logs { get; } = new();

    /// <summary>把状态栏消息追加到运行日志（非 UI 线程时切到 UI 线程再追加）。</summary>
    private void AppendLog(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        void Add()
        {
            Logs.Add(new LogEntry(DateTime.Now.ToString("HH:mm:ss"), message));
            while (Logs.Count > MaxLogEntries) Logs.RemoveAt(0);
        }
        var app = Application.Current;
        if (app == null || app.Dispatcher.CheckAccess()) Add();
        else app.Dispatcher.BeginInvoke(new Action(Add));
    }

    /// <summary>清空运行日志（日志窗口“清空”按钮）。</summary>
    public void ClearLogs() => Logs.Clear();

    private string _searchText = "";
    /// <summary>检索关键字：只匹配线索根邮件的主题（原主题与 AI 翻译），变化时即时过滤重建树。</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (Set(ref _searchText, value))
                RebuildTree();
        }
    }

    // ===== 树过滤开关（仅新邮件 / 仅星标 / 仅打开工单 / 显示被忽略）=====

    /// <summary>过滤开关切换：就地增量应用过滤（不整树重建）。只移除不匹配分支、补插重新匹配的分支，
    /// 保留现有可见节点与其展开状态——整树重建会让新容器按默认层级渲染，导致部分已展开分支收起/整树闪烁。
    /// 与自动同步的 MergeThreads 同一机制；_threads（全量、未变）直接作为“目标线程表”传入。
    /// 公开：淡出动画完成后由主窗口调用以移除被标记为已结束的线索。</summary>
    public void ApplyFilterInPlace()
    {
        if (_threads == null) { RebuildTree(); return; }
        MergeThreads(_threads);
    }

    private bool _newMailOnly;
    /// <summary>“仅新邮件”过滤：只显示含有新同步邮件的线索（切换时就地增删，保留展开）。</summary>
    public bool NewMailOnly
    {
        get => _newMailOnly;
        set
        {
            if (Set(ref _newMailOnly, value))
                ApplyFilterInPlace();
        }
    }

    private bool _starredOnly;
    /// <summary>“仅星标”过滤：只显示含有星标邮件的线索（切换时就地增删，保留展开）。</summary>
    public bool StarredOnly
    {
        get => _starredOnly;
        set
        {
            if (Set(ref _starredOnly, value))
                ApplyFilterInPlace();
        }
    }

    private bool _showIgnored;
    /// <summary>“显示被忽略的邮件”开关：勾选后在树最底部显示“被忽略的邮件”分组（默认不显示）。</summary>
    public bool ShowIgnored
    {
        get => _showIgnored;
        set
        {
            if (Set(ref _showIgnored, value))
                ApplyFilterInPlace();
        }
    }

    private bool _openOnly = true; // 默认开启：只显示“打开”（未关闭/未解决/未合并）的工单，启动即生效
    /// <summary>“仅显示打开的工单”过滤：勾选后隐藏 已解决/已完成/已关闭/合并或拆分为其他工单 的线索（切换时就地增删，保留展开）。</summary>
    public bool OpenOnly
    {
        get => _openOnly;
        set
        {
            if (Set(ref _openOnly, value))
                ApplyFilterInPlace();
        }
    }

    /// <summary>
    /// 线索是否匹配检索关键字（留空显示全部）。
    /// 匹配范围：线索工单号 + 线程内任意邮件的主题/AI 标题。
    /// 根邮件（首封报障）往往不含工单号（工单号在客服后续回复才加入主题），因此不能只匹配根邮件主题。
    /// </summary>
    private bool MatchesSearch(TicketThread t)
    {
        if (string.IsNullOrWhiteSpace(_searchText)) return true;
        var q = _searchText.Trim();
        if (t.TicketNumber.Contains(q, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var e in t.Emails)
            if (e.Subject.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.AiTitle.Contains(q, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>线索内是否存在新同步的邮件（“仅新邮件”过滤依据）。</summary>
    private static bool HasNewMail(TicketThread t) => t.Emails.Any(e => e.IsNew);

    /// <summary>线索是否匹配当前全部过滤（检索关键字 + 仅新邮件 + 仅星标 + 仅打开工单）。
    /// 建树（RebuildTree）与同步后增量合并（MergeThreads）必须用同一套条件，
    /// 否则同步会把不匹配过滤的线索也插进树，表现为“同步后退出过滤状态”。</summary>
    private bool MatchesFilter(TicketThread t)
        => MatchesSearch(t) && (!_newMailOnly || HasNewMail(t)) && (!_starredOnly || t.Emails.Any(e => e.Starred))
           // “仅打开工单”：已结束的线索隐藏；但若它有新邮件（可能是刚关闭后又有回复/通知）则仍显示，直到新邮件看完
           && (!_openOnly || !IsThreadInactive(t) || HasNewMail(t));

    /// <summary>线程当前是否应显示在树中（与过滤条件一致）。供主窗口在淡出动画结束后判断该线程的去留。</summary>
    public bool IsThreadDisplayed(TicketThread t) => MatchesFilter(t);

    private ThreadViewModel? _selectedThread;
    public ThreadViewModel? SelectedThread
    {
        get => _selectedThread;
        set
        {
            if (Set(ref _selectedThread, value))
            {
                OnPropertyChanged(nameof(SelectedThreadHeader));
                OnPropertyChanged(nameof(SelectedThreadSummary));
                OnPropertyChanged(nameof(SelectedSummaryBorder));
                OnPropertyChanged(nameof(SelectedSummaryBackground));
                OnPropertyChanged(nameof(SelectedStatusReason));
                OnPropertyChanged(nameof(SelectedStatusReasonDisplay));
                OnPropertyChanged(nameof(HasStatusReason));
            }
        }
    }

    private EmailNodeViewModel? _selectedEmail;
    public EmailNodeViewModel? SelectedEmail
    {
        get => _selectedEmail;
        set
        {
            if (Set(ref _selectedEmail, value))
            {
                OnPropertyChanged(nameof(SelectedEmailTitle));
                OnPropertyChanged(nameof(SelectedEmailMeta));
                OnPropertyChanged(nameof(SelectedEmailBody));
                OnPropertyChanged(nameof(EmailBodyDisplay));
                RefreshSelectedAttachments();
                CheckInlineImagesBackfill(); // 历史邮件选中时回填正文内嵌图片
                ResetTranslation();
            }
        }
    }

    // ---- 详情页邮件正文字体（来自配置；主菜单“设置→字体…”保存后刷新）----
    public string EmailFontFamily => _workflow.Config.EmailFontFamily;
    public double EmailFontSize => _workflow.Config.EmailFontSize;
    public string EmailFontColor => _workflow.Config.EmailFontColor;
    /// <summary>正文颜色画刷缓存：解析只做一次（原先每次取属性都重新解析，配置非法时还会反复抛异常）。</summary>
    private Brush? _fontColorBrush;

    public Brush EmailFontColorBrush
    {
        get
        {
            if (_fontColorBrush != null) return _fontColorBrush;
            try
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_workflow.Config.EmailFontColor));
                brush.Freeze(); // 冻结后跨线程可用，渲染更快
                _fontColorBrush = brush;
            }
            catch (Exception ex)
            {
                App.Log("EmailFontColor", ex); // 配置里的颜色字符串非法：回退黑色并留痕
                _fontColorBrush = Brushes.Black;
            }
            return _fontColorBrush;
        }
    }

    /// <summary>配置变更后丢弃画刷缓存，下次取用时按新颜色重建。</summary>
    public void InvalidateFontColorBrush()
    {
        _fontColorBrush = null;
        OnPropertyChanged(nameof(EmailFontColorBrush));
    }

    /// <summary>已尝试过“回填正文内嵌图片”的邮件 Id（避免每次选中都重复调 Zoho API）。</summary>
    private readonly HashSet<long> _inlineChecked = new();

    /// <summary>历史邮件（BodyText 无图片占位符）选中时：触发一次内嵌图片回填（重新拉取 HTML 提取并保存图片）。</summary>
    private void CheckInlineImagesBackfill()
    {
        var email = SelectedEmail?.Email;
        var id = SelectedEmail?.Email.Id ?? 0;
        if (email == null || id <= 0) return;
        if (TicketManager.Models.InlineImage.HasPlaceholder(email.BodyText)) return; // 新同步已提取
        if (!_inlineChecked.Add(id)) return; // 每封只尝试一次（失败不标记，允许下次重试）
        _ = BackfillInlineImagesAsync(id);
    }

    /// <summary>后台回填选中邮件的内嵌图片；成功后更新内存正文并刷新显示（图片在正文对应位置出现）。</summary>
    private async Task BackfillInlineImagesAsync(long emailId)
    {
        var r = await _workflow.EnsureInlineImagesAsync(emailId);
        if (r.NewBody == null) return;
        if (SelectedEmail?.Email.Id != emailId) return; // 用户已切换邮件
        SelectedEmail.Email.BodyText = r.NewBody;
        OnPropertyChanged(nameof(SelectedEmailBody));
        OnPropertyChanged(nameof(EmailBodyDisplay));
        OnPropertyChanged(nameof(IsEmailEnglish));
        OnPropertyChanged(nameof(TranslateButtonVisibility));
    }

    /// <summary>当前选中邮件的附件名列表（仅显示，点击时按需下载并打开）。</summary>
    public ObservableCollection<string> SelectedEmailAttachments { get; } = new();

    /// <summary>当前选中邮件是否有附件（控制附件列表显隐）。</summary>
    public bool HasAttachments => SelectedEmailAttachments.Count > 0;

    /// <summary>当前选中邮件无附件（控制“（无附件）”提示显隐，让附件区始终可见）。</summary>
    public bool HasNoAttachments => SelectedEmailAttachments.Count == 0;

    /// <summary>已尝试过“按需回填附件元数据”的邮件 Id（避免无附件的邮件每次选中都重复调 Zoho API）。</summary>
    private readonly HashSet<long> _attachmentsChecked = new();

    private void RefreshSelectedAttachments()
    {
        SelectedEmailAttachments.Clear();
        var atts = SelectedEmail?.Email.Attachments;
        if (atts != null)
            foreach (var a in atts)
                if (!string.IsNullOrWhiteSpace(a.Name))
                    SelectedEmailAttachments.Add(a.Name);
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasNoAttachments));
        // 历史 Zoho 邮件（增量同步不重下，无附件元数据）：选中时按需回填一次附件名
        var id = SelectedEmail?.Email.Id ?? 0;
        if (id > 0 && (atts?.Count ?? 0) == 0 && _attachmentsChecked.Add(id))
            _ = EnsureAttachmentsAsync(id);
    }

    /// <summary>后台回填选中邮件的附件元数据；完成后若用户仍停留该邮件则刷新附件区显示。</summary>
    private async Task EnsureAttachmentsAsync(long emailId)
    {
        var atts = await _workflow.EnsureAttachmentsAsync(emailId);
        if (atts == null)
        {
            // 回填失败（如 Zoho 限流/网络）：移除“已尝试”标记，允许下次选中时重试
            _attachmentsChecked.Remove(emailId);
            return;
        }
        if (atts.Count == 0) return; // 确认无附件，保留标记不再重复调用
        if (SelectedEmail?.Email.Id != emailId) return; // 用户已切换邮件，不打扰
        RefreshSelectedAttachments();
    }

    public string SelectedThreadHeader => SelectedThread?.Header ?? "未选择工单";
    public string SelectedThreadSummary =>
        SelectedThread?.Summary ?? "从左侧选择一条工单线索，查看邮件往来与智能总结。";

    /// <summary>选中线索的手工状态理由（无则空串，右侧总结区显示）。</summary>
    public string SelectedStatusReason => SelectedThread?.Thread.StatusReason ?? "";

    /// <summary>手工状态理由显示文本（带前缀；无理由时为空）。</summary>
    public string SelectedStatusReasonDisplay =>
        string.IsNullOrEmpty(SelectedStatusReason) ? "" : $"📝 手工设置理由：{SelectedStatusReason}";

    /// <summary>是否存在手工状态理由（控制右侧显示）。</summary>
    public bool HasStatusReason => !string.IsNullOrEmpty(SelectedStatusReason);

    /// <summary>AI 总结框配色（随工单状态变化）。</summary>
    public Brush SelectedSummaryBorder => SelectedThread?.SummaryBorder ?? Brushes.Gray;
    public Brush SelectedSummaryBackground => SelectedThread?.SummaryBackground ?? Brushes.LightGray;
    public string SelectedEmailTitle => SelectedEmail?.Title ?? "";
    public string SelectedEmailMeta => SelectedEmail?.Meta ?? "";
    public string SelectedEmailBody => FilterBlankLines(SelectedEmail?.Body ?? "");

    // ---- AI 翻译 ----
    private bool _showTranslation;
    public bool ShowTranslation
    {
        get => _showTranslation;
        set
        {
            if (Set(ref _showTranslation, value))
            {
                OnPropertyChanged(nameof(EmailBodyDisplay));
                OnPropertyChanged(nameof(TranslateButtonText));
            }
        }
    }

    private string _emailTranslation = "";
    public string EmailTranslation { get => _emailTranslation; set => Set(ref _emailTranslation, value); }

    /// <summary>正文显示：翻译后且已点翻译 → 译文；否则原文。</summary>
    public string EmailBodyDisplay =>
        ShowTranslation && !string.IsNullOrEmpty(EmailTranslation) ? EmailTranslation : SelectedEmailBody;
    public string TranslateButtonText => ShowTranslation ? "显示原文" : "AI 翻译";

    /// <summary>正文是否以英文为主（无中文且含英文单词），用于显示翻译按钮。</summary>
    public bool IsEmailEnglish
    {
        get
        {
            var b = SelectedEmailBody;
            if (string.IsNullOrWhiteSpace(b)) return false;
            return !SubjectParser.ContainsCjk(b) && Regex.IsMatch(b, @"[A-Za-z]{3,}");
        }
    }
    public Visibility TranslateButtonVisibility => IsEmailEnglish ? Visibility.Visible : Visibility.Collapsed;

    private void ResetTranslation()
    {
        ShowTranslation = false;
        // 从数据库加载该邮件的已缓存翻译（持久化，重启/切换邮件后无需重新调用 AI）
        var id = SelectedEmail?.Email.Id ?? 0;
        EmailTranslation = id > 0 ? _workflow.GetEmailTranslation(id) : "";
        OnPropertyChanged(nameof(IsEmailEnglish));
        OnPropertyChanged(nameof(TranslateButtonVisibility));
    }

    private async Task TranslateEmailAsync()
    {
        System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait; // AI 翻译较耗时，先显示忙碌光标
        try
        {
            if (ShowTranslation) { ShowTranslation = false; return; } // 再点一次切回原文
            var body = SelectedEmailBody;
            if (string.IsNullOrWhiteSpace(body))
            {
                StatusText = "没有可翻译的邮件正文";
                return;
            }
            // 切回原文后再点翻译：已有缓存则直接重新显示，不重复调用 AI
            if (!string.IsNullOrEmpty(EmailTranslation))
            {
                ShowTranslation = true;
                StatusText = "已显示翻译结果";
                return;
            }
            if (string.IsNullOrEmpty(_workflow.Config.DeepSeekApiKey))
            {
                StatusText = "未配置 DeepSeek API Key，无法翻译";
                return;
            }
            StatusText = "正在翻译邮件…";
            using var ai = new DeepSeekService(_workflow.Config);
            var translated = await ai.TranslateTextAsync(body);
            if (string.IsNullOrWhiteSpace(translated))
            {
                StatusText = $"AI 翻译失败：{ai.LastError ?? "未知错误"}";
                return;
            }
            EmailTranslation = translated;
            var emailId = SelectedEmail?.Email.Id;
            if (emailId is > 0) _workflow.SetEmailTranslation(emailId.Value, translated); // 持久化缓存
            ShowTranslation = true;
            StatusText = "翻译完成";
        }
        finally
        {
            System.Windows.Input.Mouse.OverrideCursor = null;
        }
    }

    public string DbPath => App.Db.DbPath;

    public ICommand SyncCommand { get; }
    public ICommand StopSyncCommand { get; }
    public ICommand TranslateEmailCommand { get; }
    public ICommand OpenSettingsCommand { get; }
    public ICommand SignaturesCommand { get; }
    public ICommand ClearDataCommand { get; }
    public ICommand JumpToNewMailCommand { get; }
    public ICommand SubmitTicketCommand { get; }
    public ICommand RegenerateAiSummaryCommand { get; }
    public ICommand FontSettingsCommand { get; }
    public ICommand OpenAttachmentCommand { get; }
    public ICommand SaveAttachmentCommand { get; }

    /// <summary>跳转新邮件的请求（由主窗口订阅执行 TreeView 滚动选中）。</summary>
    public event Action? JumpToNewMailRequested;

    /// <summary>增量合并后已恢复选中（节点可能被替换/移动），主窗口据此在 TreeView 中重新高亮选中。</summary>
    public event Action? SelectionRestoredAfterMerge;

    /// <summary>“仅显示打开工单”开启时，某线索被手工标记为已结束（已解决/已关闭/已合并）：请求主窗口
    /// 先对其根节点播放淡出动画，再由主窗口调用就地过滤把它从树中移除（调用方应随后执行 ApplyFilterInPlace）。</summary>
    public event Action<EmailNodeViewModel>? ClosedThreadFadeOutRequested;

    /// <summary>右键“忽略此邮件”：请求主窗口先对该行播放淡出+行收缩动画，动画结束后主窗口调用 ConfirmIgnoreEmail 真正落库并就地合并。</summary>
    public event Action<EmailNodeViewModel>? IgnoreFadeOutRequested;

    /// <summary>新邮件数量变化（邮件被标记已读等）时触发，主窗口据此即时刷新托盘角标（无新邮件即清除）。</summary>
    public event Action? NewMailCountChanged;

    public MainViewModel(WorkflowService workflow)
    {
        _workflow = workflow;
        _selectedSort = SortOptions[0];
        SyncCommand = new AsyncRelayCommand(async _ => await SyncAsync());
        StopSyncCommand = new RelayCommand(_ => StopSync());
        TranslateEmailCommand = new AsyncRelayCommand(async _ => await TranslateEmailAsync());
        OpenSettingsCommand = new RelayCommand(_ => OpenSettings());
        SignaturesCommand = new RelayCommand(_ => OpenSignatures());
        ClearDataCommand = new AsyncRelayCommand(async _ => await ClearAllDataAsync());
        JumpToNewMailCommand = new RelayCommand(_ => JumpToNewMailRequested?.Invoke());
        SubmitTicketCommand = new RelayCommand(_ => OpenSubmitTicket());
        RegenerateAiSummaryCommand = new AsyncRelayCommand(async _ => await RegenerateSelectedThreadStatusAsync());
        FontSettingsCommand = new RelayCommand(_ => OpenFontSettings());
        OpenAttachmentCommand = new AsyncRelayCommand(async p => await OpenAttachmentAsync(p as string));
        SaveAttachmentCommand = new AsyncRelayCommand(async p => await SaveAttachmentAsync(p as string));
    }

    /// <summary>点击附件：下载到缓存目录并用系统默认应用打开（未下载前仅存文件名，不占用存储）。</summary>
    private async Task OpenAttachmentAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var emailId = SelectedEmail?.Email.Id ?? 0;
        if (emailId <= 0)
        {
            StatusText = "未选中邮件，无法下载附件";
            return;
        }
        StatusText = $"正在下载附件：{name} …";
        try
        {
            var path = await _workflow.DownloadAttachmentAsync(emailId, name);
            if (string.IsNullOrEmpty(path))
            {
                StatusText = $"附件下载失败：{name}";
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            StatusText = $"已打开附件：{name}";
        }
        catch (Exception ex)
        {
            App.Log("OpenAttachment", ex);
            StatusText = $"打开附件失败：{ex.Message}";
        }
    }

    /// <summary>右键“保存”：弹出另存为对话框，把附件下载到指定位置（已缓存则直接复制）。</summary>
    private async Task SaveAttachmentAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var emailId = SelectedEmail?.Email.Id ?? 0;
        if (emailId <= 0)
        {
            StatusText = "未选中邮件，无法保存附件";
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "保存附件",
            FileName = name,
            Filter = "所有文件 (*.*)|*.*",
            OverwritePrompt = true
        };
        if (dlg.ShowDialog() != true) return;
        StatusText = $"正在保存附件：{name} …";
        try
        {
            var path = await _workflow.DownloadAttachmentAsync(emailId, name);
            if (string.IsNullOrEmpty(path))
            {
                StatusText = $"附件下载失败：{name}";
                return;
            }
            File.Copy(path, dlg.FileName, overwrite: true);
            StatusText = $"已保存附件：{dlg.FileName}";
        }
        catch (Exception ex)
        {
            App.Log("SaveAttachment", ex);
            StatusText = $"保存附件失败：{ex.Message}";
        }
    }

    // ---- 多线索选择（Ctrl/Shift 多选）与批量设置产品/客户 ----
    private readonly HashSet<long> _selectedThreadIds = new();
    public IReadOnlyCollection<long> SelectedThreadIds => _selectedThreadIds;
    public int SelectedCount => _selectedThreadIds.Count;
    public bool HasSelection => _selectedThreadIds.Count > 0;

    /// <summary>应用新的选中线索集合（由 TreeView 的 Ctrl/Shift 选择逻辑计算），并刷新高亮。</summary>
    public void ApplySelection(IReadOnlyCollection<long> ids)
    {
        _selectedThreadIds.Clear();
        foreach (var id in ids) _selectedThreadIds.Add(id);
        UpdateSelectionHighlight();
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
    }

    /// <summary>清空多选（并刷新高亮）。</summary>
    public void ClearSelection()
    {
        _selectedThreadIds.Clear();
        UpdateSelectionHighlight();
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
    }

    /// <summary>把当前选中集合反映到树上（根线索高亮）。树重建后也会调用以恢复高亮。</summary>
    public void UpdateSelectionHighlight()
    {
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                foreach (var n in prod.Threads)
                    n.IsMultiSelected = _selectedThreadIds.Contains(n.Email.ThreadId);
    }

    /// <summary>
    /// 对一组线索统一设置 产品/客户（rootEmailIds 为各线索的根邮件 Id，稳定不随线程重建变化），
    /// 并重建线程表使分组刷新。不能用 ThreadId 定位：后台自动同步重建线程后 ThreadId 会重新分配。
    /// </summary>
    public void SetMetaForThreads(IEnumerable<long> rootEmailIds, string product, string enterprise)
    {
        foreach (var id in rootEmailIds)
            _workflow.SetThreadMetaByRootEmail(id, product, enterprise);
        _workflow.RebuildThreads(); // 重建线程表（按新产品/客户归组），否则界面分组不会刷新
    }

    /// <summary>取指定线程集合的根邮件 Id（邮件 Id 在线程重建后保持稳定，用于重新定位选中）。</summary>
    public List<long> GetRootEmailIds(IEnumerable<long> threadIds)
    {
        var set = threadIds.ToHashSet();
        var result = new List<long>();
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                foreach (var n in prod.Threads)
                    if (n.IsRoot && set.Contains(n.Email.ThreadId))
                        result.Add(n.Email.Id);
        return result;
    }

    /// <summary>把一组线索（按根邮件 Id，稳定）原地移动到新产品/客户分组，不重建整棵树（避免窗口跳转/闪烁）。
    /// 数据库已由调用方更新（Emails + Threads 表），这里只增量调整 UI 树并保持选中。</summary>
    public void MoveThreadsToGroups(IReadOnlyList<long> rootEmailIds, string product, string enterprise)
    {
        if (rootEmailIds.Count == 0) return;
        // 记录当前选中（右侧详情），移动后恢复
        var selEmailId = SelectedEmail?.Email.Id ?? 0;
        var selRootId = SelectedThread?.Children.FirstOrDefault(c => c.IsRoot)?.Email.Id ?? 0;

        foreach (var id in rootEmailIds)
        {
            var node = FindRootNode(id);
            if (node == null) continue;
            var prod = FindProductOf(node);
            var cust = prod != null ? FindCustomerOf(prod) : null;
            if (prod == null) continue;

            // 1) 从旧分组移除（分组空则一并移除）
            prod.Threads.Remove(node);
            if (prod.Threads.Count == 0 && cust != null) cust.Products.Remove(prod);
            if (cust != null && cust.Products.Count == 0) Customers.Remove(cust);

            // 2) 更新内存中的线程数据（显示用；空值保持原样，与 DB 语义一致）
            var t = node.ThreadOwner.Thread;
            if (!string.IsNullOrEmpty(product)) t.Product = product;
            if (!string.IsNullOrEmpty(enterprise)) t.Enterprise = enterprise;
            node.RefreshThreadInfo();
            // 同步写回 _threads：否则下次过滤/合并时，这条线索可能按旧分组被放回原位置
            SyncMemoryThread(id, x =>
            {
                if (!string.IsNullOrEmpty(product)) x.Product = product;
                if (!string.IsNullOrEmpty(enterprise)) x.Enterprise = enterprise;
            });

            // 3) 定位/创建新分组并插入
            var custName = string.IsNullOrEmpty(t.Enterprise) ? "未分类客户" : t.Enterprise;
            var prodName = string.IsNullOrEmpty(t.Product) ? "未分类产品" : t.Product;
            var newCust = Customers.FirstOrDefault(c => c.Name == custName);
            if (newCust == null)
            {
                newCust = new CustomerGroupViewModel(custName) { ExpandedByDefault = ExpandDepth >= 2 };
                InsertCustomerSorted(newCust);
            }
            var newProd = newCust.Products.FirstOrDefault(p => p.Name == prodName);
            if (newProd == null)
            {
                newProd = new ProductGroupViewModel(prodName) { ExpandedByDefault = ExpandDepth >= 3 };
                InsertProductSorted(newCust, newProd);
            }
            InsertThreadSorted(newProd, node);
            // 4) 按 LastActivity 重排线索与分组顺序
            ReinsertThread(node);
        }
        RefreshFlatView();

        // 恢复选中与多选高亮（节点已被移动，用稳定 Id 重新定位）
        if (selEmailId > 0 && FindEmailNodeById(selEmailId) is { } en)
        {
            SelectedEmail = en;
            SelectedThread = en.ThreadOwner;
        }
        else if (selRootId > 0 && FindRootNode(selRootId) is { } rn)
        {
            SelectedEmail = rn;
            SelectedThread = rn.ThreadOwner;
        }
        UpdateSelectionHighlight();
    }

    /// <summary>按根邮件 Id 重新选中对应线索（线程重建后 ThreadId 变化，用稳定的邮件 Id 定位）。</summary>
    public void ReselectByRootEmailIds(IEnumerable<long> rootEmailIds)
    {
        var idSet = rootEmailIds.ToHashSet();
        var ids = new List<long>();
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                foreach (var n in prod.Threads)
                    if (n.IsRoot && idSet.Contains(n.Email.Id))
                        ids.Add(n.Email.ThreadId);
        ApplySelection(ids);
    }

    private CancellationTokenSource? _autoSyncCts;
    private CancellationTokenSource? _manualSyncCts; // 手动同步的取消源（“停止同步”用它）

    /// <summary>停止正在进行的同步（手动 + 自动收取）。无进行中同步时不进入“正在停止…”状态。</summary>
    private void StopSync()
    {
        var manual = _manualSyncCts;
        var auto = _autoSyncCts;
        if (manual == null && auto == null)
        {
            StatusText = "当前没有进行中的同步";
            return;
        }
        manual?.Cancel();
        // 自动收取（2 分钟轮询）下载时也必须取消，否则“停止同步”停不掉正在下载的同步
        auto?.Cancel();
        StatusText = "正在停止同步…";
        App.Log("StopSync", new Exception($"已请求停止同步（manual={(manual != null)}, auto={(auto != null)}）"));
    }

    /// <summary>创建进度报告器：更新状态栏文字，并从 “x/y” 消息解析百分比驱动进度条。
    /// 进度消息高频（每封邮件一条）：状态栏/进度条实时更新，运行日志按 2 秒节流，避免刷屏与 UI 抖动。</summary>
    private IProgress<string> CreateProgress() => new Progress<string>(s =>
    {
        if (Set(ref _statusText, s) && DateTime.UtcNow - _lastProgressLogAt >= TimeSpan.FromSeconds(2))
        {
            _lastProgressLogAt = DateTime.UtcNow;
            AppendLog(s);
        }
        UpdateProgress(s);
    });

    /// <summary>从进度消息（如 “正在下载收件箱… 12/34”）解析出百分比；无具体进度时用不确定模式。</summary>
    private void UpdateProgress(string s)
    {
        var m = Regex.Match(s, @"(\d+)\s*/\s*(\d+)");
        if (m.Success && double.TryParse(m.Groups[2].Value, out var total) && total > 0 &&
            double.TryParse(m.Groups[1].Value, out var done))
        {
            ProgressValue = Math.Clamp(done / total * 100, 0, 100);
            ProgressIndeterminate = false;
        }
        else
        {
            ProgressValue = 0;
            ProgressIndeterminate = true;
        }
        OnPropertyChanged(nameof(ProgressPercentText));
    }

    /// <summary>把连续空行（含 \xa0 等不可见空白）压缩为单个空行，过滤多余空行。</summary>
    private static string FilterBlankLines(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        // 统一换行符（兼容 \r\n / \r / \n 混用）
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        // [^\S\r\n] = 空白但排除换行（含 \xa0、全角空格等）；2 个以上连续换行 → 单个空行
        return Regex.Replace(s, @"\n[^\S\r\n]*\n[^\S\r\n]*(?:\n[^\S\r\n]*)+", "\n\n");
    }

    /// <summary>启动自动收取。按所选同步方式（Zoho/IMAP）检查配置后开启。</summary>
    public void StartAutoSync()
    {
        StopAutoSync();
        if (!_workflow.Config.EnableAutoSync) return;
        if (_workflow.ResolveSyncMode() == "Zoho")
        {
            if (string.IsNullOrWhiteSpace(_workflow.Config.ZohoRefreshToken)) return;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(_workflow.Config.ImapUsername) ||
                string.IsNullOrWhiteSpace(_workflow.Config.ImapHost)) return;
        }

        _autoSyncCts = new CancellationTokenSource();
        var ct = _autoSyncCts.Token;
        var progress = CreateProgress();
        _ = Task.Run(async () =>
        {
            try
            {
                await _workflow.RunAutoSyncLoopAsync(
                    onSynced: count => { _ = ReloadAfterSyncAsync(); },
                    progress, ct);
            }
            catch (OperationCanceledException) { /* 停止自动收取时的正常取消，不是错误，无需留痕 */ }
        }, ct);
    }

    /// <summary>同步结束后的刷新：把“整库加载 + 线程重建扫描”放到后台线程，只有合并树（写 ObservableCollection）回到 UI 线程，
    /// 避免自动收取每次轮询都把 UI 卡住（LoadThreads 会全表读取所有邮件正文）。</summary>
    private async Task ReloadAfterSyncAsync()
    {
        try
        {
            var loaded = await Task.Run(() => _workflow.LoadThreads());
            _threads = loaded;
            // 自动同步的 onSynced 从后台线程回调：加载可以后台跑，但合并会改 ObservableCollection，必须回 UI 线程
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                await dispatcher.InvokeAsync(() => MergeThreads(_threads));
            else
                MergeThreads(_threads); // 增量合并新邮件到现有树，保留折叠层次
        }
        catch (Exception ex)
        {
            App.Log("AutoSync.Reload", ex);
        }
    }

    /// <summary>停止自动收取。</summary>
    public void StopAutoSync()
    {
        _autoSyncCts?.Cancel();
        _autoSyncCts?.Dispose();
        _autoSyncCts = null;
    }

    public void Load()
    {
        _workflow.LoadConfig(); // 确保配置已加载（发件人配色需要客服邮箱与自身邮箱）
        _expandDepth = _workflow.GetExpandDepth(); // 恢复上次的“展开层次”设置
        _flatThreadMode = _workflow.GetFlatThreadMode(); // 恢复上次的“平铺线索模式”设置
        _threads = _workflow.LoadThreads();
        RebuildTree();
        ApplyKnownCompanyLogos();
        QueueCompanyLogoRefresh();
        StatusText = $"已加载 {_threads.Count} 条工单线索";
    }

    /// <summary>用已缓存的文件恢复客户 Logo（不联网），避免每次重建树都空一段时间。</summary>
    private void ApplyKnownCompanyLogos()
    {
        try
        {
            _logoService ??= new CompanyLogoService(_workflow.Config);
            foreach (var cust in Customers)
            {
                if (cust.HasLogo) continue;
                if (_logoService.TryGetCached(cust.Name) is { } path) cust.SetLogo(path);
            }
        }
        catch (Exception ex)
        {
            App.Log("CompanyLogo.Apply", ex);
        }
    }

    /// <summary>手动“重新获取 Logo”入口：force=true 时重试此前失败（7 天内不再重试）的客户；onlyCompany 指定单个客户。</summary>
    public void RefreshCompanyLogos(bool force = false, string? onlyCompany = null) => QueueCompanyLogoRefresh(force, onlyCompany);

    /// <summary>把联网获取 Logo 的请求排入后台（合并短时间内的多次触发，避免重建树时反复排队）。</summary>
    private void QueueCompanyLogoRefresh(bool force = false, string? onlyCompany = null)
    {
        if (!force && !_workflow.Config.AutoCompanyLogo) return;
        if (Interlocked.Exchange(ref _logoRefreshPending, 1) == 1 && !force) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!force) await Task.Delay(1500); // 等树先渲染出来，避免启动时抢带宽/抢 UI
                await RefreshCompanyLogosAsync(force, onlyCompany);
            }
            catch (Exception ex)
            {
                App.Log("CompanyLogo.Refresh", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _logoRefreshPending, 0);
            }
        });
    }

    private async Task RefreshCompanyLogosAsync(bool force, string? onlyCompany)
    {
        if (Interlocked.Exchange(ref _logoRefreshRunning, 1) == 1) return;
        try
        {
            if (!force && !_workflow.Config.AutoCompanyLogo) return;
            _logoService ??= new CompanyLogoService(_workflow.Config);
            _logoAi ??= new DeepSeekService(_workflow.Config);
            var dispatcher = Application.Current?.Dispatcher;

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            foreach (var cust in Customers.ToList())
            {
                if (cts.IsCancellationRequested) break;
                if (onlyCompany != null && !string.Equals(cust.Name, onlyCompany, StringComparison.Ordinal)) continue;
                if (!force && cust.HasLogo) continue;

                var domains = CollectCustomerDomains(cust);
                var path = await _logoService.EnsureLogoAsync(cust.Name, domains, _logoAi, force, cts.Token)
                    .ConfigureAwait(false);
                if (path == null) continue;

                var target = cust;
                if (dispatcher != null)
                    await dispatcher.InvokeAsync(() => target.SetLogo(path));
                else
                    target.SetLogo(path);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _logoRefreshRunning, 0);
        }
    }

    /// <summary>
    /// 收集客户邮件里出现最多的邮箱域名，作为官网域名推断的辅助证据。
    /// 会排除本司客服域名与监控邮箱域名——客户线索里往往是我们自己的 support 邮箱在回复。
    /// </summary>
    private List<string> CollectCustomerDomains(CustomerGroupViewModel cust)
    {
        var excluded = BuildExcludedDomains();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var prod in cust.Products)
            foreach (var root in prod.Threads)
                foreach (var node in FlattenEmailNodes(root))
                {
                    var addr = node.Email.FromAddress;
                    var at = addr.LastIndexOf('@');
                    if (at <= 0 || at >= addr.Length - 1) continue;
                    var domain = addr[(at + 1)..].Trim().ToLowerInvariant();
                    if (domain.Length == 0 || domain.Contains(' ') || domain.Contains('>')) continue;
                    if (IsExcludedDomain(domain, excluded)) continue;
                    counts[domain] = counts.GetValueOrDefault(domain) + 1;
                }

        return counts.OrderByDescending(kv => kv.Value)
            .Select(kv => kv.Key)
            .Take(3)
            .ToList();
    }

    /// <summary>本司客服域名 + 受监控邮箱的域名：这些域名不代表客户自己的官网。</summary>
    private HashSet<string> BuildExcludedDomains()
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in _workflow.Config.MySupportDomains)
            AddDomainOrAddress(excluded, raw);
        foreach (var address in _workflow.MonitoredAddresses)
            AddDomainOrAddress(excluded, address);
        return excluded;
    }

    private static void AddDomainOrAddress(HashSet<string> set, string? raw)
    {
        var value = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value)) return;
        var at = value.LastIndexOf('@');
        if (at >= 0) value = value[(at + 1)..].Trim();
        if (value.Length > 0) set.Add(value);
    }

    private static bool IsExcludedDomain(string domain, HashSet<string> excluded)
    {
        if (excluded.Count == 0) return false;
        if (excluded.Contains(domain)) return true;
        foreach (var e in excluded)
            if (domain.EndsWith("." + e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static IEnumerable<EmailNodeViewModel> FlattenEmailNodes(EmailNodeViewModel root)
    {
        yield return root;
        foreach (var child in root.Children)
            foreach (var node in FlattenEmailNodes(child))
                yield return node;
    }

    /// <summary>
    /// 启动后：延迟片刻再自动同步一次（给用户留出"清空本地数据"的时间），
    /// 随后进入自动收取新邮件模式（若已启用）。延迟期间点清空会取消本次自动同步。
    /// 方法本身不 async：内部用“启动即忘”的任务，且任务里的异常都有捕获留痕
    /// （避免 async void 的异常直接抛到全局未处理异常）。
    /// </summary>
    public void StartAutoSyncAndListen()
    {
        var cts = new CancellationTokenSource();
        _autoSyncCts = cts;
        _ = AutoSyncAndListenAsync(cts.Token);
    }

    private async Task AutoSyncAndListenAsync(CancellationToken ct)
    {
        try
        {
            // 首次自动同步延迟 10 秒：此时若用户点击"清空本地数据"，
            // ClearAllDataAsync 里的 StopAutoSync 会取消本延迟与同步。
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            if (ct.IsCancellationRequested) return;
            // 后台自动同步：关键设置未完成则直接忽略（不弹窗询问、不启动自动收取）；
            // 只有手动点“同步”时才做配置缺失检查（EnsureSyncConfig，弹窗询问是否去设置）
            if (!HasSyncConfig()) return;
            await SyncAsync(ct);
            if (ct.IsCancellationRequested) return;
            StartAutoSync();
        }
        catch (OperationCanceledException)
        {
            // 用户停止同步 / 退出应用：正常结束，无需留痕
        }
        catch (Exception ex)
        {
            App.Log("AutoSyncAndListen", ex);
        }
    }

    /// <summary>仅判断所选同步方式（Zoho REST 或 IMAP）的配置是否齐全，不弹窗（供后台自动同步静默判断）。</summary>
    private bool HasSyncConfig()
    {
        var cfg = _workflow.Config;
        return _workflow.ResolveSyncMode() switch
        {
            "Imap" => !string.IsNullOrEmpty(cfg.ImapHost) && !string.IsNullOrEmpty(cfg.ImapUsername),
            _ => !string.IsNullOrEmpty(cfg.ZohoClientId) && !string.IsNullOrEmpty(cfg.ZohoRefreshToken)
        };
    }

    /// <summary>同步前检查所选同步方式（Zoho REST 或 IMAP）的配置是否齐全。
    /// 未配置则弹窗提示并打开设置窗口，返回 false；已配置返回 true 继续同步。
    /// DeepSeek 缺失不阻止同步（可选功能），仅在状态栏提示。</summary>
    private bool EnsureSyncConfig()
    {
        // 设置窗口已打开（用户正在配置）→ 不做配置检查，避免在配置过程中再弹“是否打开设置”提示
        if (Views.SettingsWindow.IsOpen) return false;
        var cfg = _workflow.Config;
        var mode = _workflow.ResolveSyncMode();
        bool ok = mode == "Imap"
            ? (!string.IsNullOrEmpty(cfg.ImapHost) && !string.IsNullOrEmpty(cfg.ImapUsername))
            : (!string.IsNullOrEmpty(cfg.ZohoClientId) && !string.IsNullOrEmpty(cfg.ZohoRefreshToken));
        if (ok)
        {
            if (string.IsNullOrEmpty(cfg.DeepSeekApiKey))
                StatusText = "提示：尚未配置 DeepSeek API，AI 总结/标题将不可用（可在设置中配置）";
            return true;
        }

        var missing = mode == "Imap"
            ? "· IMAP（服务器 / 账号）"
            : "· Zoho REST API（Client ID / Client Secret / Refresh Token）";
        if (string.IsNullOrEmpty(cfg.DeepSeekApiKey))
            missing += "\n· DeepSeek API（AI 总结，可选）";
        var msg = "以下配置尚未完成，无法同步邮件：\n\n" + missing +
                  "\n\n是否现在打开设置窗口进行配置？";
        if (MessageBox.Show(msg, "需要配置", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            OpenSettings();
        return false;
    }

    /// <summary>重新加载线程并重建树（手工设置产品/客户后刷新）。</summary>
    public void Reload()
    {
        _threads = _workflow.LoadThreads();
        RebuildTree();
    }

    /// <summary>按根邮件 Id 手工设置线程状态：更新数据库 + 内存线程对象，并就地刷新根邮件显示（不重建树，避免闪烁）。</summary>
    public void SetThreadStatusByRootEmail(long rootEmailId, string status, string reason = "")
    {
        _workflow.SetThreadStatusByRootEmail(rootEmailId, status, reason);
        long updatedThreadId = 0;
        var targetRoot = FindRootNode(rootEmailId); // 被改状态的线索根节点（若命中）
        if (targetRoot != null)
        {
            updatedThreadId = targetRoot.Email.ThreadId;
            targetRoot.ThreadOwner.Thread.Status = status;
            targetRoot.ThreadOwner.Thread.StatusSummary = "";
            targetRoot.ThreadOwner.Thread.StatusReason = reason;
            targetRoot.RefreshThreadInfo();
        }
        // 同步写回 _threads：否则下面的 ApplyFilterInPlace/MergeThreads 会拿旧状态把这条线索又插回树里
        SyncMemoryThread(rootEmailId, t =>
        {
            t.Status = status;
            t.StatusSummary = "";
            t.StatusReason = reason;
        });
        // “仅显示打开工单”开启时，线索被标记为已结束且已无新邮件 → 就地隐藏（淡出）；
        // 若它仍含未读新邮件（刚关闭后又来回复/通知）则保留显示，直到新邮件被看完
        if (targetRoot != null && _openOnly && IsThreadInactive(targetRoot.ThreadOwner.Thread)
            && !targetRoot.ThreadOwner.Thread.Emails.Any(e => e.IsNew))
            ClosedThreadFadeOutRequested?.Invoke(targetRoot);
        // 若右侧详情面板显示的是该线程，同步刷新标题/总结/状态框配色/理由
        if (SelectedThread != null && SelectedThread.Thread.Id == updatedThreadId)
        {
            OnPropertyChanged(nameof(SelectedThreadHeader));
            OnPropertyChanged(nameof(SelectedThreadSummary));
            OnPropertyChanged(nameof(SelectedSummaryBorder));
            OnPropertyChanged(nameof(SelectedSummaryBackground));
            OnPropertyChanged(nameof(SelectedStatusReason));
            OnPropertyChanged(nameof(SelectedStatusReasonDisplay));
            OnPropertyChanged(nameof(HasStatusReason));
        }
    }

    /// <summary>用 AI 重新总结当前选中的线索（F9 热键）。未选中线索时不执行。</summary>
    private async Task RegenerateSelectedThreadStatusAsync()
    {
        var rootId = SelectedThread?.Children.FirstOrDefault(c => c.IsRoot)?.Email.Id ?? 0;
        if (rootId <= 0)
        {
            StatusText = "未选中工单线索，无法进行 AI 总结";
            return;
        }
        await RegenerateThreadStatusAsync(rootId);
    }

    /// <summary>立即用 AI 重新生成某线程的状态/总结并就地刷新显示（不重建树）。</summary>
    public async Task RegenerateThreadStatusAsync(long rootEmailId)
    {
        StatusText = "正在用 AI 总结该工单…";
        var r = await _workflow.RegenerateThreadStatusAsync(rootEmailId);
        if (r == null)
        {
            StatusText = "AI 总结失败（可能未配置 API Key 或调用出错）";
            return;
        }
        long updatedThreadId = 0;
        var root = FindRootNode(rootEmailId);
        if (root != null)
        {
            updatedThreadId = root.Email.ThreadId;
            root.ThreadOwner.Thread.Status = r.Value.Status;
            root.ThreadOwner.Thread.StatusSummary = r.Value.Summary;
            root.ThreadOwner.Thread.StatusReason = ""; // AI 采纳，清空手工理由
            root.RefreshThreadInfo();
        }
        SyncMemoryThread(rootEmailId, t =>
        {
            t.Status = r.Value.Status;
            t.StatusSummary = r.Value.Summary;
            t.StatusReason = "";
        });
        if (SelectedThread != null && SelectedThread.Thread.Id == updatedThreadId)
        {
            OnPropertyChanged(nameof(SelectedThreadHeader));
            OnPropertyChanged(nameof(SelectedThreadSummary));
            OnPropertyChanged(nameof(SelectedSummaryBorder));
            OnPropertyChanged(nameof(SelectedSummaryBackground));
            OnPropertyChanged(nameof(SelectedStatusReason));
            OnPropertyChanged(nameof(SelectedStatusReasonDisplay));
            OnPropertyChanged(nameof(HasStatusReason));
        }
        StatusText = "AI 总结已更新";
    }

    private async Task<bool> SyncAsync(CancellationToken externalCt = default)
    {
        if (IsBusy) return true;
        // 同步时检查邮箱同步配置：Zoho REST 或 IMAP 均未配置 → 提示并打开设置，不进入同步
        if (!EnsureSyncConfig()) return false;
        IsBusy = true;
        // 链接外部令牌（自动同步的取消）与手动取消源（停止同步），两者任一取消都会中断本次同步
        _manualSyncCts?.Dispose();
        _manualSyncCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _manualSyncCts.Token;
        App.Log("SyncAsync", new Exception("同步开始"));
        try
        {
            var progress = CreateProgress();
            var n = await _workflow.SyncAndProcessAsync(progress, ct);
            // 整库加载放后台：LoadThreads 会全表读取所有邮件正文，放在 UI 线程会让窗口在同步结束时冻结
            _threads = await Task.Run(() => _workflow.LoadThreads());
            MergeThreads(_threads); // 增量合并新邮件到现有树，保留折叠层次
            StatusText = $"同步完成：新增 {n} 封邮件，共 {_threads.Count} 条线索";
            App.Log("SyncAsync", new Exception($"同步完成 新增 {n}"));
        }
        catch (OperationCanceledException)
        {
            // 同步被“停止同步”或自动同步取消：立即反馈停止，不在此处重建/合并
            // （取消时线程表未重建，LoadThreads/MergeThreads 拿不到新邮件且拖慢响应；
            //   已同步的邮件已保留在库中，下次同步或启动时会重建显示）
            App.Log("SyncAsync", new Exception("同步被取消（OperationCanceledException）"));
            StatusText = "同步已停止（已保留已同步的邮件）";
        }
        catch (Exception ex)
        {
            // 已入库的邮件仍在：增量合并刷新界面，避免“同步失败 = 数据全部丢失”的错觉
            App.Log("SyncAsync", ex);
            try
            {
                _threads = await Task.Run(() => _workflow.LoadThreads());
                MergeThreads(_threads);
            }
            catch (Exception mergeEx) { App.Log("SyncAsync.MergeAfterFail", mergeEx); }
            StatusText = $"同步失败：{ex.Message}（已保留已同步的邮件）";
        }
        finally
        {
            App.Log("SyncAsync", new Exception("同步 finally 收尾"));
            IsBusy = false;
            ProgressIndeterminate = true;
            ProgressValue = 0;
            OnPropertyChanged(nameof(ProgressPercentText));
            _manualSyncCts?.Dispose();
            _manualSyncCts = null;
        }
        // 已尝试执行同步（无论成败）：配置齐全返回 true，供 AutoSyncAndListen 判断是否启动自动收取
        return true;
    }

    /// <summary>打开“提新工单”窗口（提交新故障给客服）。</summary>
    private void OpenSubmitTicket()
    {
        var win = new Views.SubmitTicketWindow(_workflow);
        win.ShowDialog();
    }

    /// <summary>打开“签名管理”窗口（维护多个邮件签名，供提新工单发信使用）。</summary>
    private void OpenSignatures()
    {
        var win = new Views.SignaturesWindow(_workflow);
        win.ShowDialog();
    }

    /// <summary>打开“邮件字体设置”窗口（统一应用于 详情页邮件正文 与 签名）。</summary>
    private void OpenFontSettings()
    {
        var win = new Views.FontSettingsWindow(_workflow);
        if (Application.Current.MainWindow is { IsVisible: true } owner)
            win.Owner = owner;
        // 保存后：重新读取配置并刷新详情页正文字体/颜色（正文立即重渲染）
        if (win.ShowDialog() == true)
        {
            _workflow.LoadConfig();
            OnPropertyChanged(nameof(EmailFontFamily));
            OnPropertyChanged(nameof(EmailFontSize));
            OnPropertyChanged(nameof(EmailFontColor));
            InvalidateFontColorBrush();
            OnPropertyChanged(nameof(EmailBodyDisplay)); // 触发正文重渲染（颜色更新）
        }
    }

    private void OpenSettings()
    {
        var oldMonitored = _workflow.MonitoredAddresses.ToList();
        var win = new Views.SettingsWindow(_workflow);
        // 仅当主窗口已显示才设为 Owner：主窗口未显示/隐藏到托盘时（如启动早期、窗口关闭到托盘），
        // 给未显示的 Window 设 Owner 会抛 InvalidOperationException，导致设置窗口打不开
        if (Application.Current.MainWindow is { IsVisible: true } owner)
            win.Owner = owner;
        // 仅当点击「保存」才刷新数据并按最新设置重启自动收取；「取消」不触发任何同步
        if (win.ShowDialog() == true)
        {
            Load();
            StartAutoSync();
            // 关注客服邮箱发生变化（新增/删除）→ 立即重新同步，拉取新关注邮箱相关的邮件
            var newMonitored = _workflow.MonitoredAddresses;
            if (!SameAddressSet(oldMonitored, newMonitored))
                _ = SyncAsync();
        }
    }

    private static bool SameAddressSet(IReadOnlyCollection<string> a, IReadOnlyCollection<string> b)
    {
        var sa = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
        var sb = new HashSet<string>(b, StringComparer.OrdinalIgnoreCase);
        return sa.SetEquals(sb);
    }

    private async Task ClearAllDataAsync()
    {
        if (IsBusy)
        {
            MessageBox.Show("正在同步中，请稍候片刻再试。", "清空本地邮件数据",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var confirm = MessageBox.Show(
            "确定要清空本地邮件数据吗？此操作不可恢复！\n\n" +
            "将删除：已下载的所有邮件和工单线索，并重置同步状态（下次同步重新拉取最近 7 天的邮件）。\n\n" +
            "邮箱、DeepSeek、代理等设置会保留。",
            "清空本地邮件数据", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        StopAutoSync(); // 先停掉后台自动同步，避免清空后又被自动拉回
        IsBusy = true;
        try
        {
            await Task.Yield(); // 让忙碌指示先刷新
            await _workflow.ClearAllDataAsync();
            SelectedThread = null;
            SelectedEmail = null;
            _threads = new List<TicketThread>();
            RebuildTree();
            StatusText = "已清空本地邮件数据，设置已保留，可点击同步重新拉取";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void SelectThread(ThreadViewModel tv)
    {
        CancelPendingMarkSeen(); // 离开邮件（改选线索/分组）→ 刚才那封不便置为已读
        SelectedThread = tv;
        SelectedEmail = null;
    }

    /// <summary>置为已读的延迟时长：给用户 1 秒停留时间，避免用方向键/快速翻看时“划过即已读”。</summary>
    private static readonly TimeSpan MarkSeenDelay = TimeSpan.FromSeconds(1);

    /// <summary>延迟置为已读的“代”：每次选中自增，只有最后一次选中的延迟会真正执行。</summary>
    private int _markSeenGeneration;

    /// <summary>
    /// 选中一封邮件。若是新邮件，<b>延迟 1 秒</b>再置为已读；期间选中了别的邮件/线索则取消（保持未读）。
    /// </summary>
    public void SelectEmail(EmailNodeViewModel ev)
    {
        SelectedEmail = ev;
        SelectedThread = ev.ThreadOwner;
        ScheduleMarkSeen(ev);
    }

    private void ScheduleMarkSeen(EmailNodeViewModel ev)
    {
        var generation = ++_markSeenGeneration;
        if (!ev.IsNew) return;
        _ = MarkSeenAfterDelayAsync(ev, generation);
    }

    /// <summary>取消尚未到期的“置为已读”（靠代号失效，不持 CTS，避开取消源的释放时序问题）。</summary>
    private void CancelPendingMarkSeen() => _markSeenGeneration++;

    private async Task MarkSeenAfterDelayAsync(EmailNodeViewModel ev, int generation)
    {
        try
        {
            await Task.Delay(MarkSeenDelay); // 默认回到 UI 线程继续（下面要改绑定集合/属性）
            if (generation != _markSeenGeneration) return; // 期间又选中了别的邮件/线索 → 这封保持未读
            MarkEmailRead(ev);
        }
        catch (Exception ex)
        {
            App.Log("MarkSeen", ex);
        }
    }

    /// <summary>把一封新邮件真正置为已读：落库 + 清内存新标记 + 刷新整条线索的加粗 + 已结束线索回隐 + 托盘角标。</summary>
    private void MarkEmailRead(EmailNodeViewModel ev)
    {
        if (!ev.IsNew) return;
        _workflow.MarkEmailSeen(ev.Email.Id);
        ev.Email.IsNew = false;
        foreach (var root in ev.ThreadOwner.Children)
            root.RefreshNewState();
        AfterEmailsSeen(ev.ThreadOwner.Thread);
    }

    /// <summary>把指定线索内的所有新同步邮件标记为已读（右键“全部已读”），并就地刷新加粗状态。</summary>
    public void MarkThreadSeen(long threadId)
    {
        // 用稳定的邮件 Id 批量清除（而非 ThreadId）：线程重建后 ThreadId 会重新分配，
        // 界面里的 ThreadId 可能与数据库不一致，按 ThreadId 更新会清 0 行 → 重启后仍显示未读
        EmailNodeViewModel? target = null;
        foreach (var cust in Customers)
        {
            foreach (var prod in cust.Products)
            {
                foreach (var root in prod.Threads)
                {
                    if (root.Email.ThreadId != threadId) continue;
                    target = root;
                    break;
                }
                if (target != null) break;
            }
            if (target != null) break;
        }
        if (target == null) return;
        var ids = new List<long>();
        CollectEmailIds(target, ids);
        if (ids.Count == 0) return;
        _workflow.MarkEmailsSeen(ids);
        ClearThreadNew(target); // 内存同步清除该线索下所有邮件的新标记
        target.RefreshNewState();
        AfterEmailsSeen(target.ThreadOwner.Thread); // 已结束线索看完后自动回隐；并刷新托盘角标
    }

    /// <summary>切换某封邮件的星标（邮件级：只对本封生效，不波及其他邮件）。
    /// 不因星标变化立即重建“仅星标”过滤视图：线索是否继续显示，在切换过滤开关/搜索/下次重建时统一评估。</summary>
    public void ToggleStar(EmailNodeViewModel node)
    {
        node.Email.Starred = !node.Email.Starred;
        _workflow.SetEmailStarred(node.Email.Id, node.Email.Starred);
        node.RefreshStarState(); // 本行自身星标
        // 线索首封（根）行的“空心星”提示取决于线索其它邮件是否含星标，一并刷新
        foreach (var root in node.ThreadOwner.Children)
            if (root.IsRoot) root.RefreshStarState();
    }

    /// <summary>切换某封邮件的“忽略”状态。忽略：先请求主窗口对该行播放“淡出+行收缩”动画，动画结束由主窗口调
    /// <see cref="ConfirmIgnoreEmail"/> 真正落库并就地合并；取消忽略：直接落库并就地合并（保留展开，不整树重建）。</summary>
    public void ToggleIgnoreEmail(EmailNodeViewModel ev)
    {
        if (ev == null) return;
        if (!ev.Email.Ignored)
        {
            IgnoreFadeOutRequested?.Invoke(ev); // 先播放动画，动画结束后再落库
            return;
        }
        _workflow.SetEmailIgnored(ev.Email.Id, false);
        StatusText = "已取消忽略该邮件";
        _threads = _workflow.LoadThreads();
        MergeThreads(_threads);
    }

    /// <summary>忽略邮件的“动画结束确认”：真正落库（忽略邮件退出原线索、进入被忽略分组）并就地合并树。
    /// 由主窗口在该行淡出+行收缩动画播放完毕后调用；被忽略行此刻已收起，无需整树重建。</summary>
    public void ConfirmIgnoreEmail(EmailNodeViewModel ev)
    {
        if (ev == null || ev.Email.Ignored) return;
        _workflow.SetEmailIgnored(ev.Email.Id, true); // 落库 + 重建线程表（被忽略邮件退出原线索）
        StatusText = "已忽略该邮件（可在“视图”→“显示被忽略的邮件”中查看）";
        _threads = _workflow.LoadThreads();
        MergeThreads(_threads);
    }

    /// <summary>把指定范围内的所有线索（客户/产品）的所有邮件标记为已读，并就地刷新加粗状态。</summary>
    public void MarkGroupSeen(IEnumerable<EmailNodeViewModel> roots)
    {
        var rootsList = roots.ToList();
        var ids = new List<long>();
        foreach (var root in rootsList) CollectEmailIds(root, ids);
        if (ids.Count == 0) return;
        _workflow.MarkEmailsSeen(ids);
        foreach (var root in rootsList)
        {
            ClearThreadNew(root); // 内存同步清除该范围内所有邮件的新标记
            root.RefreshNewState();
            AfterEmailsSeen(root.ThreadOwner.Thread);
        }
    }

    /// <summary>邮件被标记已读后：若“仅打开”开启、该线索已结束且已无新邮件（之前因新邮件被显示）→ 淡出隐藏；
    /// 并通知主窗口刷新托盘角标（无新邮件即清除）。</summary>
    private void AfterEmailsSeen(TicketThread t)
    {
        if (_openOnly && IsThreadInactive(t) && !t.Emails.Any(e => e.IsNew))
        {
            var root = FindRootNodeByThread(t);
            if (root != null) ClosedThreadFadeOutRequested?.Invoke(root);
        }
        NewMailCountChanged?.Invoke();
    }

    /// <summary>在树中按线程对象（同引用）查找其根节点。</summary>
    private EmailNodeViewModel? FindRootNodeByThread(TicketThread t)
    {
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                foreach (var root in prod.Threads)
                    if (ReferenceEquals(root.ThreadOwner.Thread, t))
                        return root;
        return null;
    }

    private static void CollectEmailIds(EmailNodeViewModel n, List<long> ids)
    {
        ids.Add(n.Email.Id);
        foreach (var c in n.Children) CollectEmailIds(c, ids);
    }

    /// <summary>递归把某线索节点及其子树所有邮件的 IsNew 置为已读（配合“全部已读”内存刷新）。</summary>
    private static void ClearThreadNew(EmailNodeViewModel n)
    {
        n.Email.IsNew = false;
        foreach (var c in n.Children) ClearThreadNew(c);
    }

    private void RebuildTree()
    {
        // 保存当前选中（右侧详情面板），重建后按稳定 邮件 Id/根邮件 Id 恢复：
        // 设置产品/客户、重命名企业等重建树后 ThreadId 会变，但邮件 Id 稳定；
        // 不恢复的话，当前选中的线索被挪动后选中会丢失（SelectedEmail 残留树外旧对象）
        var selEmailId = SelectedEmail?.Email.Id ?? 0;
        var selRootId = SelectedThread?.Children.FirstOrDefault(c => c.IsRoot)?.Email.Id ?? 0;

        CaptureVmExpansion(); // 记录当前各节点的展开状态（含用户手动折叠），重建后保留
        BuildTree(_threads, _sortMode);
        if (_selectedThreadIds.Count > 0) UpdateSelectionHighlight(); // 重建后恢复多选高亮

        // 恢复选中：优先精确到选中的邮件，其次恢复选中线索的根邮件
        EmailNodeViewModel? restored = selEmailId > 0 ? FindEmailNodeById(selEmailId) : null;
        restored ??= selRootId > 0 ? FindRootNode(selRootId) : null;
        if (restored != null)
        {
            SelectedEmail = restored;
            SelectedThread = restored.ThreadOwner;
        }
        else if (selEmailId > 0 || selRootId > 0)
        {
            // 原选中已不存在（如被搜索过滤）：清空，避免右侧面板残留失效引用
            SelectedEmail = null;
            SelectedThread = null;
        }
    }

    // 重建树前捕获的展开状态（key：客户/产品名称、邮件 Id），用于自动同步等重建后保留用户的折叠层次
    private Dictionary<string, bool> _vmExpansion = new();

    /// <summary>客户分组的展开状态键。</summary>
    private static string CustomerExpansionKey(string customer) => "c:" + customer;

    /// <summary>产品分组的展开状态键：带上客户名，避免不同客户下同名产品共用展开状态。</summary>
    private static string ProductExpansionKey(string customer, string product) => "p:" + customer + "\u001f" + product;

    private void CaptureVmExpansion()
    {
        var dict = new Dictionary<string, bool>();
        foreach (var cust in Customers)
        {
            dict[CustomerExpansionKey(cust.Name)] = cust.ExpandedByDefault;
            foreach (var prod in cust.Products)
            {
                dict[ProductExpansionKey(cust.Name, prod.Name)] = prod.ExpandedByDefault;
                foreach (var root in prod.Threads)
                    CaptureEmailExpansion(root, dict);
            }
        }
        _vmExpansion = dict;
    }

    private static void CaptureEmailExpansion(EmailNodeViewModel node, Dictionary<string, bool> dict)
    {
        dict["e:" + node.Email.Id] = node.ExpandedByDefault;
        foreach (var c in node.Children) CaptureEmailExpansion(c, dict);
    }

    private void BuildTree(List<TicketThread> threads, TreeSortMode mode)
    {
        var list = new List<CustomerGroupViewModel>();
        var supportAddresses = _workflow.MonitoredAddresses;
        var selfAddress = _workflow.Config.ImapUsername;
        var customerGroups = threads
            .Where(MatchesFilter)
            .GroupBy(t => string.IsNullOrEmpty(t.Enterprise) ? "未分类客户" : t.Enterprise);

        var orderedCustomers = mode switch
        {
            TreeSortMode.Time => customerGroups.OrderByDescending(g => g.Max(t => t.LastActivity)),
            _ => customerGroups.OrderBy(g => g.Key, StringComparer.Ordinal)
        };

        foreach (var cg in orderedCustomers)
        {
            var customer = new CustomerGroupViewModel(cg.Key)
            {
                ExpandedByDefault = _vmExpansion.TryGetValue(CustomerExpansionKey(cg.Key), out var ce) ? ce : ExpandDepth >= 2
            };
            var productGroups = cg
                .GroupBy(t => string.IsNullOrEmpty(t.Product) ? "未分类产品" : t.Product);

            var orderedProducts = mode switch
            {
                TreeSortMode.Time => productGroups.OrderByDescending(g => g.Max(t => t.LastActivity)),
                _ => productGroups.OrderBy(g => g.Key, StringComparer.Ordinal)
            };

            bool customerAllClosed = true; // 该企业下是否所有产品都已结束（结束→默认折叠企业）
            foreach (var pg in orderedProducts)
            {
                var product = new ProductGroupViewModel(pg.Key)
                {
                    ExpandedByDefault = _vmExpansion.TryGetValue(ProductExpansionKey(cg.Key, pg.Key), out var pe) ? pe : ExpandDepth >= 3
                };
                // 同一产品下的所有邮件树一律按最后更新时间倒序（与全局排序模式无关）
                var orderedThreads = pg.OrderByDescending(t => t.LastActivity).ToList();
                bool productAllClosed = orderedThreads.Count > 0; // 该产品下是否所有线索都已结束（结束→默认折叠产品）
                foreach (var t in orderedThreads)
                {
                    // 工单层并入根邮件节点：状态/工单号/总结显示在根邮件上，不再有独立工单行
                    var owner = new ThreadViewModel(t, supportAddresses, selfAddress);
                    foreach (var root in owner.Children)
                    {
                        SetEmailExpandDepth(root, ExpandDepth);
                        // 线索已结束且无新邮件（有未读新邮件的已结束线索保留展开，便于查看）：默认折叠该线索（尊重用户手动展开）
                        if (IsThreadInactive(t) && !HasNewMail(t) && !_vmExpansion.ContainsKey("e:" + root.Email.Id))
                            root.ExpandedByDefault = false;
                        product.Threads.Add(root);
                    }
                    // 已结束但含未读新邮件的线索仍需关注，产品不算“全部已结束”
                    if (!IsThreadInactive(t) || HasNewMail(t)) productAllClosed = false;
                }
                // 产品下所有线索都已结束 → 产品默认折叠（尊重用户手动展开）
                if (productAllClosed && !_vmExpansion.ContainsKey(ProductExpansionKey(cg.Key, pg.Key)))
                    product.ExpandedByDefault = false;
                customer.Products.Add(product);
                if (!productAllClosed) customerAllClosed = false;
            }
            // 企业下所有产品都已结束 → 企业默认折叠（尊重用户手动展开）
            if (customerAllClosed && !_vmExpansion.ContainsKey(CustomerExpansionKey(cg.Key)))
                customer.ExpandedByDefault = false;
            list.Add(customer);
        }
        // “显示被忽略的邮件”勾选且存在被忽略邮件时，在树最底部追加“已忽略的邮件”大类
        RebuildIgnoredGroup();
        ReplaceCustomers(list);
        RefreshFlatView();
    }

    /// <summary>
    /// 刷新平铺模式视图：给每个线索根节点设置/清空“公司 · 产品 · ”前缀，并在平铺模式下按当前排序模式
    /// 重排 FlatThreads（树形模式只清空前缀）。采用最小化 Move/Insert/Remove 同步集合，
    /// 尽量保留未变化项的 TreeViewItem（展开状态与滚动位置不丢）。
    /// </summary>
    private void RefreshFlatView()
    {
        var all = new List<(CustomerGroupViewModel C, ProductGroupViewModel P, EmailNodeViewModel R)>();
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                foreach (var root in prod.Threads)
                {
                    root.GroupPrefix = _flatThreadMode ? $"{cust.Name} · {prod.Name} · " : "";
                    all.Add((cust, prod, root));
                }

        var desired = new List<EmailNodeViewModel>();
        if (_flatThreadMode)
        {
            IEnumerable<(CustomerGroupViewModel C, ProductGroupViewModel P, EmailNodeViewModel R)> ordered = _sortMode switch
            {
                TreeSortMode.Product => all.OrderBy(x => x.P.Name, StringComparer.Ordinal)
                    .ThenByDescending(x => x.R.ThreadOwner.Thread.LastActivity),
                TreeSortMode.Customer => all.OrderBy(x => x.C.Name, StringComparer.Ordinal)
                    .ThenByDescending(x => x.R.ThreadOwner.Thread.LastActivity),
                _ => all.OrderByDescending(x => x.R.ThreadOwner.Thread.LastActivity)
            };
            foreach (var x in ordered) desired.Add(x.R);
        }

        // 先移除不再显示的节点（被同步移除/过滤/线程重建后替换掉的旧节点）
        var desiredSet = new HashSet<EmailNodeViewModel>(desired);
        for (int i = _flatThreads.Count - 1; i >= 0; i--)
            if (!desiredSet.Contains(_flatThreads[i])) _flatThreads.RemoveAt(i);

        for (int i = 0; i < desired.Count; i++)
        {
            if (i >= _flatThreads.Count) { _flatThreads.Add(desired[i]); continue; }
            if (ReferenceEquals(_flatThreads[i], desired[i])) continue;
            int oldIndex = -1;
            for (int j = i + 1; j < _flatThreads.Count; j++)
                if (ReferenceEquals(_flatThreads[j], desired[i])) { oldIndex = j; break; }
            if (oldIndex >= 0) _flatThreads.Move(oldIndex, i);
            else _flatThreads.Insert(i, desired[i]);
        }
    }

    /// <summary>重建“已忽略的邮件”顶层大类：按当前开关与最新忽略集合刷新，每封被忽略邮件直接挂在大类下。</summary>
    private void RebuildIgnoredGroup()
    {
        _ignoredGroups.Clear();
        if (!ShowIgnored) return;
        var ignored = _workflow.LoadIgnoredEmails();
        if (ignored.Count == 0) return;

        var support = _workflow.MonitoredAddresses;
        var self = _workflow.Config.ImapUsername;
        var group = new IgnoredGroupViewModel { ExpandedByDefault = true };
        foreach (var email in ignored)
        {
            // 每封被忽略邮件包成独立“线索”（不参与任何真实线程），直接挂在大类下
            var thread = new TicketThread
            {
                Emails = new List<EmailMessage> { email },
                DisplayRoots = new List<ThreadNode> { new(email, 0) },
                FirstActivity = email.DateSent,
                LastActivity = email.DateSent
            };
            var owner = new ThreadViewModel(thread, support, self);
            foreach (var root in owner.Children)
            {
                root.ExpandedByDefault = false; // 被忽略邮件无子树，无需展开
                group.Emails.Add(root);
            }
        }
        _ignoredGroups.Add(group);
    }

    /// <summary>线索是否“无需继续关注”= 关闭态（已解决/已完成/已关闭/合并拆分）或搁置态（纳入开发计划/已搁置），
    /// 供“仅打开的工单”过滤与“智能折叠”使用（见 Models/TicketThread.cs 的三态模型）。</summary>
    public static bool IsThreadInactive(TicketThread t)
        => t.IsInactive;

    /// <summary>递归设置邮件节点默认展开：优先保留重建前用户手动折叠状态，否则按展开层次（仅层次4展开）。</summary>
    private void SetEmailExpandDepth(EmailNodeViewModel node, int depth)
    {
        node.ExpandedByDefault = _vmExpansion.TryGetValue("e:" + node.Email.Id, out var e) ? e : depth >= 4;
        foreach (var c in node.Children) SetEmailExpandDepth(c, depth);
    }

    // ================= 同步后增量更新（不重建整棵树，保留折叠层次）=================

    /// <summary>
    /// 同步后把新线程增量合并进现有树：新增线索插入正确分组、已有线索仅在其邮件数变化时重建该线索子树（保留展开状态）、
    /// 移除已消失的线索。不重建整棵树，因此用户手动折叠/展开的状态得以保留。
    /// </summary>
    public void MergeThreads(List<TicketThread> newThreads)
    {
        var support = _workflow.MonitoredAddresses;
        var self = _workflow.Config.ImapUsername;

        // 合并/排序可能替换或移动选中节点：用稳定标识（邮件 Id / 线索根邮件 Id）保存选中，合并后恢复
        var selEmailId = SelectedEmail?.Email.Id ?? 0;
        var selThreadRootId = SelectedThread?.Children.FirstOrDefault(c => c.IsRoot)?.Email.Id ?? 0;

        var newRootIds = new HashSet<long>();
        foreach (var t in newThreads)
            if (GetRootEmail(t) is { } r) newRootIds.Add(r.Id);

        // 1. 移除已消失或不再匹配过滤的线索（并清理空分组）；
        //    “仅新邮件/仅星标/检索关键字”模式下同时隐藏已不满足条件的线索。
        //    因过滤而移除的线索按根邮件 Id 记下，本次合并不再插回：树里对象的状态比 newThreads
        //    （同步时加载的库快照）新，否则会出现“收起动画播完，线索又带着旧状态冒出来”。
        var removedByFilter = new HashSet<long>();
        foreach (var cust in Customers.ToList())
            foreach (var prod in cust.Products.ToList())
                foreach (var root in prod.Threads.ToList())
                {
                    if (!newRootIds.Contains(root.Email.Id))
                        prod.Threads.Remove(root);
                    else if (!MatchesFilter(root.ThreadOwner.Thread))
                    {
                        prod.Threads.Remove(root);
                        removedByFilter.Add(root.Email.Id);
                    }
                }
        foreach (var cust in Customers.ToList())
            foreach (var prod in cust.Products.ToList())
                if (prod.Threads.Count == 0) cust.Products.Remove(prod);
        foreach (var cust in Customers.ToList())
            if (cust.Products.Count == 0) Customers.Remove(cust);

        // 移除完成后重建索引，后面的插入/更新都用 O(1) 查找
        RebuildRootIndex();

        // 2. 插入新线索 / 更新已有线索（只处理匹配当前全部过滤的线索）
        foreach (var t in newThreads)
        {
            var rootEmail = GetRootEmail(t);
            if (rootEmail == null) continue;
            if (removedByFilter.Contains(rootEmail.Id)) continue; // 本次刚被过滤移除 → 不复活
            if (!MatchesFilter(t)) continue;
            var existing = FindRootNode(rootEmail.Id);
            if (existing == null)
                InsertNewThread(t, support, self);
            else if (existing.ThreadOwner.Thread.EmailCount != t.EmailCount)
                UpdateExistingThread(existing, t, support, self);
        }

        // 统一重排被改动的分组（替代每插入一条线索就 Remove/Insert 三层集合）
        ResortDirtyGroups();

        // 2.5 “已忽略的邮件”大类：第 1 步只清理客户分组里的线索，不影响顶层忽略大类，
        //     这里按当前开关与最新忽略集合整体重建（忽略集合只由用户操作改变，同步不会增删，直接重建最稳妥）
        RebuildIgnoredGroup();
        RefreshFlatView();

        // 3. 恢复选中（节点可能被替换/移动，用稳定标识重新定位）
        RestoreSelectionAfterMerge(selEmailId, selThreadRootId);
        SelectionRestoredAfterMerge?.Invoke(); // 通知主窗口在 TreeView 中同步高亮选中

        // 4. 客户 Logo：新出现的客户先恢复缓存，再后台补抓缺失的
        ApplyKnownCompanyLogos();
        QueueCompanyLogoRefresh();
    }

    /// <summary>合并后按稳定标识恢复选中：优先选中的邮件，其次选中的线索（根邮件）。</summary>
    private void RestoreSelectionAfterMerge(long emailId, long threadRootId)
    {
        if (emailId > 0 && FindEmailNodeById(emailId) is { } node)
        {
            SelectedEmail = node;
            SelectedThread = node.ThreadOwner;
            return;
        }
        if (threadRootId > 0 && FindRootNode(threadRootId) is { } root)
        {
            SelectedEmail = root;
            SelectedThread = root.ThreadOwner;
        }
    }

    /// <summary>按邮件 Id 在树中查找节点（供主窗口“展开线索后自动选中第 1 封新邮件”等使用）。</summary>
    public EmailNodeViewModel? FindEmailNode(long emailId) => FindEmailNodeById(emailId);

    /// <summary>在整棵树中按邮件 Id 查找节点（含非根邮件；含“已忽略的邮件”大类中的被忽略邮件）。</summary>
    private EmailNodeViewModel? FindEmailNodeById(long emailId)
    {
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                foreach (var root in prod.Threads)
                    if (FindInSubtree(root, emailId) is { } n)
                        return n;
        foreach (var g in IgnoredGroups)
            foreach (var e in g.Emails)
                if (e.Email.Id == emailId) return e;
        return null;
    }

    private static EmailNodeViewModel? FindInSubtree(EmailNodeViewModel node, long emailId)
    {
        if (node.Email.Id == emailId) return node;
        foreach (var c in node.Children)
            if (FindInSubtree(c, emailId) is { } n) return n;
        return null;
    }

    /// <summary>线索的首邮件（根邮件）。</summary>
    private static EmailMessage? GetRootEmail(TicketThread t)
    {
        if (t.DisplayRoots.Count > 0) return t.DisplayRoots[0].Email;
        return t.Emails.OrderBy(e => e.DateSent).FirstOrDefault();
    }

    /// <summary>
    /// 界面上改了某条线索的状态/产品/客户之后，把 <see cref="_threads"/> 里同一线索（按根邮件 Id 匹配）的对象一起改掉。
    /// 合并（MergeThreads）与过滤切换都拿 _threads 当“目标线程表”：若不一起改，已经按新状态隐藏的线索
    /// 会在下一次合并时按 _threads 里的旧值重新插入（表现为“关闭并消失后又自己冒出来、状态还是旧的”）。
    /// </summary>
    private void SyncMemoryThread(long rootEmailId, Action<TicketThread> apply)
    {
        if (_threads == null) return;
        foreach (var t in _threads)
        {
            var root = GetRootEmail(t);
            if (root != null && root.Id == rootEmailId) apply(t);
        }
    }

    /// <summary>在现有树中按根邮件 Id 查找线索根节点（优先走 O(1) 索引，索引滞后时回退扫描并修复索引）。</summary>
    private EmailNodeViewModel? FindRootNode(long rootEmailId)
    {
        if (rootEmailId <= 0) return null;
        if (_rootIndex.TryGetValue(rootEmailId, out var loc) && loc.Root.IsRoot && loc.Root.Email.Id == rootEmailId)
            return loc.Root;
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                foreach (var root in prod.Threads)
                    if (root.IsRoot && root.Email.Id == rootEmailId)
                    {
                        _rootIndex[rootEmailId] = new RootLocation(cust, prod, root);
                        return root;
                    }
        return null;
    }

    /// <summary>重建 根邮件 Id → 分组/节点 索引。</summary>
    private void RebuildRootIndex()
    {
        _rootIndex.Clear();
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                foreach (var root in prod.Threads)
                    if (root.IsRoot) _rootIndex[root.Email.Id] = new RootLocation(cust, prod, root);
    }

    /// <summary>把新线索插入正确分组（客户/产品分组不存在则创建，保持排序）。</summary>
    private void InsertNewThread(TicketThread t, IReadOnlyList<string> support, string self)
    {
        var enterprise = string.IsNullOrEmpty(t.Enterprise) ? "未分类客户" : t.Enterprise;
        var productName = string.IsNullOrEmpty(t.Product) ? "未分类产品" : t.Product;

        var cust = Customers.FirstOrDefault(c => c.Name == enterprise);
        if (cust == null)
        {
            cust = new CustomerGroupViewModel(enterprise) { ExpandedByDefault = ExpandDepth >= 2 };
            InsertCustomerSorted(cust);
        }
        var prod = cust.Products.FirstOrDefault(p => p.Name == productName);
        if (prod == null)
        {
            prod = new ProductGroupViewModel(productName) { ExpandedByDefault = ExpandDepth >= 3 };
            InsertProductSorted(cust, prod);
        }
        var owner = new ThreadViewModel(t, support, self);
        foreach (var root in owner.Children)
        {
            SetEmailExpandDepth(root, ExpandDepth);
            // 增量同步新增的已结束且无新邮件线索默认折叠（尊重用户手动展开）；有未读新邮件的保留展开
            if (IsThreadInactive(t) && !HasNewMail(t) && !_vmExpansion.ContainsKey("e:" + root.Email.Id))
                root.ExpandedByDefault = false;
            InsertThreadSorted(prod, root);
        }
        // 索引与三层分组重排统一推迟到 MergeThreads 末尾（ResortDirtyGroups）：
        // 避免每插入一条线索就对 Threads/Products/Customers 做 Remove+Insert，产生成倍 CollectionChanged。
        foreach (var root in owner.Children)
            _rootIndex[root.Email.Id] = new RootLocation(cust, prod, root);
        _dirtyCustomers.Add(cust);
        _dirtyProducts.Add(prod);
    }

    /// <summary>已有线索邮件数变化：重建该线索子树并迁移展开状态（保留折叠层次）。</summary>
    private void UpdateExistingThread(EmailNodeViewModel existingRoot, TicketThread t, IReadOnlyList<string> support, string self)
    {
        var expansion = new Dictionary<long, bool>();
        CaptureEmailExpansionById(existingRoot, expansion);

        var prod = FindProductOf(existingRoot);
        if (prod == null) return;
        var idx = prod.Threads.IndexOf(existingRoot);
        if (idx < 0) return;

        var owner = new ThreadViewModel(t, support, self);
        foreach (var newRoot in owner.Children)
            MigrateEmailExpansion(newRoot, expansion);

        foreach (var newRoot in owner.Children)
            prod.Threads.Insert(idx, newRoot);
        prod.Threads.RemoveAt(idx + owner.Children.Count);

        // 索引与三层分组重排统一推迟到 MergeThreads 末尾（ResortDirtyGroups）
        var cust = FindCustomerOf(prod);
        _rootIndex.Remove(existingRoot.Email.Id);
        if (cust != null)
        {
            foreach (var newRoot in owner.Children)
                _rootIndex[newRoot.Email.Id] = new RootLocation(cust, prod, newRoot);
            _dirtyCustomers.Add(cust);
        }
        _dirtyProducts.Add(prod);
    }

    /// <summary>按 LastActivity 重新定位线索，并对其所属 产品/客户 分组按 Max(LastActivity) 重新排序。</summary>
    private void ReinsertThread(EmailNodeViewModel root)
    {
        if (!_rootIndex.TryGetValue(root.Email.Id, out var loc))
        {
            var prod = FindProductOf(root);
            if (prod == null) return;
            var cust = FindCustomerOf(prod);
            if (cust == null) return;
            loc = new RootLocation(cust, prod, root);
            _rootIndex[root.Email.Id] = loc;
        }
        // 线索在产品内按 LastActivity 倒序重排（分组排序统一在 ResortDirtyGroups 里做）
        loc.Product.Threads.Remove(root);
        InsertThreadSorted(loc.Product, root);
        _dirtyProducts.Add(loc.Product);
        _dirtyCustomers.Add(loc.Customer);
    }

    /// <summary>合并结束后统一重排被修改过的分组：只做 Move，避免每条线索都触发三层集合的 Remove/Insert。</summary>
    private void ResortDirtyGroups()
    {
        foreach (var prod in _dirtyProducts)
        {
            if (!ContainsProduct(prod)) continue;
            // 同一产品下的所有邮件树一律按最后更新时间倒序
            var ordered = prod.Threads
                .OrderByDescending(t => t.ThreadOwner.Thread.LastActivity)
                .ToList();
            Reorder(prod.Threads, ordered);
        }
        foreach (var cust in _dirtyCustomers)
        {
            if (!Customers.Contains(cust)) continue;
            var ordered = _sortMode == TreeSortMode.Time
                ? cust.Products.OrderByDescending(ProductMaxActivity).ToList()
                : cust.Products.OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
            Reorder(cust.Products, ordered);
        }
        var customers = _sortMode == TreeSortMode.Time
            ? Customers.OrderByDescending(CustomerMaxActivity).ToList()
            : Customers.OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
        Reorder(Customers, customers);
        _dirtyProducts.Clear();
        _dirtyCustomers.Clear();
    }

    private bool ContainsProduct(ProductGroupViewModel prod)
    {
        foreach (var cust in Customers)
            if (cust.Products.Contains(prod)) return true;
        return false;
    }

    /// <summary>把集合原地移到目标顺序（仅对错位的元素 Move，尽量少发 CollectionChanged）。</summary>
    private static void Reorder<T>(ObservableCollection<T> collection, List<T> desired)
    {
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < collection.Count && ReferenceEquals(collection[i], desired[i])) continue;
            int oldIndex = collection.IndexOf(desired[i]);
            if (oldIndex >= 0 && oldIndex != i) collection.Move(oldIndex, i);
        }
    }

    private CustomerGroupViewModel? FindCustomerOf(ProductGroupViewModel prod)
    {
        foreach (var cust in Customers)
            if (cust.Products.Contains(prod))
                return cust;
        return null;
    }

    private static void CaptureEmailExpansionById(EmailNodeViewModel node, Dictionary<long, bool> dict)
    {
        dict[node.Email.Id] = node.ExpandedByDefault;
        foreach (var c in node.Children) CaptureEmailExpansionById(c, dict);
    }

    private static void MigrateEmailExpansion(EmailNodeViewModel node, Dictionary<long, bool> expansion)
    {
        if (expansion.TryGetValue(node.Email.Id, out var e)) node.ExpandedByDefault = e;
        foreach (var c in node.Children) MigrateEmailExpansion(c, expansion);
    }

    private ProductGroupViewModel? FindProductOf(EmailNodeViewModel root)
    {
        foreach (var cust in Customers)
            foreach (var prod in cust.Products)
                if (prod.Threads.Contains(root))
                    return prod;
        return null;
    }

    private void InsertThreadSorted(ProductGroupViewModel prod, EmailNodeViewModel root)
    {
        var last = root.ThreadOwner.Thread.LastActivity;
        int i = 0;
        while (i < prod.Threads.Count && prod.Threads[i].ThreadOwner.Thread.LastActivity > last) i++;
        prod.Threads.Insert(i, root);
    }

    private void InsertCustomerSorted(CustomerGroupViewModel cust)
    {
        int i = 0;
        if (_sortMode == TreeSortMode.Time)
        {
            var myMax = CustomerMaxActivity(cust);
            while (i < Customers.Count && CustomerMaxActivity(Customers[i]) > myMax) i++;
        }
        else
        {
            while (i < Customers.Count && string.Compare(Customers[i].Name, cust.Name, StringComparison.Ordinal) < 0) i++;
        }
        Customers.Insert(i, cust);
    }

    private void InsertProductSorted(CustomerGroupViewModel cust, ProductGroupViewModel prod)
    {
        int i = 0;
        if (_sortMode == TreeSortMode.Time)
        {
            var myMax = ProductMaxActivity(prod);
            while (i < cust.Products.Count && ProductMaxActivity(cust.Products[i]) > myMax) i++;
        }
        else
        {
            while (i < cust.Products.Count && string.Compare(cust.Products[i].Name, prod.Name, StringComparison.Ordinal) < 0) i++;
        }
        cust.Products.Insert(i, prod);
    }

    /// <summary>客户组最大活动时间：无产品/无线程时返回 MinValue（避免空集合 Max 抛异常）。</summary>
    private static DateTimeOffset CustomerMaxActivity(CustomerGroupViewModel c)
    {
        var max = DateTimeOffset.MinValue;
        foreach (var p in c.Products)
            foreach (var t in p.Threads)
                if (t.ThreadOwner.Thread.LastActivity > max) max = t.ThreadOwner.Thread.LastActivity;
        return max;
    }

    /// <summary>产品组最大活动时间：无线程时返回 MinValue（避免空集合 Max 抛异常）。</summary>
    private static DateTimeOffset ProductMaxActivity(ProductGroupViewModel p)
    {
        var max = DateTimeOffset.MinValue;
        foreach (var t in p.Threads)
            if (t.ThreadOwner.Thread.LastActivity > max) max = t.ThreadOwner.Thread.LastActivity;
        return max;
    }
}
