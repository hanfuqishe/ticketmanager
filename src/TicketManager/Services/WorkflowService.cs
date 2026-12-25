using System.IO;
using System.Text.Json;
using MailKit;
using TicketManager.Models;

namespace TicketManager.Services;

/// <summary>
/// 工作流编排：配置加载/保存、邮件同步、线程重建、AI 标题、AI 工单状态总结。
/// </summary>
public class WorkflowService
{
    private readonly DatabaseService _db;
    private AppConfig _config = new();
    private readonly SemaphoreSlim _syncLock = new(1, 1); // 串行化同步，避免手动与自动同步并发
    private readonly SemaphoreSlim _rebuildLock = new(1, 1); // 串行化线程重建（DB 写），避免后台同步与手工设置/清空等并发覆盖

    /// <summary>
    /// 关注客服邮箱快照（不区分大小写）。同步阶段会 N 路并发地读它（判断某封邮件是否关注），
    /// 而“自动发现客服邮箱”又会在并发回调里追加——直接读/写 _config.MonitoredAddresses（List）会踩
    /// 并发枚举异常与内部数组损坏。因此：写入一律在 _monitoredLock 内完成，并整体替换本引用；读取只用本快照。
    /// </summary>
    private volatile HashSet<string> _monitored = new(StringComparer.OrdinalIgnoreCase);
    private volatile string[] _monitoredList = Array.Empty<string>();
    private readonly object _monitoredLock = new();

    /// <summary>当前关注的客服邮箱（只读快照，可安全并发枚举）。</summary>
    public IReadOnlyList<string> MonitoredAddresses => _monitoredList;

    /// <summary>某地址是否在关注列表中。</summary>
    private bool IsMonitoredAddress(string addr) => _monitored.Contains(addr.Trim());

