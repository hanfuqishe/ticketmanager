using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TicketManager.Models;

namespace TicketManager.Services;

/// <summary>
/// 客户 Logo 获取：
/// 1. 域名来源优先级：AI 根据公司名推断的官网域名（最可靠）→ 客户相关邮箱域名 → 已缓存域名；
///    邮箱域名只说明"客户用过这个邮箱"，客服/通知系统域名（如 Zoho、ManageEngine）不能当客户官网；
/// 2. 依次尝试公司官网图标（/apple-touch-icon.png、/favicon.ico）与图标服务（Clearbit → Google → DuckDuckGo）；
/// 3. 取到图片后本地缩放到列表尺寸并缓存为 PNG，失败结果缓存 7 天，避免反复联网。
///
/// 说明：AI（DeepSeek 等文本模型）不直接生成图片，它只负责推断官网域名；
/// 图片来自公司官网公开的 Logo/favicon，因此无需额外的图片搜索 API Key。
/// </summary>
public sealed class CompanyLogoService : IDisposable
{
    /// <summary>列表里按 24px 显示，缓存 64px 足够且不易模糊。</summary>
    private const int CachePixelSize = 64;
    private static readonly TimeSpan RetryFailedAfter = TimeSpan.FromDays(7);

    /// <summary>缓存结构版本：升级后丢弃旧版本缓存的域名/图片（旧版曾把客服邮箱域名当成客户官网）。</summary>
    private const int StateVersion = 5;

    private readonly string _dataRoot;
    private string LogoDir => Path.Combine(_dataRoot, "company_logos");
    private string StatePath => Path.Combine(LogoDir, "state.json");

    private static readonly Regex DomainRegex =
        new(@"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,24}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>公共邮箱域名：不能作为公司官网域名的证据。</summary>
    private static readonly HashSet<string> FreeMailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "qq.com", "foxmail.com", "163.com", "vip.163.com", "126.com", "yeah.net",
        "outlook.com", "hotmail.com", "live.com", "msn.com", "yahoo.com", "icloud.com", "me.com",
        "sina.com", "sina.cn", "sohu.com", "139.com", "189.cn", "aliyun.com", "263.net", "tom.com", "21cn.com"
    };

    /// <summary>客服/通知系统品牌：客户邮件常由这些系统代发，域名属于服务商而不是客户自己。</summary>
    private static readonly HashSet<string> VendorBrands = new(StringComparer.OrdinalIgnoreCase)
    {
        "zoho", "zohocorp", "zohomail", "zohocloud", "manageengine", "manageengineplus",
        "salesforce", "freshdesk", "zendesk", "servicenow", "jira", "atlassian"
    };

    private readonly HttpClient _http;
    private readonly object _stateLock = new();
    private LogoState? _state;

    public CompanyLogoService(AppConfig config, string? dataRoot = null)
    {
        _dataRoot = string.IsNullOrWhiteSpace(dataRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TicketManager")
            : dataRoot;
        var handler = new HttpClientHandler();
        if (config.UseProxy && config.ProxyForDeepSeek && !string.IsNullOrEmpty(config.ProxyHost))
        {
            // 与 AI 接口共用同一套代理设置（Logo 服务与 AI 接口一样走外网）
            var scheme = config.ProxyType switch
            {
                "Socks4" => "socks4",
                "Socks5" => "socks5",
                _ => "http"
            };
            handler.Proxy = new WebProxy($"{scheme}://{config.ProxyHost}:{config.ProxyPort}");
            handler.UseProxy = true;
        }

        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) TicketManager/1.0");
    }

