using System.Text.RegularExpressions;

namespace TicketManager.Services;

/// <summary>解析结果。</summary>
public record ParsedSubject(string TicketNumber, string Product, string Enterprise, string Fault);

/// <summary>
/// 解析工单主题：
/// - 工单号：[###工单号###] 或 [## 工单号 ##]（也支持【】包裹）
/// - 产品/企业：[产品][企业] 或 【产品】【企业】，可混用，顺序不定
/// - 自动剥离 Re:/回复:/Fwd:/转发: 前缀
/// - 若产品与企业一个英文一个中文，则英文=产品，中文=企业；同为一种语言则按出现顺序（首个=产品）
/// - 方括号里超过 3 个单词的内容（如 "[ EC Feature Request – ... ]"）是标题/故障描述，不是产品名，
///   从中整词拆解产品简称（EC/OPM…）→ 产品，其余 → 故障描述
/// </summary>
public static class SubjectParser
{
    private static readonly Regex PrefixRegex = new(
        @"^\s*(?:re|fwd|fw|回复|转发|答复|自动回复)\s*[:：]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TicketRegex = new(
        @"^[\[【]#+\s*(?<ticket>[^\]】#]+?)\s*#+[\]】]\s*",
        RegexOptions.Compiled);

    /// <summary>单个标签：[x] 或 【x】。</summary>
    private static readonly Regex TagRegex = new(
        @"^(?:\[(?<sq>[^\]]*)\]|【(?<cq>[^】]*)】)\s*",
        RegexOptions.Compiled);