    /// <summary>按 _config 重建关注邮箱快照（配置加载/保存、自动发现新邮箱后调用）。</summary>
    private void RefreshMonitoredSnapshot()
    {
        lock (_monitoredLock)
        {
            var list = _config.MonitoredAddresses
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => a.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _monitoredList = list;
            _monitored = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>复用的 Zoho REST 客户端：access token 缓存在实例字段里，复用可避免每次下载附件/回填元数据都重新换 token、重建连接。</summary>
    private ZohoMailApiService? _zohoApi;
    private ZohoMailApiService ZohoApi() => _zohoApi ??= new ZohoMailApiService(_config);

    public WorkflowService(DatabaseService db) => _db = db;

    public AppConfig Config => _config;

    // ================= 配置 =================

    public AppConfig LoadConfig()
    {
        _config = new AppConfig
        {
            ImapHost = _db.GetSetting("imap_host"),
            ImapPort = IntOr(_db.GetSetting("imap_port"), 993),
            ImapUseSsl = BoolOr(_db.GetSetting("imap_ssl"), true),
            ImapUsername = _db.GetSetting("imap_username"),
            ImapPassword = CredentialService.Unprotect(_db.GetSetting("imap_password")),
            ImapFolder = StrOr(_db.GetSetting("imap_folder"), "INBOX"),
            ImapSentFolder = _db.GetSetting("imap_sent_folder"),

            SmtpHost = _db.GetSetting("smtp_host"),
            SmtpPort = IntOr(_db.GetSetting("smtp_port"), 465),
            SmtpUseSsl = BoolOr(_db.GetSetting("smtp_ssl"), true),
            SmtpUsername = _db.GetSetting("smtp_username"),
            SmtpPassword = CredentialService.Unprotect(_db.GetSetting("smtp_password")),

            MonitoredAddresses = SplitList(_db.GetSetting("monitored_addresses")),
            MySupportDomains = SplitList(_db.GetSetting("my_support_domains")),
            DomainEnterpriseMappings = ParseMappings(_db.GetSetting("domain_mappings")),
            ProductAliases = ParseMappings(_db.GetSetting("product_aliases")),

            DeepSeekApiKey = CredentialService.Unprotect(_db.GetSetting("deepseek_key")),
            DeepSeekBaseUrl = StrOr(_db.GetSetting("deepseek_baseurl"), "https://api.deepseek.com"),
            DeepSeekModel = StrOr(_db.GetSetting("deepseek_model"), "deepseek-chat"),
            AiProvider = StrOr(_db.GetSetting("ai_provider"), "DeepSeek"),
            EnableAiTitle = BoolOr(_db.GetSetting("ai_title"), true),
            EnableAiStatus = BoolOr(_db.GetSetting("ai_status"), true),
            EnableAiMeta = BoolOr(_db.GetSetting("ai_meta"), true),

            UseProxy = BoolOr(_db.GetSetting("proxy_use"), false),
            ProxyType = StrOr(_db.GetSetting("proxy_type"), "Socks5"),
            ProxyHost = _db.GetSetting("proxy_host"),
            ProxyPort = IntOr(_db.GetSetting("proxy_port"), 1080),
            ProxyForImap = BoolOr(_db.GetSetting("proxy_imap"), true),
            ProxyForDeepSeek = BoolOr(_db.GetSetting("proxy_deepseek"), false),
            ProxyForZoho = BoolOr(_db.GetSetting("proxy_zoho"), false),
            ProxyForSmtp = BoolOr(_db.GetSetting("proxy_smtp"), false),

            ZohoApiBase = StrOr(_db.GetSetting("zoho_api_base"), "https://mail.zoho.com/api"),
            ZohoClientId = _db.GetSetting("zoho_client_id"),
            ZohoClientSecret = CredentialService.Unprotect(_db.GetSetting("zoho_client_secret")),
            ZohoRefreshToken = CredentialService.Unprotect(_db.GetSetting("zoho_refresh_token")),
            ZohoAccountId = _db.GetSetting("zoho_account_id"),

            EmailFontFamily = StrOr(_db.GetSetting("email_font_family"), "Microsoft YaHei UI"),
            EmailFontSize = DoubleOr(_db.GetSetting("email_font_size"), 11),
            EmailFontColor = StrOr(_db.GetSetting("email_font_color"), "#333333"),

            FirstSyncDays = IntOr(_db.GetSetting("first_sync_days"), 365),
            MaxBodyChars = IntOr(_db.GetSetting("max_body_chars"), 6000),
            SyncConcurrency = Math.Clamp(IntOr(_db.GetSetting("sync_concurrency"), 5), 1, 10),
            EnableAutoSync = BoolOr(_db.GetSetting("auto_sync"), true),
            SyncMode = StrOr(_db.GetSetting("sync_mode"), "Auto"),
            AutoSyncMinutes = Math.Clamp(IntOr(_db.GetSetting("auto_sync_minutes"), 15), 1, 1440),
            AutoTrackSupportMailboxes = BoolOr(_db.GetSetting("auto_track_support"), true)
        };
        SubjectParser.SetAliases(_config.ProductAliases); // 把自定义产品简称注入解析器（内置 EC/OPM + 自定义）
        RefreshMonitoredSnapshot(); // 重建关注邮箱快照（并发读安全）
        _zohoApi = null;            // 配置可能已变（代理/账号/token）→ 丢弃旧客户端，下次调用按新配置重建
        return _config;
    }

    public void SaveConfig(AppConfig c)
    {
        // 从数据库读取旧的关注邮箱/首次同步天数，用于判断是否变化：
        // 不能用内存 _config 判断——SettingsViewModel 持有同一对象引用，保存前已原地改成新值，
        // 会导致“关注邮箱变化→重置游标”永远不触发（新增关注邮箱后拉不到其历史邮件）。
        var oldMonitored = SplitList(_db.GetSetting("monitored_addresses"));
        var oldFirstSyncDays = IntOr(_db.GetSetting("first_sync_days"), 365);
        // 并发数强制限制在 1~10（过大可能触发邮箱服务器限流/封禁）
        c.SyncConcurrency = Math.Clamp(c.SyncConcurrency, 1, 10);
        c.AutoSyncMinutes = Math.Clamp(c.AutoSyncMinutes, 1, 1440);

        // 一次连接 + 一个事务内写完（原先 40 多次 SetSetting 各自 Open/提交，保存设置时卡顿明显）
        _db.SetSettings(
            ("imap_host", c.ImapHost),
            ("imap_port", c.ImapPort.ToString()),
            ("imap_ssl", c.ImapUseSsl.ToString()),
            ("imap_username", c.ImapUsername),
            ("imap_password", CredentialService.Protect(c.ImapPassword)),
            ("imap_folder", c.ImapFolder),
            ("imap_sent_folder", c.ImapSentFolder),
            ("smtp_host", c.SmtpHost),
            ("smtp_port", c.SmtpPort.ToString()),
            ("smtp_ssl", c.SmtpUseSsl.ToString()),
            ("smtp_username", c.SmtpUsername),
            ("smtp_password", CredentialService.Protect(c.SmtpPassword)),
            ("monitored_addresses", string.Join(";", c.MonitoredAddresses)),
            ("my_support_domains", string.Join(";", c.MySupportDomains)),
            ("domain_mappings", JsonSerializer.Serialize(c.DomainEnterpriseMappings)),
            ("product_aliases", JsonSerializer.Serialize(c.ProductAliases)),
            ("deepseek_key", CredentialService.Protect(c.DeepSeekApiKey)),
            ("deepseek_baseurl", c.DeepSeekBaseUrl),
            ("deepseek_model", c.DeepSeekModel),
            ("ai_provider", c.AiProvider),
            ("ai_title", c.EnableAiTitle.ToString()),
            ("ai_status", c.EnableAiStatus.ToString()),
            ("ai_meta", c.EnableAiMeta.ToString()),
            ("proxy_use", c.UseProxy.ToString()),
            ("proxy_type", c.ProxyType),
            ("proxy_host", c.ProxyHost),
            ("proxy_port", c.ProxyPort.ToString()),
            ("proxy_imap", c.ProxyForImap.ToString()),
            ("proxy_deepseek", c.ProxyForDeepSeek.ToString()),
            ("proxy_zoho", c.ProxyForZoho.ToString()),
            ("proxy_smtp", c.ProxyForSmtp.ToString()),
            ("zoho_api_base", c.ZohoApiBase),
            ("zoho_client_id", c.ZohoClientId),
            ("zoho_client_secret", CredentialService.Protect(c.ZohoClientSecret)),
            ("zoho_refresh_token", CredentialService.Protect(c.ZohoRefreshToken)),
            ("zoho_account_id", c.ZohoAccountId),
            ("email_font_family", c.EmailFontFamily),
            ("email_font_size", c.EmailFontSize.ToString()),
            ("email_font_color", c.EmailFontColor),
            ("first_sync_days", c.FirstSyncDays.ToString()),
            ("max_body_chars", c.MaxBodyChars.ToString()),
            ("sync_concurrency", c.SyncConcurrency.ToString()),
            ("auto_sync", c.EnableAutoSync.ToString()),
            ("sync_mode", c.SyncMode),
            ("auto_sync_minutes", c.AutoSyncMinutes.ToString()),
            ("auto_track_support", c.AutoTrackSupportMailboxes.ToString()));
        _config = c;
        SubjectParser.SetAliases(c.ProductAliases); // 设置保存后立即让新简称对后续解析生效
        RefreshMonitoredSnapshot();
        _zohoApi = null; // 代理/OAuth 配置可能已变，下次调用按新配置重建客户端
        // 关注的客服邮箱发生变化（新增/删除）→ 重置同步游标，下次同步重新拉取时间窗口内的邮件
        if (!SameMonitoredSet(oldMonitored, c.MonitoredAddresses))
            ResetSyncCursors();
        // 首次同步天数 变大 → 重置游标，下次同步全量扫描拉取更大时间窗口（游标存在时增量模式不会重拉旧邮件）
        if (c.FirstSyncDays > oldFirstSyncDays)
            ResetSyncCursors();
    }

    private static bool SameMonitoredSet(List<string> a, List<string> b)
    {
        var sa = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
        var sb = new HashSet<string>(b, StringComparer.OrdinalIgnoreCase);
        return sa.SetEquals(sb);
    }

    private void ResetSyncCursors() => _db.ResetSyncCursors();

    // ================= 自动关注客服邮箱 =================

    /// <summary>本次同步自动发现并加入关注的新邮箱（结束后统一持久化 + 重置游标）。
    /// 并发下载时会有多个线程写入，故用并发字典而非 HashSet。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _autoTrackedNew = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>扫描地址串中符合 “local 含 support @ domain 含 manageengine/zohocorp” 的客服邮箱，自动加入关注列表（可在设置中关闭）。</summary>
    private void AutoTrackSupportMailboxes(params string[] addressStrings)
    {
        if (!_config.AutoTrackSupportMailboxes) return;
        foreach (var s in addressStrings)
            foreach (var addr in ExtractAddressesFromString(s))
                AutoTrackOne(addr);
    }

    private void AutoTrackOne(string addr)
    {
        addr = addr.Trim();
        if (!IsSupportMailbox(addr)) return;
        lock (_monitoredLock)
        {
            // 加锁的原因：IMAP 并发下载路径会在多个线程上同时回调到这里，List.Add 并发执行会损坏内部数组
            if (_monitored.Contains(addr)) return;
            _config.MonitoredAddresses.Add(addr);
            _monitoredList = _config.MonitoredAddresses.ToArray();
            _monitored = new HashSet<string>(_monitoredList, StringComparer.OrdinalIgnoreCase);
        }
        _autoTrackedNew.TryAdd(addr, 0);
    }

    /// <summary>@ 前含 support、@ 后含 manageengine 或 zohocorp 的客服邮箱。</summary>
    private static bool IsSupportMailbox(string addr)
    {
        var at = addr.IndexOf('@');
        if (at <= 0 || at == addr.Length - 1) return false;
        var domain = addr[(at + 1)..];
        return addr[..at].Contains("support", StringComparison.OrdinalIgnoreCase) &&
               (domain.Contains("manageengine", StringComparison.OrdinalIgnoreCase) ||
                domain.Contains("zohocorp", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>同步结束后：把本次自动发现的新客服邮箱持久化并重置游标，下次同步全量拉取其历史邮件。</summary>
    private void FlushAutoTrackedMailboxes(IProgress<string>? progress)
    {
        if (_autoTrackedNew.IsEmpty) return;
        string[] snapshot;
        lock (_monitoredLock) snapshot = _config.MonitoredAddresses.ToArray();
        _db.SetSetting("monitored_addresses", string.Join(";", snapshot));
        _db.ResetSyncCursors();
        progress?.Report($"已自动关注客服邮箱：{string.Join("、", _autoTrackedNew.Keys.OrderBy(x => x))}，下次同步将拉取其历史邮件");
        _autoTrackedNew.Clear();
    }

    // ================= 同步 + 处理 =================

    /// <summary>执行一次完整流程：同步 → 落库 → 重建线程 → AI 标题 → AI 状态。返回新增邮件数。串行化避免并发同步。</summary>
    /// <summary>解析当前同步方式：Auto=有 Zoho 配置则 Zoho 否则 IMAP；Zoho/Imap=强制对应方式。</summary>
    public string ResolveSyncMode()
    {
        switch (_config.SyncMode)
        {
            case "Zoho": return "Zoho";
            case "Imap": return "Imap";
            default:
                bool zoho = !string.IsNullOrEmpty(_config.ZohoClientId) && !string.IsNullOrEmpty(_config.ZohoRefreshToken);
                bool imap = !string.IsNullOrEmpty(_config.ImapHost) && !string.IsNullOrEmpty(_config.ImapUsername);
                return zoho ? "Zoho" : (imap ? "Imap" : "Zoho");
        }
    }

    public async Task<int> SyncAndProcessAsync(IProgress<string>? progress, CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            return await SyncAndProcessCoreAsync(progress, ct);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<int> SyncAndProcessCoreAsync(IProgress<string>? progress, CancellationToken ct = default)
    {
        LoadConfig();

        // 1. 同步：按“同步方式”选择（自动优先 Zoho REST，否则 IMAP）
        var mode = ResolveSyncMode();
        bool useZoho = mode == "Zoho";
        bool useImap = mode == "Imap";
        // 同步前检查：所选方式对应配置缺失时直接提示，避免进入无意义的“同步状态”
        if (useZoho && (string.IsNullOrEmpty(_config.ZohoClientId) || string.IsNullOrEmpty(_config.ZohoRefreshToken)))
            throw new InvalidOperationException("尚未完成邮箱同步配置：请在“设置”→“Zoho REST API”中配置 Client ID / Client Secret / Refresh Token。");
        if (useImap && (string.IsNullOrEmpty(_config.ImapHost) || string.IsNullOrEmpty(_config.ImapUsername)))
            throw new InvalidOperationException("尚未完成邮箱同步配置：请在“设置”→“IMAP”中配置服务器与账号。");

        int newCount = 0;
        progress?.Report(useZoho ? "正在通过 Zoho REST API 同步…" : "正在连接邮箱…");
        try
        {
            if (useZoho)
            {
                newCount = await ZohoSyncAsync(progress, ct);
            }
            else
            {
                var imap = new ImapSyncService(_config);
                const int maxAttempts = 4; // 首次 + 最多 3 次自动重连重试
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        newCount = await SyncFoldersAsync(imap, progress, ct);
                        break; // 同步成功
                    }
                    catch (Exception ex) when (IsRetryableNetworkError(ex) && attempt < maxAttempts)
                    {
                        progress?.Report($"网络中断（{ex.Message}），正在自动重连重试（第 {attempt}/{maxAttempts - 1} 次）…");
                        await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct); // 逐次延长等待
                    }
                }
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                // 即使中途失败，也把已入库的邮件重建为线程，保证界面能看到已同步的部分
                RebuildThreads();
            }
            // 无论同步成功或失败，都把本次自动发现的客服邮箱持久化并重置游标（下次同步全量回填其历史邮件），
            // 这样重新打开设置窗口即可看到自动加入的关注邮箱
            // （被“停止同步”取消时跳过重量级 RebuildThreads，避免“正在停止同步…”长时间不结束；
            //   已同步的邮件仍保留在库中，下次同步或启动重建时会显示）
            FlushAutoTrackedMailboxes(progress);
            FlushContactNames(); // 把本次扫描到的联系人姓名持久化
        }

        // 3-5. AI 阶段：仅当有新邮件时执行。无新邮件时跳过 AI 产品/客户分析与工单状态总结，
        // 避免每 2 分钟轮询无新邮件时仍重复调用 AI（仅应用已有域名映射，开销极小）。
        if (newCount > 0)
        {
            progress?.Report("正在学习域名→企业映射…");
            AutoLearnDomainMappings();
            ApplyDomainMappings();
            if (_config.EnableAiMeta)
                await EnrichMissingMetaAsync(progress, ct);
            RebuildThreads();

            if (_config.EnableAiTitle)
                await GenerateTitlesAsync(progress, ct);

            if (_config.EnableAiStatus)
                await GenerateStatusesAsync(progress, ct);
        }
        else
        {
            // 无新邮件：仅应用已保存的 域名→企业 映射到已有邮件（不调用 AI）
            ApplyDomainMappings();
        }

        // 3-6. 英文真实标题翻中文：只对“首封是回执、真实标题在后续回复”的线索生效，
        // 有缓存时不调 AI；放在无新邮件分支之后，保证旧库里的英文标题也能被补翻
        await TranslateNoticeTitlesAsync(progress, ct);

        // 打开态但 1 个月没有往来的线索 → 已搁置（搁置态）。确定性规则、不调 AI；
        // 放在 AI 阶段之后、且无新邮件时也要跑：时间在走，不同步也会变旧。
        var shelved = ShelveStaleThreadsInDb();
        if (shelved > 0) progress?.Report($"已自动搁置 {shelved} 条超过 1 个月无往来的线索");

        // AI 整理完成后明确提示“同步完成”，避免状态栏停留在最后一条线索的整理进度上
        progress?.Report($"同步完成（新增 {newCount} 封邮件）");
        return newCount;
    }

    /// <summary>同步 收件箱 + 已发送 文件夹（含发件箱自动识别），逐封落库、逐 UID 推进游标，返回新增邮件数。</summary>
    private async Task<int> SyncFoldersAsync(ImapSyncService imap, IProgress<string>? progress, CancellationToken ct)
    {
        var folders = new List<string> { _config.ImapFolder };
        var sentFolder = await imap.ResolveSentFolderAsync(_config.ImapSentFolder, ct);
        if (!string.IsNullOrWhiteSpace(sentFolder) &&
            !folders.Contains(sentFolder, StringComparer.OrdinalIgnoreCase))
            folders.Add(sentFolder);

        int newCount = 0;
        foreach (var folder in folders)
        {
            var lastUid = _db.GetLastUid(folder);
            var result = await imap.SyncAsync(folder, lastUid,
                onMonitoredEmail: e =>
                {
                    // 自动发现客服邮箱（IMAP 回退路径同样支持）
                    AutoTrackSupportMailboxes(e.FromAddress, e.ToAddresses, e.CcAddresses);
                    var parsed = SubjectParser.Parse(e.Subject);
                    if (parsed != null)
                    {
                        e.TicketNumber = parsed.TicketNumber;
                        e.Product = parsed.Product;
                        e.Enterprise = parsed.Enterprise;
                        e.FaultDescription = parsed.Fault;
                    }
                    e.Id = _db.UpsertEmail(e);
                    InlineImageStorage.Save(e); // 正文内嵌图片落盘（Id 已分配）
                    newCount++;
                    return Task.CompletedTask;
                },
                onUidProcessed: uid => _db.SetLastUid(folder, uid),
                skipIfExists: uid => _db.EmailExistsByUid(folder, uid),
                progress, ct);
            _db.SetLastUid(folder, result.MaxUid);
        }
        return newCount;
    }

    // ================= Zoho REST 同步 =================

    private async Task<int> ZohoSyncAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var api = ZohoApi();
        var accountId = await api.GetAccountIdAsync(ct);
        if (accountId == null)
            throw new InvalidOperationException(
                "无法获取 Zoho 账号，请检查 REST API 配置（Client ID/Secret/Refresh Token）。" +
                (string.IsNullOrEmpty(api.LastError) ? "" : $" 接口返回：{api.LastError}"));
        await api.LoadAccountTimeZoneAsync(accountId.Value, ct); // 推导发送时间偏移，校准邮件发送时间
        var folders = await api.GetFoldersAsync(accountId.Value, ct);
        var inbox = folders.FirstOrDefault(f => f.Name.Equals("Inbox", StringComparison.OrdinalIgnoreCase));
        var sent = folders.FirstOrDefault(f => f.Name.Equals("Sent", StringComparison.OrdinalIgnoreCase));
        var spam = folders.FirstOrDefault(f =>
            f.Name.Equals("Spam", StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals("Junk", StringComparison.OrdinalIgnoreCase));
        var toSync = new List<ZohoFolder>();
        // 先发件箱、后收件箱：发件箱里用户提新工单的报障邮件先入库（记下 ZohoThreadId），
        // 之后扫描收件箱时，客服回复即使发件人不在关注列表，也能通过 ThreadId 命中“已关注线索”而被拉取。
        if (sent != null) toSync.Add(sent);
        if (inbox != null) toSync.Add(inbox);
        // 垃圾邮件夹：可能含厂商工单通知（如 bonitas@notification.zohocorpsite.com 的日志上传通知），需采集以更新线索状态
        if (spam != null) toSync.Add(spam);
        if (toSync.Count == 0)
            throw new InvalidOperationException("未找到 Inbox / Sent 文件夹。");

        // 额外文件夹：厂商/自己的规则常把工单往来归档到自定义文件夹（如 “Endpoint Central”“OPManager”），
        // 只同步 Inbox/Sent/Spam 会漏掉这些邮件（现象：某条会话只有部分回复，缺首封或中间几封）。
        // 这些文件夹只收“主题带工单号、或属于本地已存在的同一对话”的邮件，避免把邮件列表/订阅/通知夹塞进库。
        var extra = folders
            .Where(f => toSync.All(x => x.Id != f.Id))
            .Where(f => !SystemFolderNames.Contains(f.Name ?? ""))
            .ToList();

        int newCount = 0;
        foreach (var folder in toSync)
            newCount += await ZohoSyncFolderAsync(api, accountId.Value, folder, progress, ct);
        foreach (var folder in extra)
            newCount += await ZohoSyncFolderAsync(api, accountId.Value, folder, progress, ct, extraFolder: true);
        return newCount;
    }

    /// <summary>不作为“额外归档夹”扫描的系统文件夹（收件箱/已发送/垃圾邮件已单独处理）。</summary>
    private static readonly HashSet<string> SystemFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Inbox", "Sent", "Spam", "Junk", "Trash", "Drafts", "Draft", "Outbox", "Templates", "Snoozed",
        "收件箱", "已发送", "垃圾邮件", "已删除", "草稿", "草稿箱"
    };

    /// <summary>同步单个文件夹：增量按 receivedTime 游标断点续传；全量(游标=0)扫描时间窗口并跳过已下载。
    /// 两阶段：先扫描列表收集待下载邮件（报告扫描进度），再逐封下载内容（报告 已下载/总数 进度）。</summary>
    private async Task<int> ZohoSyncFolderAsync(ZohoMailApiService api, long accountId, ZohoFolder folder,
        IProgress<string>? progress, CancellationToken ct, bool extraFolder = false)
    {
        var cursor = _db.GetZohoCursor(folder.Name);
        bool fullScan = cursor <= 0;
        int newCount = 0;
        int start = 1;
        const int pageSize = 100;
        long newestRecv = 0;
        bool stop = false;
        var label = FolderLabel(folder.Name);
        var toDownload = new List<ZohoMessageSummary>();
        // 一次性载入本地已知的 Zoho 线程/消息键，扫描时在内存里判重（原先每条列表摘要各查一次 SQLite）
        var (knownThreadIds, knownMsgKeys) = _db.LoadZohoKeys(folder.Name);
        var windowCutoffMs = DateTimeOffset.UtcNow.AddDays(-_config.FirstSyncDays).ToUnixTimeMilliseconds();

        // ---- 阶段 1：扫描列表，收集窗口内/游标后 且 未下载 的邮件 ----
        int scanned = 0;
        while (!stop)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"正在扫描{label}列表… 已扫描 {scanned} 封");
            var page = await api.ListMessagesAsync(accountId, folder.Id, start, pageSize, ct);
            if (page.Count == 0) break;
            foreach (var m in page)
            {
                var recv = long.TryParse(m.ReceivedTime, out var r) ? r : 0;
                if (recv > newestRecv) newestRecv = recv;
                if (!fullScan && recv <= cursor) { stop = true; break; }   // 增量：到达上次同步点
                if (fullScan && !WithinWindow(recv, windowCutoffMs))
                {
                    // 全量：超出时间窗口。已关注线索的延续（本地已有同 Zoho 线程）仍纳入，补拉其历史邮件；
                    // 无关旧邮件则跳过继续翻页（可能还有其他已关注线程的旧邮件），避免漏掉。
                    if (m.ThreadId > 0 && knownThreadIds.Contains(m.ThreadId))
                    {
                        // 命中已关注线索 → 落入下面正常纳入
                    }
                    else
                    {
                        continue;
                    }
                }
                scanned++;
                // 自动发现客服邮箱：扫描参与者中 “support@…manageengine…” 的地址自动加入关注列表
                AutoTrackSupportMailboxes(m.FromAddress, m.ToAddress, m.CcAddress);
                // 从收件/抄送的 “姓名<邮箱>” 累积联系人姓名（供提新工单窗口显示）
                AccumulateContactNames(m.ToAddress, m.CcAddress);
                // 先判断是否属于关注的邮箱，再看本地是否已下载：
                // 新增关注邮箱后全量重扫时，能重新拉取其相关且未下载的邮件
                if (!IsMonitoredSummary(m, knownThreadIds)) continue;
                // 额外归档夹：只收与工单体系相关的（主题带工单号，或属于本地已存在的同一 Zoho 对话），
                // 邮件列表/订阅/通知夹里的无关邮件不进库。
                if (extraFolder &&
                    string.IsNullOrEmpty(SubjectParser.Parse(m.Subject ?? "")?.TicketNumber) &&
                    !(m.ThreadId > 0 && knownThreadIds.Contains(m.ThreadId)))
                    continue;
                if (knownMsgKeys.Contains(DatabaseService.ZohoKey(folder.Name, m.MessageId.ToString())))
                    continue;                                                // 已下载，跳过
                toDownload.Add(m);
            }
            if (!stop) start += pageSize;
        }

        // ---- 阶段 2：并发下载内容（N 路，N=并发设置），写库串行化，报告准确进度 ----
        int downloaded = 0;
        using var writeLock = new SemaphoreSlim(1, 1); // SQLite 写锁：下载可并行，入库排队
        var knownLock = new object();                  // knownThreadIds/knownMsgKeys 会在 N 路下载里增删，读写都要加锁
        try
        {
            await Parallel.ForEachAsync(toDownload, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(_config.SyncConcurrency, 1, 10),
                CancellationToken = ct
            }, async (m, ct2) =>
            {
                var email = await api.ToEmailMessageAsync(accountId, folder.Id, m, folder.Name, ct2);
                if (email == null)
                {
                    var d0 = Interlocked.Increment(ref downloaded);
                    progress?.Report($"正在下载{label}… {d0}/{toDownload.Count}");
                    return;
                }
                bool monitored;
                lock (knownLock) monitored = IsMonitoredZoho(email, knownThreadIds);
                if (monitored)
                {
                    // 归档夹里的副本可能换了 MessageId（正文/主题没变）：按“同主题+同正文”认作已入库，避免重复
                    if (extraFolder && _db.EmailExistsByContent(email.ContentHash, email.Subject))
                    {
                        var d1 = Interlocked.Increment(ref downloaded);
                        progress?.Report($"正在下载{label}… {d1}/{toDownload.Count}");
                        return;
                    }
                    var parsed = SubjectParser.Parse(email.Subject);
                    if (parsed != null)
                    {
                        email.TicketNumber = parsed.TicketNumber;
                        email.Product = parsed.Product;
                        email.Enterprise = parsed.Enterprise;
                        email.FaultDescription = parsed.Fault;
                    }
                    // 厂商通知邮件（如 bonitas 日志上传）标题无工单号，但正文含 “Ticket - id : 8607918” → 提取工单号归入对应线索
                    if (string.IsNullOrEmpty(email.TicketNumber))
                        email.TicketNumber = ExtractTicketFromBody(email.BodyText);
                    await writeLock.WaitAsync(ct2);
                    try
                    {
                        _db.UpsertEmail(email);
                        InlineImageStorage.Save(email);
                        lock (knownLock)
                        {
                            if (email.ZohoThreadId is > 0) knownThreadIds.Add(email.ZohoThreadId.Value);
                            knownMsgKeys.Add(DatabaseService.ZohoKey(email.Folder, email.ZohoMessageId));
                        }
                        newCount++;
                    }
                    finally { writeLock.Release(); }
                }
                var d = Interlocked.Increment(ref downloaded);
                progress?.Report($"正在下载{label}… {d}/{toDownload.Count}");
            });
        }
        catch (OperationCanceledException)
        {
            App.Log("ZohoDownload", new Exception($"阶段2下载被取消：{folder.Name} 已下载 {downloaded}/{toDownload.Count}"));
            throw; // 取消继续向上传播，让调用方快速收尾
        }