    /// <summary>同步取已缓存的 Logo 文件路径（不联网）；用于重建树后立即恢复已下载的 Logo。</summary>
    public string? TryGetCached(string companyName)
    {
        var state = LoadState();
        if (!state.Files.TryGetValue(companyName, out var file)) return null;
        var path = Path.Combine(LogoDir, file);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// 确保该客户有 Logo；返回本地 PNG 路径，找不到返回 null。
    /// </summary>
    /// <param name="emailDomains">该客户邮件里出现过的域名（按出现次数排序，调用方已过滤公共邮箱域）。</param>
    /// <param name="ai">用于推断官网域名；未配置 AI 时传 null。</param>
    /// <param name="force">true 时忽略此前的失败缓存，重新尝试。</param>
    public async Task<string?> EnsureLogoAsync(
        string companyName,
        IReadOnlyList<string> emailDomains,
        DeepSeekService? ai,
        bool force,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(companyName)) return null;
        companyName = companyName.Trim();

        var state = LoadState();

        if (!force && state.Files.TryGetValue(companyName, out var cachedFile))
        {
            var cachedPath = Path.Combine(LogoDir, cachedFile);
            if (File.Exists(cachedPath)) return cachedPath;
            state.Files.Remove(companyName);
        }

        if (!force && state.FailedAt.TryGetValue(companyName, out var failedAt) &&
            DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(failedAt) < RetryFailedAfter)
            return null;

        var candidates = new List<string>();

        // allowVendor=false：邮箱域名可能是客服/通知系统代发的，不能当作客户官网域名
        bool AddCandidate(string? domain, bool allowVendor)
        {
            var d = NormalizeDomain(domain);
            if (d == null) return false;
            if (!DomainRegex.IsMatch(d) || FreeMailDomains.Contains(d)) return false;
            if (!allowVendor && IsVendorDomain(d)) return false;
            if (candidates.Contains(d, StringComparer.OrdinalIgnoreCase)) return true;
            candidates.Add(d);
            return true;
        }

        // 1) AI 推断最可靠：公司名才是“客户是谁”的依据。邮箱域名大多是客服/通知系统代发
        //    （例如本公司 support@manageengine.cn 发出的邮件），只有在没有 AI 时才拿来兜底。
        var aiSuggested = false;
        if (ai is { Configured: true })
        {
            try
            {
                var suggested = await ai.SuggestCompanyDomainAsync(companyName, emailDomains, ct);
                aiSuggested = AddCandidate(suggested, allowVendor: true);
            }
            catch (Exception ex)
            {
                App.Log("CompanyLogo.AiDomain", ex);
            }
        }

        // 2) 没有 AI 时才用邮箱域名兜底（已过滤公共邮箱、客服/通知系统域名与本司域名）
        if (!aiSuggested)
            foreach (var d in emailDomains) AddCandidate(d, allowVendor: false);

        // 3) 上次成功过的域名（旧版本可能记录过客服系统域名，这里同样过滤）
        if (state.Domains.TryGetValue(companyName, out var savedDomain)) AddCandidate(savedDomain, allowVendor: false);

        byte[]? image = null;
        foreach (var domain in candidates)
        {
            ct.ThrowIfCancellationRequested();
            image = await TryDownloadAsync(domain, ct);
            if (image != null)
            {
                state.Domains[companyName] = domain;
                break;
            }
        }

        if (image == null)
        {
            state.FailedAt[companyName] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            SaveState(state);
            return null;
        }

        try
        {
            var png = ResizeToPng(image);
            if (png == null) throw new InvalidDataException("图片解码失败");
            Directory.CreateDirectory(LogoDir);
            var fileName = Sha1Hex(state.Domains.GetValueOrDefault(companyName, companyName))[..16] + ".png";
            var path = Path.Combine(LogoDir, fileName);
            await File.WriteAllBytesAsync(path, png, ct);
            state.Files[companyName] = fileName;
            state.FailedAt.Remove(companyName);
            SaveState(state);
            return path;
        }
        catch (Exception ex)
        {
            state.FailedAt[companyName] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            SaveState(state);
            App.Log("CompanyLogo.Save", new Exception($"{companyName} 的 Logo 保存失败：{ex.Message}", ex));
            return null;
        }
    }

    private async Task<byte[]?> TryDownloadAsync(string domain, CancellationToken ct)
    {
        // 有些站点只认 www 前缀（不带 www 直接连不上），两种主机名都试
        var hosts = domain.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? new[] { domain, domain[4..] }
            : new[] { domain, "www." + domain };

        var urls = new List<string>(12);
        foreach (var host in hosts)
        {
            // 官网自己的图标优先（国内可直连）：favicon.ico 最通用；apple-touch-icon 通常更清晰但常 404
            urls.Add($"https://{host}/favicon.ico");
            urls.Add($"https://{host}/apple-touch-icon.png");
            urls.Add($"https://{host}/favicon.png");
        }
        // 第三方聚合服务兜底（部分网络不可达，放最后）
        urls.Add($"https://logo.clearbit.com/{domain}?size=128&format=png");
        urls.Add($"https://www.google.com/s2/favicons?domain={domain}&sz=128");
        urls.Add($"https://icons.duckduckgo.com/ip3/{domain}.ico");

        foreach (var url in urls)
        {
            ct.ThrowIfCancellationRequested();
            // 单个源最多等 10 秒：部分企业站点响应很慢（首包 6-9s），太短会误判失败
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                if (!resp.IsSuccessStatusCode) continue;
                var bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
                if (bytes.Length >= 300 && LooksLikeImage(bytes)) return bytes;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 单个源失败（DNS/超时/证书/404）直接换下一个
            }
        }