    /// <summary>内置产品简称 → 全称（不区分大小写）。新增/修改产品简称请在「设置 → 产品简称」中配置，无需改代码。</summary>
    private static readonly Dictionary<string, string> DefaultAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ec"] = "Endpoint Central",
        ["opm"] = "OPManager"
    };

    /// <summary>当前生效的简称表 = 内置 + 用户自定义。不可变引用，由 <see cref="SetAliases"/> 整体替换，避免并发读写竞争。</summary>
    private static volatile Dictionary<string, string> _aliases = DefaultAliases;

    /// <summary>注入用户自定义 产品简称→全称 映射（追加/覆盖内置表）。在配置加载/保存后调用。</summary>
    public static void SetAliases(IEnumerable<KeyValuePair<string, string>>? extra)
    {
        if (extra == null) { _aliases = DefaultAliases; return; }
        var merged = new Dictionary<string, string>(DefaultAliases, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in extra)
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                merged[kv.Key.Trim()] = kv.Value.Trim();
        _aliases = merged;
    }

    /// <summary>当前生效的简称表（只读视图，供诊断/展示）。</summary>
    public static IReadOnlyDictionary<string, string> CurrentAliases => _aliases;

    public static ParsedSubject? Parse(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return null;
        var s = subject.Trim();
        while (true)
        {
            var m = PrefixRegex.Match(s);
            if (!m.Success) break;
            s = s[m.Length..].Trim();
        }

        // 1. 工单号（可选）
        var ticket = "";
        var tm = TicketRegex.Match(s);
        if (tm.Success)
        {
            ticket = tm.Groups["ticket"].Value.Trim();
            s = s[tm.Length..].Trim();
        }

        // 2. 最多两个 产品/企业 标签（顺序不定，跳过空标签）；
        //    超过 3 个单词的标签（如 "[ EC Feature Request – ... ]"）是标题/故障描述，不作为产品/企业。
        var tags = new List<string>();
        var titles = new List<string>();
        while (tags.Count < 2)
        {
            var g = TagRegex.Match(s);
            if (!g.Success) break;
            var tag = g.Groups["sq"].Success ? g.Groups["sq"].Value.Trim() : g.Groups["cq"].Value.Trim();
            s = s[g.Length..].Trim();
            if (tag.Length == 0) continue;
            if (WordCount(tag) > 3) { titles.Add(tag); continue; }
            tags.Add(tag);
        }

        var (product, enterprise) = AssignTags(tags);

        // 3. 长标题不是产品名：从中整词拆解 产品简称（EC/OPM…）→ 产品，其余 → 故障描述
        var fault = s.Trim();
        if (titles.Count > 0)
        {
            var parts = new List<string>();
            foreach (var t in titles)
            {
                var (p, rest) = ExtractProductFromTitle(t);
                if (p.Length > 0 && product.Length == 0) product = p;
                parts.Add(rest);
            }
            var combined = string.Join(" ", parts).Trim();
            if (combined.Length > 0) fault = combined;
        }

        if (ticket.Length == 0 && tags.Count == 0 && titles.Count == 0) return null;
        return new ParsedSubject(ticket, NormalizeProduct(product), enterprise, fault);
    }

    /// <summary>统计标签中的“单词”数（纯标点符号不计）。</summary>
    private static int WordCount(string s)
    {
        var count = 0;
        foreach (var w in s.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!w.All(char.IsPunctuation)) count++;
        return count;
    }

    /// <summary>长标题中整词拆解产品简称（EC/OPM 等）：返回 (产品全称, 去掉简称后的标题)。</summary>
    private static (string Product, string Remainder) ExtractProductFromTitle(string title)
    {
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < words.Length; i++)
        {
            var key = words[i].Trim().TrimEnd('：', ':', '，', ',', '(', ')', '（', '）');
            if (_aliases.TryGetValue(key, out var full))
            {
                var rest = string.Join(" ", words.Where((_, j) => j != i)).Trim();
                return (full, rest);
            }
        }
        return ("", title);
    }

    /// <summary>产品简称规范化：EC→Endpoint Central，OPM→OPManager 等（含设置里自定义的简称）。</summary>
    public static string NormalizeProduct(string product)
    {
        if (string.IsNullOrEmpty(product)) return product;
        return _aliases.TryGetValue(product.Trim(), out var full) ? full : product;
    }

    /// <summary>把标签分给 产品/企业：一英一中时英文=产品、中文=企业；同语言按出现顺序。</summary>
    private static (string Product, string Enterprise) AssignTags(List<string> tags)
    {
        if (tags.Count == 0) return ("", "");
        if (tags.Count == 1)
            return ContainsCjk(tags[0]) ? ("", tags[0]) : (tags[0], "");

        var a = tags[0];
        var b = tags[1];
        bool aCjk = ContainsCjk(a), bCjk = ContainsCjk(b);
        if (aCjk != bCjk)
            return aCjk ? (b, a) : (a, b); // 一英一中：英文=产品，中文=企业
        return (a, b);                      // 同语言：首个=产品，次个=企业
    }

    public static bool ContainsCjk(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (var ch in s)
            if (ch >= 0x4E00 && ch <= 0x9FFF) return true;
        return false;
    }

    // ===== 自动通知（受理/关闭/满意度…）=====
    // 这类邮件是系统回执，不含真实故障现象，**不是线索标题**。
    // 典型场景：北京同事代为提单，我这边收到的首封就是「我们已收到您的工单，将很快为您处理」，
    // 直接拿它做标题就看不出这单到底在问什么。

    private static readonly Regex[] NoticeRegexes =
    {
        new(@"^(我们|我方)?(已经|已)?(收到|受理)(您|你)的?(工单|问题|请求|报障|邮件|来信)", RegexOptions.Compiled),
        new(@"^(我们|我方)?(已经|已)为您(登记|创建|建立|提交)了?(工单|请求)", RegexOptions.Compiled),
        new(@"^(您|你)的?工单(已经|已|被)?(创建|建立|受理|关闭|解决|完成|开启)", RegexOptions.Compiled),
        new(@"^(your\s+)?(ticket|request|case)\s+(has\s+been|was|is)\s+(created|received|logged|opened|closed|resolved|updated)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(we\s+have\s+received\s+your|thank\s+you\s+for\s+contacting|this\s+is\s+an?\s+automated)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // 文件/日志上传回执：「Your file has been uploaded successfully」「File uploaded by customer」
        new(@"^(your\s+|the\s+)?(file|files|log|logs|attachment|attachments|screenshot|screenshots|document|documents|image|images)\s+(has|have|was|were|is|are)?\s*(been\s+)?(uploaded|attached|submitted|added|received|sent)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(new\s+)?(file|files|log|logs|attachment|attachments)\s+(uploaded|added|received)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^(upload\s+(complete|completed|successful|succeeded|done))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // 中文回执：「日志已上传」「您上传的文件已收到」「客户已上传日志文件」
        // 整句锚定，避免把「日志上传失败，提示权限不足」这类真实标题误判成回执
        new(@"^(日志|附件|文件|资料|截图|图片|数据|日志文件)\s*(已|已经)\s*(上传|提交|发送|添加|收到)(完成|成功|完毕)?\s*[。.!！]?\s*$",
            RegexOptions.Compiled),
        new(@"^(日志|附件|文件|资料|截图|图片|数据|日志文件)\s*(上传|提交|发送|添加)\s*(完成|成功|完毕)\s*[。.!！]?\s*$",
            RegexOptions.Compiled),
        new(@"^(您|你|客户)?\s*的?\s*(日志|附件|文件|资料|截图|图片|数据|日志文件)\s*(已|已经|成功)\s*(上传|提交|发送|收到)(完成|成功)?\s*[。.!！]?\s*$",
            RegexOptions.Compiled),
        new(@"^(您|你|客户)\s*(已|已经)?\s*(上传|提交|发送)(了)?\s*(日志|附件|文件|资料|截图|图片|数据)(文件)?\s*[。.!！]?\s*$",
            RegexOptions.Compiled),
    };

    /// <summary>是否“工单受理/关闭”类自动通知的主题（回执）。它不是线索标题。</summary>
    public static bool IsAutoNotice(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return false;
        // Parse 已剥掉 回复前缀 / 工单号 / [产品][企业] 标签；不可剥（返回 null）就用原主题
        var s = (Parse(subject)?.Fault ?? subject).Trim().TrimStart('，', ',', '。', '.', '、', '；', ';', '：', ':', ' ');
        if (s.Length == 0) return false;
        foreach (var r in NoticeRegexes)
            if (r.IsMatch(s)) return true;
        return false;
    }

    private static readonly Regex[] NotifiedTitleRegexes =
    {
        // 卓豪 CN：「我们已经为您登记了工单：“…”， ID为[307425]。」
        new(@"为您(登记|创建|建立)了?工单[：:]\s*[“""「]?(?<title>.+?)[”""」]?\s*[,，]\s*ID\s*为", RegexOptions.Compiled),
        new(@"(登记|创建|建立)了?工单[：:]\s*[“""「](?<title>.+?)[”""」]", RegexOptions.Compiled),
        // 英文：「Your request titled “Software Application Request for workbuddy” has been successfully registered」
        new(@"(ticket|request|case|issue)\s+titled\s*[“""「]?(?<title>.+?)[”""」]?(?:\s+(?:has|was|is)\b|[\r\n.,])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // 其它厂商常见写法：工单主题：xxx / Ticket Subject: xxx
        new(@"(工单主题|工单标题|ticket\s+(subject|title))\s*[：:]\s*(?<title>.+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };

    /// <summary>从“工单受理通知”正文里抠出它引用的工单标题（拿不到返回空串）。例：
    /// 「我们已经为您登记了工单：“[旺旺集团][新功能]如何全选“所有办公室””， ID为[307425]。」→ <c>[旺旺集团][新功能]如何全选“所有办公室”</c>。</summary>
    public static string ExtractNotifiedTitle(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        foreach (var r in NotifiedTitleRegexes)
        {
            var m = r.Match(body);
            if (!m.Success) continue;
            var t = m.Groups["title"].Value.Trim().Trim('“', '”', '"', '「', '」', '《', '》', ' ');
            if (t.Length > 0) return t;
        }
        return "";
    }

    /// <summary>通知类邮件引用的工单标题 → 展示用标题：剥掉 [产品][企业]/工单号 等标签，剥不出东西就用原文。</summary>
    public static string NotifiedTitleToDisplay(string quoted)
    {
        if (string.IsNullOrWhiteSpace(quoted)) return "";
        var fault = Parse(quoted)?.Fault;
        return string.IsNullOrWhiteSpace(fault) ? quoted.Trim() : fault.Trim();
    }
}