        if (newestRecv > 0)
            _db.SetZohoCursor(folder.Name, newestRecv);
        return newCount;
    }

    /// <summary>文件夹显示名：Inbox→收件箱，Sent→已发送，其余原样。</summary>
    private static string FolderLabel(string name) => name.ToLowerInvariant() switch
    {
        "inbox" => "收件箱",
        "sent" => "已发送",
        _ => name
    };

    /// <summary>全量扫描时判断 receivedTime(ms) 是否在 首次同步时间窗口 内（cutoff 由调用方一次算好，避免逐条重算）。</summary>
    private static bool WithinWindow(long receivedMs, long cutoffMs) => receivedMs >= cutoffMs;

    /// <summary>任一关注客服邮箱出现在 收件人/抄送/发件人 中即纳入；已关注线索（同 Zoho 线程）的邮件也纳入。</summary>
    private bool IsMonitoredZoho(EmailMessage e, HashSet<long> knownThreadIds)
    {
        if (IsNotificationSender(e.FromAddress)) return true; // 厂商通知（如日志上传）直接采集
        if (_monitored.Count == 0) return true;
        // 已关注线索的延续/回复：本地已有同 Zoho 线程的邮件即纳入
        if (e.ZohoThreadId is > 0 && knownThreadIds.Contains(e.ZohoThreadId.Value)) return true;
        if (_monitored.Contains(e.FromAddress)) return true;
        foreach (var a in SplitList(e.ToAddresses))
            if (_monitored.Contains(a)) return true;
        foreach (var a in SplitList(e.CcAddresses))
            if (_monitored.Contains(a)) return true;
        return false;
    }

    /// <summary>厂商工单通知发件人（如日志上传通知），即使不在关注列表也应采集，用于更新线索状态。</summary>
    private static readonly string[] NotificationSenders =
    {
        "bonitas@notification.zohocorpsite.com"
    };

    private static bool IsNotificationSender(string? from)
        => !string.IsNullOrEmpty(from) &&
           NotificationSenders.Any(s => string.Equals(from, s, StringComparison.OrdinalIgnoreCase));

    /// <summary>从邮件正文提取工单号（如 “Ticket - id : 8607918”），用于把标题无工单号的厂商通知归入对应线索。</summary>
    private static string ExtractTicketFromBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var m = System.Text.RegularExpressions.Regex.Match(body,
            @"ticket\s*[-–—]?\s*(?:id|number|no\.?)\s*[:：]?\s*(\d{4,})",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : "";
    }

    /// <summary>列表摘要中 发件人/收件人/抄送 任一命中关注客服邮箱即纳入（下载前用邮件头预判）。</summary>
    private bool IsMonitoredSummary(ZohoMessageSummary m, HashSet<long> knownThreadIds)
    {
        if (IsNotificationSender(m.FromAddress)) return true; // 厂商通知（如日志上传）直接采集
        if (_monitored.Count == 0) return true;
        // 已关注线索的延续/回复：本地已有同 Zoho 线程的邮件，即使参与人不在关注列表也纳入
        if (m.ThreadId > 0 && knownThreadIds.Contains(m.ThreadId)) return true;
        if (_monitored.Contains(m.FromAddress)) return true;
        foreach (var a in ExtractAddressesFromString(m.ToAddress))
            if (_monitored.Contains(a)) return true;
        foreach (var a in ExtractAddressesFromString(m.CcAddress))
            if (_monitored.Contains(a)) return true;
        return false;
    }

    /// <summary>从地址串中提取所有邮箱地址（Zoho 的 to/cc 常带姓名与 HTML 编码）。</summary>
    private static IEnumerable<string> ExtractAddressesFromString(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Equals("Not Provided", StringComparison.OrdinalIgnoreCase))
            yield break;
        s = System.Net.WebUtility.HtmlDecode(s);
        foreach (System.Text.RegularExpressions.Match x in
            System.Text.RegularExpressions.Regex.Matches(s, @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}"))
            yield return x.Value;
    }

    /// <summary>判断是否为可自动重试的网络类错误（连接中断/超时/协议断开）。认证失败、用户取消除外。</summary>
    private static bool IsRetryableNetworkError(Exception ex)
    {
        if (ex is OperationCanceledException or MailKit.Security.AuthenticationException) return false;
        return ex is System.IO.IOException
            or System.Net.Sockets.SocketException
            or System.TimeoutException
            or MailKit.ProtocolException;
    }

    /// <summary>
    /// 自动收取循环：用 IMAP IDLE 持续监听收件箱，收到“新邮件到达”通知即自动执行一次完整同步；
    /// 连接中断自动等待后重连。由主视图在 启用自动收取 且 已配置邮箱 时启动，取消令牌停止。
    /// </summary>
    public async Task RunAutoSyncLoopAsync(Action<int>? onSynced, IProgress<string>? progress, CancellationToken ct)
    {
        // Zoho REST 模式：轮询（按设置的“自动刷新周期”，默认 15 分钟；增量+断点续传，无新邮件时开销很小）
        bool useZoho = ResolveSyncMode() == "Zoho";
        if (useZoho)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    progress?.Report("正在监听新邮件…");
                    var n = await SyncAndProcessAsync(progress, ct);
                    if (n > 0) onSynced?.Invoke(n);
                }
                // 仅用户主动停止(ct 已取消)才退出循环；网络超时/中断(TaskCanceledException)当作失败继续等下一个周期重试
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) { progress?.Report("自动收取已停止"); break; }
                }
                catch (Exception ex)
                {
                    progress?.Report($"自动同步失败：{ex.Message}");
                }
                try { await Task.Delay(TimeSpan.FromMinutes(Math.Clamp(_config.AutoSyncMinutes, 1, 1440)), ct); }
                catch (OperationCanceledException) { progress?.Report("自动收取已停止"); break; }
            }
            return;
        }

        // IMAP 模式：IDLE 监听
        var imap = new ImapSyncService(_config);
        while (!ct.IsCancellationRequested)
        {
            bool newMail;
            try
            {
                progress?.Report("正在监听新邮件…");
                newMail = await imap.WaitForNewMailAsync(_config.ImapFolder, TimeSpan.FromMinutes(25), ct);
            }
            // 仅用户主动停止(ct 已取消)才退出；网络超时/中断当作失败稍后自动重连
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            catch (Exception ex)
            {
                progress?.Report($"自动收取连接中断（{ex.Message}），稍后自动重连…");
                try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            if (ct.IsCancellationRequested || !newMail) continue;
            try
            {
                progress?.Report("检测到新邮件，正在自动同步…");
                var n = await SyncAndProcessAsync(progress, ct);
                onSynced?.Invoke(n);
            }
            // 仅用户主动停止(ct 已取消)才退出；网络超时/中断当作失败继续监听重试
            catch (OperationCanceledException) { if (ct.IsCancellationRequested) break; }
            catch (Exception ex)
            {
                progress?.Report($"自动同步失败：{ex.Message}");
            }
        }
    }

    public void RebuildThreads()
    {
        _rebuildLock.Wait();
        try
        {
            ReparseSubjects();
            var all = _db.LoadAllEmails();
            var threads = new ThreadBuilder().Build(all);
            _db.PersistThreads(threads);
            // 每个线程的首封邮件保留原主题，不做 AI 提炼
            _db.ClearFirstEmailTitles();
        }
        finally
        {
            _rebuildLock.Release();
        }
    }

    /// <summary>对库中所有邮件重新解析主题，补齐 工单号/产品/客户/故障 字段（幂等）。</summary>
    public void ReparseSubjects()
    {
        var all = _db.LoadEmailsMeta();
        foreach (var e in all)
        {
            var parsed = SubjectParser.Parse(e.Subject);
            if (parsed == null) continue;
            // 只填空缺：已存在的 产品/客户（手工指定或 AI 分析）不被主题解析覆盖
            var product = e.Product.Length > 0 ? e.Product : parsed.Product;
            var enterprise = e.Enterprise.Length > 0 ? e.Enterprise : parsed.Enterprise;
            enterprise = ResolveEnterpriseName(enterprise); // 英文企业名对照 域名→企业 映射表翻译成中文
            if (parsed.TicketNumber == e.TicketNumber && product == e.Product &&
                enterprise == e.Enterprise && parsed.Fault == e.FaultDescription) continue;
            _db.UpdateEmailMeta(e.Id, new ParsedSubject(parsed.TicketNumber, product, enterprise, parsed.Fault));
        }
    }

    /// <summary>
    /// 英文企业名对照 域名→企业 映射表翻译成中文：若企业名与某映射域名的某个标签匹配
    /// （如 want-want ↔ want-want.com），则用该映射的中文企业名替换；已是中文或找不到匹配则原样返回。
    /// </summary>
    public string ResolveEnterpriseName(string enterprise)
    {
        if (string.IsNullOrEmpty(enterprise) || SubjectParser.ContainsCjk(enterprise)) return enterprise;
        foreach (var kv in _config.DomainEnterpriseMappings)
            if (DomainContainsLabel(kv.Key, enterprise))
                return kv.Value;
        return enterprise;
    }

    /// <summary>域名是否包含与某名称相同的标签（不区分大小写，如 want-want.com 含 want-want）。</summary>
    private static bool DomainContainsLabel(string domain, string name)
    {
        foreach (var label in domain.Split('.'))
            if (string.Equals(label.Trim(), name, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>对缺客户的邮件，从其 发件/收件/抄送 地址的邮箱域名按 域名→企业 映射补齐企业。</summary>
    public void ApplyDomainMappings()
    {
        var mappings = _config.DomainEnterpriseMappings;
        if (mappings.Count == 0) return;
        var all = _db.LoadEmailsMeta();
        foreach (var e in all)
        {
            if (!string.IsNullOrEmpty(e.Enterprise)) continue;
            var enterprise = FindEnterpriseFromAddresses(e, mappings);
            if (string.IsNullOrEmpty(enterprise)) continue;
            _db.UpdateEmailMeta(e.Id, new ParsedSubject(e.TicketNumber, e.Product, enterprise, e.FaultDescription));
        }
    }

    /// <summary>从 发件/收件/抄送 地址域名（含子域后缀）匹配映射，返回企业名称。</summary>
    private static string FindEnterpriseFromAddresses(EmailMessage e, Dictionary<string, string> mappings)
    {
        var addresses = new List<string> { e.FromAddress };
        addresses.AddRange(SplitList(e.ToAddresses));
        addresses.AddRange(SplitList(e.CcAddresses));
        foreach (var addr in addresses)
        {
            var at = addr.LastIndexOf('@');
            if (at < 0 || at == addr.Length - 1) continue;
            var domain = addr[(at + 1)..].Trim();
            if (domain.Length == 0) continue;
            if (IsVendorDomain(domain)) continue;                              // 厂家域名（zoho/manageengine）不是客户
            foreach (var kv in mappings)
            {
                if (string.Equals(domain, kv.Key, StringComparison.OrdinalIgnoreCase) ||
                    domain.EndsWith("." + kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
        }
        return "";
    }

    /// <summary>厂家域名：含 zoho 或 manageengine 的是本产品厂家（Zoho/ManageEngine）人员，不是客户企业。</summary>
    private static bool IsVendorDomain(string domain) =>
        domain.Contains("zoho", StringComparison.OrdinalIgnoreCase) ||
        domain.Contains("manageengine", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 自动学习 域名→企业 映射：对主题中已用方括弧标注企业名称的邮件（这类邮件往往在首封中抄送了客户），
    /// 从其 发件/收件/抄送 地址的域名推断 域名→企业 并自动加入映射表。
    /// 不覆盖已有映射、跳过 本机账号/客服邮箱 的域名（那些不可能是客户企业域名）。
    /// </summary>
    public void AutoLearnDomainMappings()
    {
        var mappings = _config.DomainEnterpriseMappings;
        var serviceDomains = GetServiceDomains();
        var toAdd = new List<(string Domain, string Enterprise)>();

        foreach (var e in _db.LoadEmailsMeta())
        {
            // 仅当主题本身用标签（方括弧）标注了企业，才作为学习依据
            var parsed = SubjectParser.Parse(e.Subject);
            if (parsed == null || parsed.Enterprise.Length == 0) continue;

            foreach (var domain in DomainsOf(e))
            {
                if (serviceDomains.Contains(domain)) continue;                 // 本机/客服域名
                if (IsVendorDomain(domain)) continue;                          // 厂家域名（zoho/manageengine）不是客户
                if (mappings.ContainsKey(domain)) continue;                    // 已有映射不覆盖
                if (toAdd.Any(x => string.Equals(x.Domain, domain, StringComparison.OrdinalIgnoreCase)))
                    continue;                                                  // 已排队不重复
                toAdd.Add((domain, parsed.Enterprise));
            }
        }

        if (toAdd.Count == 0) return;
        foreach (var (domain, enterprise) in toAdd)
            mappings[domain] = enterprise;
        SaveConfig(_config); // 持久化，可在 设置→域名→企业 中查看/删除
    }

    /// <summary>本机账号 + 关注的客服邮箱域名（这些域名不可能是客户企业域名）。</summary>
    private HashSet<string> GetServiceDomains()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddDomain(set, _config.ImapUsername);
        foreach (var addr in _monitored) AddDomain(set, addr);
        return set;
    }

    private static void AddDomain(HashSet<string> set, string address)
    {
        var at = address.LastIndexOf('@');
        if (at >= 0 && at < address.Length - 1) set.Add(address[(at + 1)..].Trim());
    }

    /// <summary>取一封邮件 发件/收件/抄送 地址的所有域名（去重、小写）。</summary>
    private static List<string> DomainsOf(EmailMessage e)
    {
        var list = new List<string>();
        void Add(string? address)
        {
            if (string.IsNullOrWhiteSpace(address)) return;
            var at = address.LastIndexOf('@');
            if (at < 0 || at == address.Length - 1) return;
            var domain = address[(at + 1)..].Trim().ToLowerInvariant();
            if (domain.Length == 0 || list.Contains(domain, StringComparer.OrdinalIgnoreCase)) return;
            list.Add(domain);
        }
        Add(e.FromAddress);
        foreach (var a in SplitList(e.ToAddresses)) Add(a);
        foreach (var a in SplitList(e.CcAddresses)) Add(a);
        return list;
    }

    /// <summary>把 域名→企业 映射从设置字符串解析为字典。</summary>
    private static Dictionary<string, string> ParseMappings(string s)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(s)) return dict;
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(s);
            if (parsed != null)
                foreach (var kv in parsed)
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        dict[kv.Key.Trim()] = kv.Value.Trim();
        }
        catch (Exception ex) { App.Log("ParseDomainMappings", ex); } // 配置损坏时静默回空，但要留痕便于排查
        return dict;
    }

    /// <summary>对主题未按约定标注 产品/客户 的邮件，用 AI 从主题与邮箱地址中分析补齐。</summary>
    private async Task EnrichMissingMetaAsync(IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_config.DeepSeekApiKey)) return;
        // 只分析“尚未尝试过 AI 元数据分析”的缺字段邮件（MetaAnalyzed=0）：
        // 老库历史积压的缺字段邮件（多为分析不出的厂商客服邮件）已被迁移标记为已尝试，不再每次同步反复交给 AI
        var pending = new List<EmailMessage>();
        var mappedIds = new List<long>(); // 已用 域名→企业 映射补全的，也标记为已尝试
        foreach (var e in _db.LoadEmailsMissingMeta())
        {
            if (!string.IsNullOrEmpty(e.Product) && !string.IsNullOrEmpty(e.Enterprise)) continue;
            if (string.IsNullOrEmpty(e.Enterprise))
            {
                var ent = FindEnterpriseFromAddresses(e, _config.DomainEnterpriseMappings);
                if (!string.IsNullOrEmpty(ent))
                {
                    _db.UpdateEmailMeta(e.Id, new ParsedSubject(e.TicketNumber, e.Product, ent, e.FaultDescription));
                    mappedIds.Add(e.Id); // 企业已由域名映射确定，不再调 AI
                    continue;
                }
            }
            if (string.IsNullOrEmpty(e.Product) || string.IsNullOrEmpty(e.Enterprise))
                pending.Add(e);
        }
        try
        {
            if (pending.Count == 0) return;
            using var ai = new DeepSeekService(_config);
            int done = 0;
            var tasks = pending.Select(async e =>
            {
                ct.ThrowIfCancellationRequested();
                var r = await ai.ExtractMetaAsync(e, ct);
                if (r != null)
                {
                    var product = string.IsNullOrEmpty(e.Product) ? r.Value.Product : e.Product;
                    var enterprise = string.IsNullOrEmpty(e.Enterprise) ? r.Value.Enterprise : e.Enterprise;
                    enterprise = ResolveEnterpriseName(enterprise); // 英文企业名对照 域名→企业 映射表翻译成中文
                    _db.UpdateEmailMeta(e.Id, new ParsedSubject(e.TicketNumber, product, enterprise, e.FaultDescription));
                }
                var d = Interlocked.Increment(ref done);
                progress?.Report($"正在分析产品/客户… {d}/{pending.Count}");
            });
            await Task.WhenAll(tasks);
        }
        finally
        {
            // 无论 AI 成功与否，本次处理过的邮件都标记“已尝试”，下次同步不再重复分析
            _db.MarkEmailsMetaAnalyzed(pending.Select(e => e.Id).Concat(mappedIds));
        }
    }

    /// <summary>清空下载的本地邮件与工单（保留全部配置）。与同步共用同一把锁，避免清空与同步并发写库。</summary>
    public async Task ClearAllDataAsync()
    {
        await _syncLock.WaitAsync();
        try
        {
            _db.ClearAllData();
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>获取库中已有的产品/客户列表，供手工指定时选择。</summary>
    public List<string> GetKnownProducts() => _db.GetKnownProducts();
    public List<string> GetKnownEnterprises() => _db.GetKnownEnterprises();

    // ================= 提新工单（发信） =================

    /// <summary>可用的客服收件邮箱（关注的客服邮箱，去重并按字母序稳定排序，避免每次打开下拉顺序变化）。</summary>
    public List<string> GetSupportRecipients()
        => _monitored.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

    // ================= 联系人姓名映射（从收件/抄送的 “姓名<邮箱>” 提取） =================
    private readonly Dictionary<string, Dictionary<string, int>> _contactNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>从 to/cc 原始地址串累积 邮箱→姓名 出现次数（姓名取出现最多者）。</summary>
    private void AccumulateContactNames(params string[] addressStrings)
    {
        foreach (var s in addressStrings)
            foreach (var (email, name) in ZohoMailApiService.ExtractContactNames(s))
            {
                if (email.Length == 0) continue;
                if (!_contactNames.TryGetValue(email, out var m))
                {
                    m = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    _contactNames[email] = m;
                }
                var key = string.IsNullOrWhiteSpace(name) ? "" : name;
                m[key] = m.GetValueOrDefault(key) + 1;
            }
    }

    /// <summary>把本次同步累积的联系人姓名持久化（每邮箱取出现次数最多的姓名，覆盖合并进既有映射）。</summary>
    private void FlushContactNames()
    {
        if (_contactNames.Count == 0) return;
        var merged = LoadContactNames();
        foreach (var kv in _contactNames)
        {
            var best = kv.Value.OrderByDescending(x => x.Value).First().Key;
            if (!string.IsNullOrWhiteSpace(best)) merged[kv.Key] = best;
        }
        _db.SetSetting("contact_names", JsonSerializer.Serialize(merged));
        _contactNames.Clear();
    }

    /// <summary>已提取的 邮箱→姓名 映射（可能为空）。</summary>
    public Dictionary<string, string> LoadContactNames()
    {
        var s = _db.GetSetting("contact_names");
        if (string.IsNullOrWhiteSpace(s)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? new Dictionary<string, string>();
            return new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            App.Log("LoadContactNames", ex); // 联系人映射损坏时回空，留痕便于排查
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>把邮箱列表格式化为 “姓名 <邮箱>”（姓名取联系人映射；无姓名则纯邮箱）。</summary>
    public List<string> FormatRecipients(IEnumerable<string> emails)
    {
        var names = LoadContactNames();
        return emails.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(e => names.TryGetValue(e, out var n) && !string.IsNullOrWhiteSpace(n) ? $"{n} <{e}>" : e)
            .ToList();
    }

    /// <summary>从 “姓名 <邮箱>” 提取纯邮箱；没有尖括号则原样返回（可编辑下拉可能直接输入邮箱）。</summary>
    public static string ExtractEmail(string display)
    {
        var m = System.Text.RegularExpressions.Regex.Match(display ?? "", @"<([^<>]+)>");
        return m.Success ? m.Groups[1].Value.Trim() : (display ?? "").Trim();
    }

    /// <summary>某客户的接口人邮箱：从邮件库中该客户相关邮件里出现的客户方邮箱（排除 我方/客服/厂商 域名）。</summary>
    public List<string> GetCustomerContacts(string enterprise)
    {
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(enterprise)) return set.ToList();
        // 只取该企业相关邮件的三列地址（不再是全库元数据里内存筛）
        foreach (var row in _db.GetEnterpriseAddresses(enterprise))
        {
            AddCustomerContact(row.FromAddress, set);
            foreach (var a in SplitList(row.ToAddresses)) AddCustomerContact(a, set);
            foreach (var a in SplitList(row.CcAddresses)) AddCustomerContact(a, set);
        }
        return set.ToList();
    }

    private void AddCustomerContact(string addr, SortedSet<string> set)
    {
        if (string.IsNullOrWhiteSpace(addr) || IsInternalAddress(addr)) return;
        set.Add(addr.Trim());
    }

    /// <summary>是否为 我方/厂商/客服 内部地址（不是客户接口人）：本机邮箱、关注客服邮箱、我方同事域名、厂商(zoho/manageengine)域名。</summary>
    private bool IsInternalAddress(string addr)
    {
        addr = addr.Trim();
        if (string.Equals(addr, _config.ImapUsername, StringComparison.OrdinalIgnoreCase)) return true;
        if (IsMonitoredAddress(addr)) return true;
        var at = addr.LastIndexOf('@');
        if (at < 0 || at == addr.Length - 1) return true;
        var domain = addr[(at + 1)..].Trim();
        if (domain.Contains("zoho", StringComparison.OrdinalIgnoreCase) ||
            domain.Contains("manageengine", StringComparison.OrdinalIgnoreCase)) return true; // 厂商域名
        foreach (var d in _config.MySupportDomains)
        {
            var dd = d.Trim();
            if (dd.Length == 0) continue;
            if (string.Equals(dd, domain, StringComparison.OrdinalIgnoreCase) ||
                domain.EndsWith("." + dd, StringComparison.OrdinalIgnoreCase)) return true; // 我方同事域名
        }
        return false;
    }

    /// <summary>我方同事（设置中“我方域名”下的邮箱，排除本人）：从邮件库出现的地址中筛出，供提工单抄送候选。</summary>
    public List<string> GetColleagueContacts()
    {
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _db.GetAllAddressColumns())
        {
            AddColleague(row.FromAddress, set);
            foreach (var a in SplitList(row.ToAddresses)) AddColleague(a, set);
            foreach (var a in SplitList(row.CcAddresses)) AddColleague(a, set);
        }
        return set.ToList();
    }

    private void AddColleague(string addr, SortedSet<string> set)
    {
        addr = (addr ?? "").Trim();
        if (string.IsNullOrWhiteSpace(addr)) return;
        if (string.Equals(addr, _config.ImapUsername, StringComparison.OrdinalIgnoreCase)) return; // 排除本人
        var at = addr.LastIndexOf('@');
        if (at < 0 || at == addr.Length - 1) return;
        var local = addr[..at].ToLowerInvariant();
        var domain = addr[(at + 1)..].Trim();
        // 排除客服/厂商支持邮箱（收信人，不是同事）：已被关注 或 @前含 support 且 @后含 manageengine/zohocorp
        if (IsMonitoredAddress(addr)) return;
        var dl = domain.ToLowerInvariant();
        if (local.Contains("support") && (dl.Contains("manageengine") || dl.Contains("zohocorp")))
            return;
        foreach (var d in _config.MySupportDomains)
        {
            var dd = d.Trim();
            if (dd.Length == 0) continue;
            if (string.Equals(dd, domain, StringComparison.OrdinalIgnoreCase) ||
                domain.EndsWith("." + dd, StringComparison.OrdinalIgnoreCase))
            {
                set.Add(addr);
                return;
            }
        }
    }

    /// <summary>发送工单邮件（Zoho Mail REST 优先；未配置 Zoho 时回退 SMTP 发送）。
    /// Zoho 需要 ZohoMail.messages.CREATE scope，发件人=当前账号；SMTP 需在“设置→SMTP 发送”配置服务器。
    /// 返回 (成功, 错误信息)。</summary>
    public async Task<(bool Success, string? Error)> SendTicketEmailAsync(
        string to, string? cc, string subject, string content,
        IEnumerable<string>? attachments = null, CancellationToken ct = default)
    {
        bool zohoOk = !string.IsNullOrEmpty(_config.ZohoClientId) && !string.IsNullOrEmpty(_config.ZohoRefreshToken);
        bool smtpOk = !string.IsNullOrWhiteSpace(_config.SmtpHost);
        if (!zohoOk && !smtpOk)
            return (false, "未配置发送通道：请在“设置”→“Zoho REST API”（优先）或“SMTP 发送”（回退）中完成配置。");
        try
        {
            // Zoho REST：发件人必须是该 Zoho 账号地址（同步设置中的账号）
            if (zohoOk)
            {
                var from = _config.ImapUsername;
                if (string.IsNullOrEmpty(from))
                    return (false, "未配置发件邮箱（同步设置中的 IMAP 账号）。");
                var api = ZohoApi();
                var accountId = await api.GetAccountIdAsync(ct);
                if (accountId == null) return (false, "无法获取 Zoho 账号，请检查 Zoho REST API 配置。");
                return await api.SendEmailAsync(accountId.Value, from, to, cc, subject, content, "html", ct, attachments);
            }
            // SMTP 回退：账号/密码留空自动用 IMAP 凭据；发件人取 SMTP 账号或 IMAP 账号
            var fromSmtp = string.IsNullOrWhiteSpace(_config.SmtpUsername) ? _config.ImapUsername : _config.SmtpUsername;
            if (string.IsNullOrEmpty(fromSmtp))
                return (false, "未配置发件邮箱（SMTP 账号或同步设置中的 IMAP 账号）。");
            return await new SmtpSendService(_config).SendAsync(fromSmtp, to, cc, subject, content, attachments, ct);
        }
        catch (Exception ex)
        {
            return (false, $"发送失败：{ex.Message}");
        }
    }

    // ================= 签名 =================

    /// <summary>加载全部签名（无则返回空列表）。</summary>
    public List<EmailSignature> LoadSignatures()
    {
        var s = _db.GetSetting("signatures");
        if (string.IsNullOrWhiteSpace(s)) return new List<EmailSignature>();
        try { return JsonSerializer.Deserialize<List<EmailSignature>>(s) ?? new List<EmailSignature>(); }
        catch (Exception ex) { App.Log("LoadSignatures", ex); return new List<EmailSignature>(); } // 签名损坏时回空，留痕便于排查
    }

    /// <summary>保存全部签名（覆盖）。</summary>
    public void SaveSignatures(List<EmailSignature> list)
        => _db.SetSetting("signatures", JsonSerializer.Serialize(list));

    /// <summary>读取某封邮件的 AI 翻译缓存（持久化到数据库，未翻译过返回空串）。</summary>
    public string GetEmailTranslation(long id) => _db.GetEmailTranslation(id);

    /// <summary>保存某封邮件的 AI 翻译结果到数据库（下次加载直接读库，不重复调用 AI）。</summary>
    public void SetEmailTranslation(long id, string text) => _db.SetEmailTranslation(id, text);

    /// <summary>按线程批量设置 产品/客户（只覆盖非空字段）。</summary>
    public void SetThreadMeta(long threadId, string product, string enterprise)
        => _db.SetThreadMeta(threadId, product, enterprise);
    /// <summary>按根邮件 Id 定位线程并设置 产品/客户（根邮件 Id 稳定，线程重建后 ThreadId 会变）。</summary>
    public void SetThreadMetaByRootEmail(long rootEmailId, string product, string enterprise)
        => _db.SetThreadMetaByRootEmail(rootEmailId, product, enterprise);
    /// <summary>手工指定某封邮件及其同线程其他邮件（其余只填空缺）的 产品/客户，使整棵线程归位。</summary>
    public void SetEmailMeta(long id, string product, string enterprise)
    {
        _db.SetEmailAndThreadMeta(id, product, enterprise);
        RebuildThreads();
    }

    /// <summary>手工设置线程状态（记录理由，清空 AI 总结，避免与状态矛盾）。</summary>
    public void SetThreadStatus(long threadId, string status, string reason = "")
    {
        _db.UpdateThreadStatus(threadId, status, "", reason);
    }

    /// <summary>按根邮件 Id 定位线程并手工设置状态/理由（根邮件 Id 稳定，线程重建后 ThreadId 会变）。</summary>
    public void SetThreadStatusByRootEmail(long rootEmailId, string status, string reason = "")
        => _db.UpdateThreadStatusByRootEmail(rootEmailId, status, "", reason);

    /// <summary>清除所有“新同步”标记（用户已查看/跳转后调用）。</summary>
    public void MarkEmailsSeen() => _db.MarkEmailsSeen();

    /// <summary>按邮件 Id 列表批量清除“新同步”标记（客户/产品右键“全部已读”）。</summary>
    public void MarkEmailsSeen(IEnumerable<long> ids) => _db.MarkEmailsSeen(ids);

    /// <summary>设置/清除某封邮件的星标。</summary>
    public void SetEmailStarred(long id, bool starred) => _db.SetEmailStarred(id, starred);

    /// <summary>含星标邮件的线索 Id 集合（供“仅星标”过滤）。</summary>
    public HashSet<long> GetStarredThreadIds() => _db.GetStarredThreadIds();

    /// <summary>清除单封邮件的新同步标记（点击查看后即已读）。</summary>
    public void MarkEmailSeen(long id) => _db.MarkEmailSeen(id);

    /// <summary>设置/清除某封邮件的“忽略”标记，并重建线程（被忽略邮件退出原线索，重新归组）。</summary>
    public void SetEmailIgnored(long id, bool ignored)
    {
        _db.SetEmailIgnored(id, ignored);
        RebuildThreads();
    }

    /// <summary>加载所有被忽略的邮件（新到旧），供“被忽略的邮件”分组展示。</summary>
    public List<EmailMessage> LoadIgnoredEmails() => _db.LoadIgnoredEmails();

    // ================= 附件下载 =================

    /// <summary>附件缓存目录：%AppData%\TicketManager\attachments\&lt;emailId&gt;\&lt;附件名&gt;（已下载的直接复用）。</summary>
    private static string AttachmentCacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TicketManager", "attachments");

    /// <summary>下载某封邮件的指定附件到缓存目录并返回本地路径；已缓存直接返回；下载失败返回 null。</summary>
    public async Task<string?> DownloadAttachmentAsync(long emailId, string attachmentName, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(attachmentName)) return null;
        var email = _db.GetEmailById(emailId);
        if (email == null) return null;

        var dir = Path.Combine(AttachmentCacheDir, emailId.ToString());
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, SanitizeFileName(attachmentName));
        if (File.Exists(path)) return path; // 已下载过，直接复用

        byte[]? bytes = null;
        try
        {
            if (email.Uid > 0 && !string.IsNullOrEmpty(email.Folder))
            {
                // IMAP 路径：按 文件夹+UID+附件名 重连邮箱下载
                var imap = new ImapSyncService(_config);
                bytes = await imap.DownloadAttachmentAsync(email.Folder, email.Uid, attachmentName, ct);
            }
            else if (!string.IsNullOrEmpty(email.ZohoMessageId))
            {
                // Zoho 路径：历史邮件可能缺 folderId / 附件元数据，先回填（attachmentinfo），再按 attachmentId 下载
                if (email.ZohoFolderId <= 0 || email.Attachments.Count == 0)
                {
                    await EnsureAttachmentsAsync(emailId, ct);
                    email = _db.GetEmailById(emailId) ?? email;
                }
                var att = email.Attachments.FirstOrDefault(a =>
                    string.Equals(a.Name, attachmentName, StringComparison.OrdinalIgnoreCase));
                if (att != null && !string.IsNullOrEmpty(att.Id) && email.ZohoFolderId > 0 &&
                    long.TryParse(email.ZohoMessageId, out var zid))
                {
                    var api = ZohoApi();
                    var accountId = await api.GetAccountIdAsync(ct);
                    if (accountId is long acc)
                        bytes = await api.DownloadAttachmentAsync(acc, email.ZohoFolderId, zid, att.Id, ct);
                    else
                        App.Log("Zoho.DownloadAttachment", new Exception($"获取账号失败（邮件 {emailId}）：{api.LastError ?? "未知原因"}"));
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("DownloadAttachment", ex);
            bytes = null;
        }

        if (bytes == null || bytes.Length == 0) return null;
        await File.WriteAllBytesAsync(path, bytes, ct);
        return path;
    }

    /// <summary>把附件名规范化为安全文件名（去掉非法字符），保留中文与扩展名。</summary>
    private static string SanitizeFileName(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s) sb.Append(invalid.Contains(c) ? '_' : c);
        var name = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(name) ? "attachment" : name;
    }

    /// <summary>解析某封 Zoho 邮件的 folderId：优先已存值；为 0（历史邮件）时按文件夹名匹配 Zoho 文件夹列表并持久化。</summary>
    private async Task<long> ResolveZohoFolderIdAsync(EmailMessage email, ZohoMailApiService api, CancellationToken ct)
    {
        if (email.ZohoFolderId > 0) return email.ZohoFolderId;
        if (string.IsNullOrEmpty(email.Folder)) return 0;
        var acc = await api.GetAccountIdAsync(ct);
        if (acc is not long a) return 0;
        var folders = await api.GetFoldersAsync(a, ct);
        var fid = folders.FirstOrDefault(f => string.Equals(f.Name, email.Folder, StringComparison.OrdinalIgnoreCase))?.Id ?? 0;
        if (fid > 0)
        {
            email.ZohoFolderId = fid;
            _db.UpdateEmailZohoFolderId(email.Id, fid);
        }
        return fid;
    }

    /// <summary>
    /// 按需回填附件元数据：历史邮件（增量同步不重下）没有附件名，用户选中时拉取一次 Zoho attachmentinfo 提取附件名并入库。
    /// 仅支持 Zoho 邮件。返回语义：null=调用失败（限流/网络，应允许重试）；空列表=确认无附件；非空=附件列表。
    /// 失败原因（HTTP 状态、限流、OAuth 错误）会写入 error.log，并体现在返回的 null 上。
    /// </summary>
    public async Task<List<EmailAttachment>?> EnsureAttachmentsAsync(long emailId, CancellationToken ct = default)
    {
        var email = _db.GetEmailById(emailId);
        if (email == null) return null;
        if (email.Attachments.Count > 0) return email.Attachments;
        if (string.IsNullOrEmpty(email.ZohoMessageId)) return new List<EmailAttachment>();
        try
        {
            var api = ZohoApi();
            if (!long.TryParse(email.ZohoMessageId, out var zid)) return new List<EmailAttachment>();
            var accountId = await api.GetAccountIdAsync(ct);
            if (accountId is not long acc) { LogZohoFailure("EnsureAttachments", emailId, api); return null; } // 允许重试
            var fid = await ResolveZohoFolderIdAsync(email, api, ct); // 历史邮件 folderId 为 0，按文件夹名解析并回填
            if (fid <= 0) { LogZohoFailure("EnsureAttachments", emailId, api); return null; }                   // 允许重试
            var info = await api.GetAttachmentInfoAsync(acc, fid, zid, ct);
            if (info == null) { LogZohoFailure("EnsureAttachments", emailId, api); return null; }               // 允许重试
            var atts = ZohoMailApiService.ExtractAttachments(info);
            if (atts.Count > 0)
            {
                email.Attachments = atts;
                _db.UpdateEmailAttachments(emailId, atts);
            }
            return atts;
        }
        catch (Exception ex)
        {
            App.Log("EnsureAttachments", ex);
            return null; // 异常 → 允许重试
        }
    }

    /// <summary>把 Zoho 调用失败的具体原因（HTTP 状态 / OAuth 错误 / 限流）落到日志，便于区分“没权限”“被限流”“网络不通”。</summary>
    private static void LogZohoFailure(string action, long emailId, ZohoMailApiService api)
    {
        if (string.IsNullOrEmpty(api.LastError)) return;
        App.Log($"Zoho.{action}", new Exception($"邮件 {emailId} 调用失败：{api.LastError}"));
    }

    /// <summary>内嵌图片回填结果：Handled=true 表示已处理（回填成功或确认无图，可防重复）；NewBody 非空表示正文需刷新。</summary>
    public record InlineBackfillResult(bool Handled, string? NewBody);

    /// <summary>
    /// 历史邮件回填正文内嵌图片：BodyText 无占位符时重新拉取 Zoho content HTML，提取 &lt;img cid&gt; 占位符并下载 isInline 图片，
    /// 更新 DB 的 BodyText/InlineImages 并落盘图片。返回 Handled=false 表示 API 失败（限流等），允许下次重试。
    /// </summary>
    public async Task<InlineBackfillResult> EnsureInlineImagesAsync(long emailId, CancellationToken ct = default)
    {
        var email = _db.GetEmailById(emailId);
        if (email == null) return new InlineBackfillResult(false, null);
        if (InlineImage.HasPlaceholder(email.BodyText)) return new InlineBackfillResult(true, null); // 已回填
        if (string.IsNullOrEmpty(email.ZohoMessageId)) return new InlineBackfillResult(true, null); // 非 Zoho 不支持回填
        try
        {
            var api = ZohoApi();
            if (!long.TryParse(email.ZohoMessageId, out var zid)) return new InlineBackfillResult(true, null);
            var accountId = await api.GetAccountIdAsync(ct);
            if (accountId is not long acc) { LogZohoFailure("EnsureInlineImages", emailId, api); return new InlineBackfillResult(false, null); }
            var fid = await ResolveZohoFolderIdAsync(email, api, ct);
            if (fid <= 0) { LogZohoFailure("EnsureInlineImages", emailId, api); return new InlineBackfillResult(false, null); }
            var content = await api.GetMessageContentAsync(acc, fid, zid, ct);
            if (content == null) { LogZohoFailure("EnsureInlineImages", emailId, api); return new InlineBackfillResult(false, null); }
            var imageCids = new List<string>();
            var body = "";
            if (content.Value.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                body = ZohoMailApiService.StripHtmlKeepImages(c.GetString() ?? "", imageCids);
            if (!InlineImage.HasPlaceholder(body)) return new InlineBackfillResult(true, null); // 确认无内嵌图片

            // 下载 isInline 内嵌图片（按 cid 出现顺序与 isInline 附件顺序对应，尽力）
            var attachInfo = await api.GetAttachmentInfoAsync(acc, fid, zid, ct);
            var inlineFiles = new List<string>();
            var inlineBytes = new List<byte[]>();
            if (attachInfo != null && attachInfo.Value.TryGetProperty("attachments", out var attsArr) && attsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in attsArr.EnumerateArray())
                {
                    var isInline = a.TryGetProperty("isInline", out var inl) && inl.ValueKind == JsonValueKind.True;
                    var name = ZohoMailApiService.GetPropStr(a, "attachmentName");
                    if (!isInline || string.IsNullOrWhiteSpace(name)) continue;
                    var id = ZohoMailApiService.GetPropStr(a, "attachmentId");
                    var idx = inlineFiles.Count;
                    var ext = Path.GetExtension(name);
                    inlineFiles.Add($"img{idx}{(string.IsNullOrEmpty(ext) ? ".png" : ext)}");
                    inlineBytes.Add(string.IsNullOrEmpty(id)
                        ? Array.Empty<byte>()
                        : await api.DownloadAttachmentAsync(acc, fid, zid, id, ct) ?? Array.Empty<byte>());
                }
            }

            _db.UpdateEmailBodyAndInline(emailId, body, inlineFiles);
            var tmp = new EmailMessage { Id = emailId, InlineImages = inlineFiles, InlineImageBytes = inlineBytes.Count > 0 ? inlineBytes : null };
            InlineImageStorage.Save(tmp);
            return new InlineBackfillResult(true, body);
        }
        catch (Exception ex)
        {
            App.Log("EnsureInlineImages", ex);
            return new InlineBackfillResult(false, null);
        }
    }

    /// <summary>把指定线索内的所有新同步邮件标记为已读。</summary>
    public void MarkThreadSeen(long threadId) => _db.MarkThreadSeen(threadId);

    /// <summary>所有含新同步邮件的线索 Id（去重），用于根线索高亮与跳转。</summary>
    public HashSet<long> GetNewThreadIds() => _db.GetNewThreadIds();

    /// <summary>立即用 AI 为指定线程重新生成状态与总结，返回 (状态, 总结)；失败返回 null。</summary>
    public async Task<(string Status, string Summary)?> RegenerateThreadStatusAsync(
        long rootEmailId, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_config.DeepSeekApiKey)) return null;
        var tid = _db.ResolveThreadId(rootEmailId);
        if (tid <= 0) return null;
        var thread = _db.LoadThreadHeaders().FirstOrDefault(t => t.Id == tid);
        if (thread == null) return null;
        thread.Emails = _db.LoadEmailsByThreadId(tid);
        using var ai = new DeepSeekService(_config);
        var r = await ai.SummarizeThreadAsync(thread, ct: ct);
        if (r == null) return null;
        _db.UpdateThreadStatus(tid, r.Value.Status, r.Value.Summary, ""); // AI 采纳，清空手工理由
        progress?.Report("正在总结工单状态…");
        return r;
    }

    /// <summary>读取上次设置的“展开层次”（1-4，默认 3：线索首邮件）。</summary>
    public int GetExpandDepth()
        => int.TryParse(_db.GetSetting("expand_depth"), out var v) && v is >= 1 and <= 4 ? v : 3;

    /// <summary>持久化“展开层次”设置（重启后保留）。</summary>
    public void SetExpandDepth(int depth) => _db.SetSetting("expand_depth", depth.ToString());

    /// <summary>读取“平铺线索模式”设置：true=线索为一级平铺显示（默认 false=树形：客户→产品→线索）。</summary>
    public bool GetFlatThreadMode() => _db.GetSetting("flat_thread_mode") == "1";

    /// <summary>持久化“平铺线索模式”设置。</summary>
    public void SetFlatThreadMode(bool flat) => _db.SetSetting("flat_thread_mode", flat ? "1" : "0");

    public List<TicketThread> LoadThreads()
    {
        // 每个线程的首封邮件始终保留原主题（对已保存的旧数据也立即生效）
        _db.ClearFirstEmailTitles();
        // 只取线索表头，邮件只读一次（原先 LoadThreads 内部与这里各读一遍全量正文）
        var threads = _db.LoadThreadHeaders();
        var emails = _db.LoadAllEmails();
        var displayByThread = new ThreadBuilder().BuildDisplayByThread(emails);
        // 按 ThreadId 一次性分组，避免每个线程都对全量邮件线性过滤（O(T×E) → O(E)）
        var emailsByThread = emails.Where(e => e.ThreadId > 0)
            .GroupBy(e => e.ThreadId)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.DateSent).ToList());
        foreach (var t in threads)
        {
            if (displayByThread.TryGetValue(t.Id, out var roots))
                t.DisplayRoots = roots;
            // 让 t.Emails 与 DisplayRoots 共享同一批 EmailMessage 对象：
            // 否则点击清除某封邮件的 IsNew 不会反映到 HasNewMail（根线索加粗不消失）
            if (emailsByThread.TryGetValue(t.Id, out var list)) t.Emails = list;
            else t.Emails = new List<EmailMessage>();
        }
        ShelveStaleThreads(threads);       // 打开态但 1 个月没往来的线索 → 已搁置（搁置态）
        ApplyNoticeTitles(threads);   // 首封只是“受理通知”的线索（同事代提单）：标题改成真实标题
        return threads;
    }

    /// <summary>把“打开态但已超过 1 个月没有新邮件往来”的线索标成「已搁置」（改为搁置态）。
    /// 关闭态（已了结）与搁置态（如纳入开发计划）不在此列。
    /// 加载线索时当场生效（只改内存，不写库）；落库见 <see cref="ShelveStaleThreadsInDb"/>。</summary>
    private static void ShelveStaleThreads(List<TicketThread> threads, DateTimeOffset? now = null)
    {
        var n = now ?? DateTimeOffset.Now;
        foreach (var t in threads)
            if (t.ShouldShelve(n)) t.Shelve();
    }

    /// <summary>同上的落库版（同步收尾时跑一次）：时间在走，即使本次同步没有新邮件，也会有线 索变旧。
    /// 确定性规则，不调 AI。返回本次新搁置的条数。</summary>
    public int ShelveStaleThreadsInDb(DateTimeOffset? now = null)
    {
        var n = now ?? DateTimeOffset.Now;
        int count = 0;
        foreach (var t in _db.LoadThreads())
        {
            if (!t.ShouldShelve(n)) continue;
            t.Shelve();
            _db.UpdateThreadStatus(t.Id, t.Status, t.StatusSummary, t.StatusReason);
            count++;
        }
        return count;
    }

    /// <summary>把“首封只是自动通知”的线索标题改成真实标题。只改内存（不写库、不调 AI）：
    /// 加载是同步路径，写库反而造成“每次加载都写一遍”；需要落库/需要 AI 兜底的在同步的标题生成阶段做。
    /// 真实标题如果是英文，优先用已缓存的 AI 中文译名（见 <see cref="TranslateNoticeTitlesAsync"/>）。</summary>
    private void ApplyNoticeTitles(List<TicketThread> threads)
    {
        Dictionary<string, string>? translations = null;
        foreach (var t in threads)
        {
            var first = t.Emails.Count > 0 ? t.Emails[0] : null;
            if (first == null || !SubjectParser.IsAutoNotice(first.Subject)) continue;
            var title = ResolveNoticeTitle(t.Emails, first);
            if (title.Length == 0) continue;
            if (!SubjectParser.ContainsCjk(title))
            {
                translations ??= _db.LoadTitleTranslations();
                if (translations.TryGetValue(title, out var zh)) title = zh;
            }
            first.AiTitle = title;
        }
    }

    /// <summary>通知类首封的真实标题：① 线程里第一封“非通知”邮件的主题（往往就是工单标题）；② 通知正文里引用的工单标题。
    /// 都拿不到返回空串（线程里只有回执 —— 等后续邮件来了再定）。</summary>
    public static string ResolveNoticeTitle(IReadOnlyList<EmailMessage> threadEmails, EmailMessage notice)
    {
        foreach (var e in threadEmails)
        {
            if (ReferenceEquals(e, notice) || SubjectParser.IsAutoNotice(e.Subject)) continue;
            var fault = SubjectParser.Parse(e.Subject)?.Fault;
            if (!string.IsNullOrWhiteSpace(fault)) return fault.Trim();
        }
        var quoted = SubjectParser.ExtractNotifiedTitle(notice.BodyText);
        return quoted.Length == 0 ? "" : SubjectParser.NotifiedTitleToDisplay(quoted);
    }

    private async Task GenerateTitlesAsync(IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_config.DeepSeekApiKey)) return;
        var pending = _db.GetEmailsPendingTitle();
        if (pending.Count == 0) return;
        var firstIds = _db.GetFirstEmailIdsPerThread();
        // 非首封：AI 提炼标题；首封：英文主题 → AI 翻译成中文，其余中文主题保留原主题。
        // 例外：首封是“工单受理/关闭通知”时它没有标题信息（北京同事代为提单，我这边收到的第一封就是回执），
        // 要按下面 ResolveNoticeTitle 的规则重新定标题，认不出的通知才让 AI 读正文提炼。
        var noticeFirsts = new HashSet<long>();
        var toTitle = new List<EmailMessage>();
        foreach (var e in pending)
        {
            if (!firstIds.Contains(e.Id))
            {
                toTitle.Add(e);   // 非首封：AI 提炼标题
                continue;
            }
            if (SubjectParser.IsAutoNotice(e.Subject)) { toTitle.Add(e); noticeFirsts.Add(e.Id); }
            else if (!string.IsNullOrEmpty(e.Subject) && !SubjectParser.ContainsCjk(e.Subject)) toTitle.Add(e);   // 英文首封：翻译成中文
        }
        if (toTitle.Count == 0) return;

        // 通知类首封先按规则定标题（借用同线程邮件的主题 / 通知正文里引用的标题），拿得到就不用调 AI
        var noticeTitles = new Dictionary<long, string>();
        foreach (var e in toTitle.Where(x => noticeFirsts.Contains(x.Id)))
        {
            var title = ResolveNoticeTitle(_db.LoadEmailsByThread(e.ThreadId), e);
            if (title.Length > 0) noticeTitles[e.Id] = title;
        }

        using var ai = new DeepSeekService(_config);
        int done = 0;
        var tasks = toTitle.Select(async e =>
        {
            ct.ThrowIfCancellationRequested();
            string? title = noticeTitles.TryGetValue(e.Id, out var nt)
                ? nt                                   // 通知类首封：规则定出来的真实标题
                : await ai.SummarizeTitleAsync(e, ct); // 其余（含认不出的通知）：AI 读这封邮件提炼
            if (!string.IsNullOrWhiteSpace(title))
                _db.UpdateAiTitle(e.Id, title.Trim().Trim('"', '「', '」'));
            var d = Interlocked.Increment(ref done);
            progress?.Report($"正在生成标题… {d}/{toTitle.Count}");
        });
        await Task.WhenAll(tasks);
    }

    /// <summary>把“首封只是自动通知、真实标题来自后续回复且是英文”的线索标题翻成中文：
    /// 只处理首封是回执的线程，按主题规则取真实标题；缓存（TitleTranslations）命中时零 AI 调用，
    /// 未命中才调 AI 并写缓存 + 回写首封 AiTitle。无新邮件时也跑一次，保证旧数据里的英文标题被补翻。</summary>
    private async Task TranslateNoticeTitlesAsync(IProgress<string>? progress, CancellationToken ct)
    {
        if (!_config.EnableAiTitle || string.IsNullOrEmpty(_config.DeepSeekApiKey)) return;

        var byThread = _db.LoadEmailsMeta()
            .Where(e => e.ThreadId > 0)
            .GroupBy(e => e.ThreadId)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.DateSent).ThenBy(e => e.Id).ToList());
        if (byThread.Count == 0) return;

        var translations = _db.LoadTitleTranslations();
        var todo = new List<(long FirstId, string Title)>();
        foreach (var (_, list) in byThread)
        {
            var first = list[0];
            if (!SubjectParser.IsAutoNotice(first.Subject)) continue;
            // 与 ResolveNoticeTitle 的主题规则一致：线程里第一封非通知邮件的 Fault 就是真实标题
            string title = "";
            foreach (var e in list)
            {
                if (ReferenceEquals(e, first) || SubjectParser.IsAutoNotice(e.Subject)) continue;
                var fault = SubjectParser.Parse(e.Subject)?.Fault;
                if (!string.IsNullOrWhiteSpace(fault)) { title = fault.Trim(); break; }
            }
            if (title.Length == 0)
            {
                // 线程里只有回执：退回 ResolveNoticeTitle 的正文引用规则（加载路径用的是同一算法，
                // 这样缓存键与界面显示用的标题一致，加载时才能命中）
                var full = _db.LoadEmailsByThread(first.ThreadId);
                var notice = full.FirstOrDefault(x => x.Id == first.Id);
                if (notice != null) title = ResolveNoticeTitle(full, notice);
            }
            if (title.Length == 0) continue;
            if (SubjectParser.ContainsCjk(title))
            {
                // 规则定出来的标题是中文（如回执正文引用了中文标题）→ 替换掉英文 AI 摘要
                if (first.AiTitle != title) _db.UpdateAiTitle(first.Id, title);
                continue;
            }
            if (translations.TryGetValue(title, out var zh))
            {
                if (first.AiTitle != zh) _db.UpdateAiTitle(first.Id, zh);
                continue;
            }
            todo.Add((first.Id, title));
        }
        if (todo.Count == 0) return;

        using var ai = new DeepSeekService(_config);
        int done = 0;
        var tasks = todo.Select(async item =>
        {
            ct.ThrowIfCancellationRequested();
            var zh = await ai.TranslateSubjectAsync(item.Title, ct);
            if (!string.IsNullOrWhiteSpace(zh))
            {
                zh = zh.Trim().Trim('"', '「', '」', '“', '”', '。');
                _db.SaveTitleTranslation(item.Title, zh);
                _db.UpdateAiTitle(item.FirstId, zh);
            }
            var d = Interlocked.Increment(ref done);
            progress?.Report($"正在翻译英文标题… {d}/{todo.Count}");
        });
        await Task.WhenAll(tasks);
    }

    private async Task GenerateStatusesAsync(IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_config.DeepSeekApiKey)) return;
        var threads = _db.LoadThreads();
        if (threads.Count == 0) return;

        // 只总结 有新邮件 的线程（或从未总结过的）：没有新增邮件的线程沿用上次总结，避免对每棵线程重复调用 AI
        var lastSummarized = DateTimeOffset.Now; // 无记录时视为“从现在起”，避免首次启用时重刷已有状态
        if (DateTimeOffset.TryParse(_db.GetSetting("last_status_summary_at"), out var ts))
            lastSummarized = ts;

        var nowForStale = DateTimeOffset.Now;
        var pending = threads
            .Where(t => string.IsNullOrEmpty(t.Status) || t.LastActivity > lastSummarized)
            .Where(t => !t.ShouldShelve(nowForStale))   // 将被自动搁置的陈线索（1 个月无往来）不必再花 AI
            .ToList();
        if (pending.Count == 0) return;

        using var ai = new DeepSeekService(_config);
        int done = 0;
        var tasks = pending.Select(async t =>
        {
            ct.ThrowIfCancellationRequested();
            // 已总结过的线程（本次只是有新邮件）：只提交新增邮件 + 上次总结作为上下文，
            // 避免把同线索中的其他邮件重复提交给 AI
            IReadOnlyList<EmailMessage>? focus = null;
            string? prevSummary = null;
            if (!string.IsNullOrEmpty(t.Status))
            {
                focus = t.Emails.Where(e => e.DateReceived > lastSummarized).ToList();
                prevSummary = t.StatusSummary;
                if (focus.Count == 0) focus = null;
            }
            var r = await ai.SummarizeThreadAsync(t, focus, prevSummary, ct);
            if (r != null)
                _db.UpdateThreadStatus(t.Id, r.Value.Status, r.Value.Summary, "");
            var d = Interlocked.Increment(ref done);
            progress?.Report($"正在总结工单状态… {d}/{pending.Count}");
        });
        await Task.WhenAll(tasks);
        _db.SetSetting("last_status_summary_at", DateTimeOffset.Now.ToString("o"));
    }

    // ================= helpers =================

    private static int IntOr(string s, int def) => int.TryParse(s, out var v) ? v : def;
    private static double DoubleOr(string s, double def) => double.TryParse(s, out var v) ? v : def;
    private static bool BoolOr(string s, bool def) => bool.TryParse(s, out var v) ? v : def;
    private static string StrOr(string s, string def) => string.IsNullOrEmpty(s) ? def : s;

    private static List<string> SplitList(string s) =>
        s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