        return null;
    }

    /// <summary>把任意尺寸的 Logo 缩放到缓存尺寸并编码为 PNG（保持宽高比，过大缩小、过小适度放大）。</summary>
    private static byte[]? ResizeToPng(byte[] data)
    {
        using var input = new MemoryStream(data);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];

        var maxSide = Math.Max(frame.PixelWidth, frame.PixelHeight);
        if (maxSide <= 0) return null;
        var scale = (double)CachePixelSize / maxSide;
        scale = Math.Clamp(scale, 0.05, 4.0); // 允许 4 倍以内放大（16px favicon → 64px），避免过糊

        var bitmap = Math.Abs(scale - 1.0) < 0.01
            ? (BitmapSource)frame
            : new TransformedBitmap(frame, new ScaleTransform(scale, scale));

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static bool LooksLikeImage(byte[] b)
    {
        if (b.Length < 8) return false;
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true; // PNG
        if (b[0] == 0xFF && b[1] == 0xD8) return true;                                // JPEG
        if (b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46) return true;                // GIF
        if (b[0] == 0x42 && b[1] == 0x4D) return true;                                // BMP
        if (b[0] == 0x00 && b[1] == 0x00 && (b[2] == 0x01 || b[2] == 0x02)) return true; // ICO
        if (b.Length > 12 && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return true; // WEBP
        return false;
    }

    private static string? NormalizeDomain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var d = raw.Trim().Trim('"', '\'', '“', '”').ToLowerInvariant();
        d = d.Replace("https://", "").Replace("http://", "");
        var slash = d.IndexOf('/');
        if (slash >= 0) d = d[..slash];
        if (d.StartsWith("www.")) d = d[4..];
        return d;
    }

    private static bool IsVendorDomain(string domain)
    {
        var labels = domain.Split('.', StringSplitOptions.RemoveEmptyEntries);
        // 末段是 TLD；逐个标签检查品牌名，可覆盖 manageengine.cn、zohocorp.com.cn、zoho.eu 等变体
        for (var i = 0; i < labels.Length - 1; i++)
            if (VendorBrands.Contains(labels[i])) return true;
        return false;
    }

    private static string Sha1Hex(string text)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private LogoState LoadState()
    {
        lock (_stateLock)
        {
            if (_state != null) return _state;
            try
            {
                if (File.Exists(StatePath))
                    _state = JsonSerializer.Deserialize<LogoState>(File.ReadAllText(StatePath)) ?? new LogoState();
                else
                    _state = new LogoState();

                _state.Files = new Dictionary<string, string>(_state.Files, StringComparer.OrdinalIgnoreCase);
                _state.Domains = new Dictionary<string, string>(_state.Domains, StringComparer.OrdinalIgnoreCase);
                _state.FailedAt = new Dictionary<string, long>(_state.FailedAt, StringComparer.OrdinalIgnoreCase);

                if (_state.Version < StateVersion)
                {
                    // 旧版把客服/通知系统的邮箱域名当成了客户官网（例如 Zoho/ManageEngine 的客服邮箱），
                    // 缓存下来的图标是错的；升级后清空缓存，让下一次刷新按公司名重新推断。
                    _state.Files.Clear();
                    _state.Domains.Clear();
                    _state.FailedAt.Clear();
                    _state.Version = StateVersion;
                    SaveState(_state);
                }
            }
            catch (Exception ex)
            {
                App.Log("CompanyLogo.State", ex);
                _state = new LogoState();
            }

            return _state;
        }
    }

    private void SaveState(LogoState state)
    {
        lock (_stateLock)
        {
            try
            {
                Directory.CreateDirectory(LogoDir);
                var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
                var tmp = StatePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, StatePath, overwrite: true);
            }
            catch (Exception ex)
            {
                App.Log("CompanyLogo.State", ex);
            }
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed class LogoState
    {
        public int Version { get; set; }
        public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Domains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> FailedAt { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
