using System.Globalization;
using System.IO;
using Dapper;
using Microsoft.Data.Sqlite;
using TicketManager.Models;

namespace TicketManager.Services;

/// <summary>SQLite 数据层（配置、邮件、线程）。数据库存放在 %AppData%\TicketManager\。</summary>
public class DatabaseService : IDisposable
{
    private readonly string _connectionString;

    public DatabaseService(string? dbPath = null)
    {
        if (string.IsNullOrEmpty(dbPath))
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "TicketManager");
            Directory.CreateDirectory(dir);
            dbPath = Path.Combine(dir, "ticketmanager.db");
        }
        DbPath = dbPath;
        // Pooling=True：复用底层连接，避免频繁 Open/Close 的开销（Microsoft.Data.Sqlite 默认开启，此处显式声明）
        _connectionString = $"Data Source={DbPath};Pooling=True";
    }

    public string DbPath { get; }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        // 每连接轻量 PRAGMA：WAL 下 NORMAL 同步足够安全且快（避免每写必 fsync）；
        // busy_timeout 防止后台同步写与界面读并发时的 SQLITE_BUSY；temp_store=MEMORY 加快临时表/排序
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY;";
        cmd.ExecuteNonQuery();
        return conn;
    }

    public void Initialize()
    {
        using var conn = Open();
        conn.Execute("""
            CREATE TABLE IF NOT EXISTS Settings (
                "Key" TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Emails (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Folder TEXT NOT NULL DEFAULT 'INBOX',
                Uid INTEGER NOT NULL DEFAULT 0,
                MessageId TEXT NOT NULL DEFAULT '',
                InReplyTo TEXT NOT NULL DEFAULT '',
                "References" TEXT NOT NULL DEFAULT '',
                ZohoMessageId TEXT NOT NULL DEFAULT '',
                ZohoThreadId INTEGER NOT NULL DEFAULT 0,
                FromAddress TEXT NOT NULL DEFAULT '',
                FromName TEXT NOT NULL DEFAULT '',
                ToAddresses TEXT NOT NULL DEFAULT '',
                CcAddresses TEXT NOT NULL DEFAULT '',
                Subject TEXT NOT NULL DEFAULT '',
                AiTitle TEXT NOT NULL DEFAULT '',
                DateSent TEXT NOT NULL DEFAULT '',
                DateReceived TEXT NOT NULL DEFAULT '',
                BodyText TEXT NOT NULL DEFAULT '',
                ContentHash TEXT NOT NULL DEFAULT '',
                Translation TEXT NOT NULL DEFAULT '',
                ThreadId INTEGER NOT NULL DEFAULT 0,
                TicketNumber TEXT NOT NULL DEFAULT '',
                Product TEXT NOT NULL DEFAULT '',
                Enterprise TEXT NOT NULL DEFAULT '',
                FaultDescription TEXT NOT NULL DEFAULT '',
                IsNew INTEGER NOT NULL DEFAULT 0,
                Starred INTEGER NOT NULL DEFAULT 0,
                Ignored INTEGER NOT NULL DEFAULT 0,
                MetaAnalyzed INTEGER NOT NULL DEFAULT 0,
                Attachments TEXT NOT NULL DEFAULT '',
                ZohoFolderId INTEGER NOT NULL DEFAULT 0,
                InlineImages TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS IX_Emails_MessageId ON Emails(MessageId);
            CREATE INDEX IF NOT EXISTS IX_Emails_ThreadId ON Emails(ThreadId);
            -- 同步去重 / 已关注线索延续判断 的高频等值查询
            CREATE INDEX IF NOT EXISTS IX_Emails_Folder_Uid ON Emails(Folder, Uid);
            CREATE INDEX IF NOT EXISTS IX_Emails_Folder_ZohoMessageId ON Emails(Folder, ZohoMessageId);
            -- 无 MessageId/Uid 时的内容哈希兜底去重（避免整表扫描）
            CREATE INDEX IF NOT EXISTS IX_Emails_ContentHash ON Emails(Folder, ContentHash, DateSent);
            CREATE INDEX IF NOT EXISTS IX_Emails_ZohoThreadId ON Emails(ZohoThreadId);
            -- 每个线程首封查询（ORDER BY DateSent）与线索内邮件按时间排序
            CREATE INDEX IF NOT EXISTS IX_Emails_ThreadId_DateSent ON Emails(ThreadId, DateSent);
            -- 部分索引：IsNew 只有 0/1，全列索引选择性差，仅索引值为 1 的行
            CREATE INDEX IF NOT EXISTS IX_Emails_IsNew ON Emails(IsNew) WHERE IsNew = 1;

            CREATE TABLE IF NOT EXISTS Threads (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TicketNumber TEXT NOT NULL DEFAULT '',
                Product TEXT NOT NULL DEFAULT '',
                Enterprise TEXT NOT NULL DEFAULT '',
                Status TEXT NOT NULL DEFAULT '',
                StatusSummary TEXT NOT NULL DEFAULT '',
                StatusReason TEXT NOT NULL DEFAULT '',
                FirstActivity TEXT NOT NULL DEFAULT '',
                LastActivity TEXT NOT NULL DEFAULT ''
            );

            -- 英文工单标题 → 中文译名的缓存：同一标题只调一次 AI，加载/同步时直接命中
            CREATE TABLE IF NOT EXISTS TitleTranslations (
                Source TEXT PRIMARY KEY,
                Target TEXT NOT NULL
            );
            """);

        // ---- 迁移：给旧库补 Zoho REST / 翻译 列（CREATE TABLE IF NOT EXISTS 不会改已存在的表）----
        var emailCols = new HashSet<string>(conn.Query<string>(
            "SELECT name FROM pragma_table_info('Emails')"));
        if (!emailCols.Contains("ZohoMessageId"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN ZohoMessageId TEXT NOT NULL DEFAULT ''");
        if (!emailCols.Contains("ZohoThreadId"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN ZohoThreadId INTEGER NOT NULL DEFAULT 0");
        if (!emailCols.Contains("Translation"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN Translation TEXT NOT NULL DEFAULT ''");
        if (!emailCols.Contains("IsNew"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN IsNew INTEGER NOT NULL DEFAULT 0");
        if (!emailCols.Contains("MetaAnalyzed"))
        {
            conn.Execute("ALTER TABLE Emails ADD COLUMN MetaAnalyzed INTEGER NOT NULL DEFAULT 0");
            // 老库历史邮件一律视为“已尝试过 AI 元数据分析”：避免历史积压的缺字段邮件
            // （多为 AI 分析不出的厂商客服邮件）在之后每次同步都被重新交给 AI
            conn.Execute("UPDATE Emails SET MetaAnalyzed = 1 WHERE MetaAnalyzed = 0");
        }

        if (!emailCols.Contains("Starred"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN Starred INTEGER NOT NULL DEFAULT 0");
        if (!emailCols.Contains("Ignored"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN Ignored INTEGER NOT NULL DEFAULT 0");
        if (!emailCols.Contains("Attachments"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN Attachments TEXT NOT NULL DEFAULT ''");
        if (!emailCols.Contains("ZohoFolderId"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN ZohoFolderId INTEGER NOT NULL DEFAULT 0");
        if (!emailCols.Contains("InlineImages"))
            conn.Execute("ALTER TABLE Emails ADD COLUMN InlineImages TEXT NOT NULL DEFAULT ''");
        var threadCols = new HashSet<string>(conn.Query<string>(
            "SELECT name FROM pragma_table_info('Threads')"));
        if (!threadCols.Contains("StatusReason"))
            conn.Execute("ALTER TABLE Threads ADD COLUMN StatusReason TEXT NOT NULL DEFAULT ''");

        // WAL 模式：后台同步写 + 界面读 并发时不互相阻塞（journal_mode 是持久化的数据库属性，仅首次设置生效）
        conn.Execute("PRAGMA journal_mode = WAL;");
    }

    // ================= Settings =================

    public string GetSetting(string key)
    {
        using var conn = Open();
        return conn.ExecuteScalar<string>("SELECT Value FROM Settings WHERE \"Key\" = @key", new { key }) ?? "";
    }

    public void SetSetting(string key, string value)
    {
        using var conn = Open();
        conn.Execute("""
            INSERT INTO Settings ("Key", Value) VALUES (@key, @value)
            ON CONFLICT("Key") DO UPDATE SET Value = @value
            """, new { key, value });
    }

    /// <summary>一次连接 + 一个事务内写入多条设置（保存配置时避免几十次 Open/Commit 往返）。</summary>
    public void SetSettings(params (string Key, string Value)[] items)
    {
        if (items.Length == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        const string sql = """
            INSERT INTO Settings ("Key", Value) VALUES (@key, @value)
            ON CONFLICT("Key") DO UPDATE SET Value = @value
            """;
        foreach (var (key, value) in items)
            conn.Execute(sql, new { key, value = value ?? "" }, tx);
        tx.Commit();
    }

    public uint GetLastUid(string folder)
        => uint.TryParse(GetSetting($"lastuid:{folder}"), out var uid) ? uid : 0u;

    public void SetLastUid(string folder, uint uid)
        => SetSetting($"lastuid:{folder}", uid.ToString());

    /// <summary>重置所有同步游标，使下次同步按首次同步（最近 FirstSyncDays 天）重新拉取时间窗口内的邮件。</summary>
    public void ResetSyncCursors()
    {
        using var conn = Open();
        conn.Execute("DELETE FROM Settings WHERE \"Key\" LIKE 'lastuid:%' OR \"Key\" LIKE 'lastzoho:%'");
    }

    /// <summary>Zoho REST 游标：某文件夹已同步到的最新 receivedTime(ms)。</summary>
    public long GetZohoCursor(string folder)
        => long.TryParse(GetSetting($"lastzoho:{folder}"), out var v) ? v : 0;
    public void SetZohoCursor(string folder, long receivedMs)
        => SetSetting($"lastzoho:{folder}", receivedMs.ToString());

    /// <summary>判断某文件夹下某 Zoho messageId 的邮件是否已在本地。</summary>
    public bool EmailExistsByZohoId(string folder, string zohoId)
    {
        if (string.IsNullOrEmpty(zohoId)) return false;
        using var conn = Open();
        return conn.ExecuteScalar<long?>(
            "SELECT Id FROM Emails WHERE Folder = @folder AND ZohoMessageId = @zohoId LIMIT 1",
            new { folder, zohoId }) != null;
    }

    /// <summary>判断某文件夹下某 UID 的邮件是否已在本地（按 Folder+Uid），用于同步时跳过已下载的邮件。</summary>
    public bool EmailExistsByUid(string folder, uint uid)
    {
        using var conn = Open();
        return conn.ExecuteScalar<long?>(
            "SELECT Id FROM Emails WHERE Folder = @folder AND Uid = @uid LIMIT 1",
            new { folder, uid }) != null;
    }

    /// <summary>本地是否已有该 Zoho 线程的邮件（用于拉取前判断：已关注线索的延续/回复，即使发件人不在关注列表也应拉取）。</summary>
    public bool EmailExistsByZohoThreadId(long threadId)
    {
        if (threadId <= 0) return false;
        using var conn = Open();
        return conn.ExecuteScalar<long?>(
            "SELECT Id FROM Emails WHERE ZohoThreadId = @tid LIMIT 1",
            new { tid = threadId }) != null;
    }

    /// <summary>是否已有“同主题 + 同正文”的邮件（不分文件夹）：归档夹里的副本可能换了 MessageId 但正文/主题一样，
    /// 用它阻止同一条回复因被归档而重复入库。要求主题也相同，避免把内容雷同的通知类邮件（如“我们已收到您的工单”）误合。</summary>
    public bool EmailExistsByContent(string contentHash, string subject)
    {
        if (string.IsNullOrEmpty(contentHash)) return false;
        using var conn = Open();
        return conn.ExecuteScalar<long?>(
            "SELECT Id FROM Emails WHERE ContentHash = @h AND Subject = @s LIMIT 1",
            new { h = contentHash, s = subject ?? "" }) != null;
    }

    // ================= Emails =================

    /// <summary>按 MessageId（其次 Folder+Uid）去重后插入或更新，返回记录 Id。</summary>
    public long UpsertEmail(EmailMessage e)
    {
        using var conn = Open();
        long? existing = null;
        if (!string.IsNullOrEmpty(e.MessageId))
            existing = conn.ExecuteScalar<long?>(
                "SELECT Id FROM Emails WHERE MessageId = @mid LIMIT 1", new { mid = e.MessageId });
        if (existing == null && e.Uid > 0)
            existing = conn.ExecuteScalar<long?>(
                "SELECT Id FROM Emails WHERE Folder = @Folder AND Uid = @Uid LIMIT 1", new { e.Folder, e.Uid });
        if (existing == null && !string.IsNullOrEmpty(e.ZohoMessageId))
            existing = conn.ExecuteScalar<long?>(
                "SELECT Id FROM Emails WHERE Folder = @Folder AND ZohoMessageId = @zid LIMIT 1",
                new { e.Folder, zid = e.ZohoMessageId });
        // 同一封邮件在 Zoho 中可能出现两个不同 ZohoMessageId（同步伪影）：MessageId/Uid 为空、ZohoMessageId 又不一致时，
        // 用 (Folder, ContentHash, DateSent) 兜底去重（ContentHash=正文哈希，DateSent 精确到毫秒，基本不会误合并）
        if (existing == null && !string.IsNullOrEmpty(e.ContentHash))
            existing = conn.ExecuteScalar<long?>(
                "SELECT Id FROM Emails WHERE Folder = @Folder AND ContentHash = @hash AND DateSent = @ds LIMIT 1",
                new { e.Folder, hash = e.ContentHash, ds = e.DateSent.ToString("o") });

        var p = new
        {
            id = existing ?? 0L,
            e.Folder, e.Uid, e.MessageId, e.InReplyTo, e.References, e.ZohoMessageId, e.ZohoThreadId,
            e.FromAddress, e.FromName, e.ToAddresses, e.CcAddresses,
            e.Subject, e.AiTitle,
            DateSent = e.DateSent.ToString("o"),
            DateReceived = e.DateReceived.ToString("o"),
            e.BodyText, e.ContentHash, e.TicketNumber, e.Product, e.Enterprise, e.FaultDescription,
            e.ZohoFolderId,
            Attachments = System.Text.Json.JsonSerializer.Serialize(e.Attachments),
            InlineImages = System.Text.Json.JsonSerializer.Serialize(e.InlineImages)
        };

        if (existing != null)
        {
            conn.Execute("""
                UPDATE Emails SET Folder=@Folder, Uid=@Uid, MessageId=@MessageId, InReplyTo=@InReplyTo,
                    "References"=@References, ZohoMessageId=@ZohoMessageId,
                    ZohoThreadId = CASE WHEN @ZohoThreadId > 0 THEN @ZohoThreadId ELSE ZohoThreadId END,
                    FromAddress=@FromAddress, FromName=@FromName,
                    ToAddresses=@ToAddresses, CcAddresses=@CcAddresses, Subject=@Subject, AiTitle=@AiTitle,
                    DateSent=@DateSent, DateReceived=@DateReceived, BodyText=@BodyText, ContentHash=@ContentHash,
                    TicketNumber=@TicketNumber, Product=@Product, Enterprise=@Enterprise,
                    FaultDescription=@FaultDescription, ZohoFolderId=@ZohoFolderId, Attachments=@Attachments,
                    InlineImages=@InlineImages
                WHERE Id=@id
                """, p);
            e.Id = existing.Value;
            return e.Id;
        }

        e.Id = conn.ExecuteScalar<long>("""
            INSERT INTO Emails (Folder, Uid, MessageId, InReplyTo, "References", ZohoMessageId, ZohoThreadId,
                FromAddress, FromName, ToAddresses, CcAddresses, Subject, AiTitle, DateSent, DateReceived,
                BodyText, ContentHash, TicketNumber, Product, Enterprise, FaultDescription, IsNew,
                ZohoFolderId, Attachments, InlineImages)
            VALUES (@Folder, @Uid, @MessageId, @InReplyTo, @References, @ZohoMessageId, @ZohoThreadId,
                @FromAddress, @FromName, @ToAddresses, @CcAddresses, @Subject, @AiTitle, @DateSent, @DateReceived,
                @BodyText, @ContentHash, @TicketNumber, @Product, @Enterprise, @FaultDescription, 1,
                @ZohoFolderId, @Attachments, @InlineImages);
            SELECT last_insert_rowid();
            """, p);
        return e.Id;
    }

    public List<EmailMessage> LoadAllEmails()
    {
        using var conn = Open();
        var rows = conn.Query("SELECT * FROM Emails").ToList();
        return rows.Select(MapEmail).ToList();
    }

    /// <summary>按 Id 取单封邮件（含正文）。附件/内嵌图片按需下载时用，避免为找一封邮件拉取整张表。</summary>
    public EmailMessage? GetEmailById(long id)
    {
        using var conn = Open();
        var row = conn.QueryFirstOrDefault("SELECT * FROM Emails WHERE Id = @id", new { id });
        return row == null ? null : MapEmail(row);
    }

    /// <summary>只加载元数据列（不含 BodyText/Translation/AiTitle/ContentHash 等大字段）。
    /// 用于 重解析主题/AI 元数据分析/域名映射 等只需 主题·地址·工单 的批处理，避免全表拉取正文。</summary>
    public List<EmailMessage> LoadEmailsMeta()
    {
        using var conn = Open();
        var rows = conn.Query("""
            SELECT Id, Folder, Uid, MessageId, InReplyTo, "References", ZohoMessageId, ZohoThreadId,
                   FromAddress, FromName, ToAddresses, CcAddresses, Subject, AiTitle,
                   DateSent, DateReceived, ThreadId, TicketNumber, Product, Enterprise, FaultDescription,
                   IsNew, Starred, Ignored, Attachments, ZohoFolderId, InlineImages
            FROM Emails
            """).ToList();
        return rows.Select(MapEmailLight).ToList();
    }

    /// <summary>只加载“缺 产品/客户 且 尚未尝试过 AI 元数据分析”的邮件（MetaAnalyzed=0）。
    /// 避免每次同步都把历史积压的缺字段邮件（多为分析不出的厂商客服邮件）反复交给 AI。</summary>
    public List<EmailMessage> LoadEmailsMissingMeta()
    {
        using var conn = Open();
        var rows = conn.Query("""
            SELECT Id, Folder, Uid, MessageId, InReplyTo, "References", ZohoMessageId, ZohoThreadId,
                   FromAddress, FromName, ToAddresses, CcAddresses, Subject, AiTitle,
                   DateSent, DateReceived, ThreadId, TicketNumber, Product, Enterprise, FaultDescription,
                   IsNew, Starred, Ignored, Attachments, ZohoFolderId, InlineImages
            FROM Emails
            WHERE (Product = '' OR Enterprise = '') AND MetaAnalyzed = 0 AND Ignored = 0
            """).ToList();
        return rows.Select(MapEmailLight).ToList();
    }

    /// <summary>标记某封邮件“已尝试过 AI 元数据分析”（无论成功与否），下次同步不再重复分析。</summary>
    public void MarkEmailMetaAnalyzed(long id)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET MetaAnalyzed = 1 WHERE Id = @id", new { id });
    }

    /// <summary>批量标记“已尝试过 AI 元数据分析”。</summary>
    public void MarkEmailsMetaAnalyzed(IEnumerable<long> ids)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return;
        using var conn = Open();
        foreach (var chunk in idList.Chunk(500))
            conn.Execute("UPDATE Emails SET MetaAnalyzed = 1 WHERE Id IN @ids", new { ids = chunk });
    }

    public List<EmailMessage> GetEmailsPendingTitle()
    {
        using var conn = Open();
        var rows = conn.Query("SELECT * FROM Emails WHERE AiTitle = '' AND Ignored = 0 ORDER BY DateReceived").ToList();
        return rows.Select(MapEmail).ToList();
    }

    public void UpdateAiTitle(long id, string title)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET AiTitle = @title WHERE Id = @id", new { id, title });
    }

    /// <summary>读取某封邮件的 AI 翻译缓存（未翻译过返回空串）。</summary>
    public string GetEmailTranslation(long id)
    {
        using var conn = Open();
        return conn.ExecuteScalar<string>("SELECT Translation FROM Emails WHERE Id = @id", new { id }) ?? "";
    }

    /// <summary>保存某封邮件的 AI 翻译结果（持久化缓存，下次加载直接读库）。</summary>
    public void SetEmailTranslation(long id, string text)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET Translation = @text WHERE Id = @id", new { id, text });
    }

    /// <summary>读取所有「英文标题 → 中文译名」缓存（加载线索时用于显示中文标题）。</summary>
    public Dictionary<string, string> LoadTitleTranslations()
    {
        using var conn = Open();
        return conn.Query("SELECT Source, Target FROM TitleTranslations")
                   .ToDictionary(r => (string)r.Source, r => (string)r.Target);
    }

    /// <summary>保存一条「英文标题 → 中文译名」缓存（同一标题只调一次 AI）。</summary>
    public void SaveTitleTranslation(string source, string target)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target)) return;
        using var conn = Open();
        conn.Execute("""
            INSERT INTO TitleTranslations (Source, Target) VALUES (@source, @target)
            ON CONFLICT(Source) DO UPDATE SET Target = @target
            """, new { source, target });
    }

    /// <summary>回写主题解析出的 工单号/产品/客户/故障 字段。</summary>
    public void UpdateEmailMeta(long id, ParsedSubject p)
    {
        using var conn = Open();
        conn.Execute("""
            UPDATE Emails SET TicketNumber=@TicketNumber, Product=@Product, Enterprise=@Enterprise, FaultDescription=@Fault
            WHERE Id=@id
            """, new { id, p.TicketNumber, p.Product, p.Enterprise, Fault = p.Fault });
    }

    /// <summary>
    /// 获取 产品候选列表：仅收录 主题方括号 中标注、且未被手工/AI 覆盖的产品（绝对可信）。
    /// 规则：解析出的产品必须等于当前存储值，即该产品确实来自主题方括号标签，
    /// 而非 AI 推断或手工修改（那些不算产品名称）。
    /// </summary>
    public List<string> GetKnownProducts()
    {
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        // 只取 主题 + 已存产品 两列（原先全量搬元数据再内存筛）
        foreach (var (subject, product) in GetSubjectProducts())
        {
            var parsed = SubjectParser.Parse(subject);
            if (parsed != null && parsed.Product.Length > 0 && parsed.Product == product)
                set.Add(parsed.Product);
        }
        return set.ToList();
    }

    /// <summary>获取库中已出现的客户列表（去重）。</summary>
    public List<string> GetKnownEnterprises()
    {
        using var conn = Open();
        return conn.Query<string>("SELECT DISTINCT Enterprise FROM Emails WHERE Enterprise <> '' ORDER BY Enterprise").ToList();
    }

    /// <summary>地址三列（只含收发/抄送，不带正文、主题等大字段）。</summary>
    public sealed record AddressColumns(string FromAddress, string ToAddresses, string CcAddresses);

    /// <summary>某企业相关邮件的收发/抄送地址（按 Enterprise 过滤，只取三列）：给“客户接口人”候选用，
    /// 避免把全库邮件的元数据搬进内存再筛（库在长，回复窗口每次都要用）。</summary>
    public List<AddressColumns> GetEnterpriseAddresses(string enterprise)
    {
        if (string.IsNullOrWhiteSpace(enterprise)) return new List<AddressColumns>();
        using var conn = Open();
        // 不做 Query<AddressColumns>：结果集为 0 行时 Microsoft.Data.Sqlite 报不出列类型，
        // Dapper 会按 byte[] 推断并建出一个不存在对应的构造器，抛 InvalidOperationException。
        var rows = conn.Query("""
            SELECT IFNULL(FromAddress,'') AS FromAddress,
                   IFNULL(ToAddresses,'') AS ToAddresses,
                   IFNULL(CcAddresses,'') AS CcAddresses
            FROM Emails WHERE Enterprise = @e COLLATE NOCASE
            """, new { e = enterprise });
        var list = new List<AddressColumns>();
        foreach (var row in rows)
            list.Add(new AddressColumns((string)row.FromAddress, (string)row.ToAddresses, (string)row.CcAddresses));
        return list;
    }

    /// <summary>全库邮件的收发/抄送地址（只取三列）：给“我方同事”候选用。</summary>
    public List<AddressColumns> GetAllAddressColumns()
    {
        using var conn = Open();
        var rows = conn.Query("""
            SELECT IFNULL(FromAddress,'') AS FromAddress,
                   IFNULL(ToAddresses,'') AS ToAddresses,
                   IFNULL(CcAddresses,'') AS CcAddresses
            FROM Emails
            """);
        var list = new List<AddressColumns>();
        foreach (var row in rows)
            list.Add(new AddressColumns((string)row.FromAddress, (string)row.ToAddresses, (string)row.CcAddresses));
        return list;
    }

    /// <summary>主题 + 已存产品（只取两列）：给“产品候选”用（需要重新解析主题里的产品标签）。</summary>
    public List<(string Subject, string Product)> GetSubjectProducts()
    {
        using var conn = Open();
        return conn.Query<(string Subject, string Product)>(
            "SELECT IFNULL(Subject,'') AS Subject, Product FROM Emails WHERE Product <> ''").ToList();
    }

    /// <summary>手工设置某封邮件及其同线程所有邮件（整棵线程统一）的 产品/客户，使整棵线程归位。</summary>
    public void SetEmailAndThreadMeta(long emailId, string product, string enterprise)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var tid = conn.ExecuteScalar<long>("SELECT ThreadId FROM Emails WHERE Id=@emailId", new { emailId }, tx);
        // 手工指定的产品/客户是权威值：目标邮件一律覆盖；同线程其余邮件也一律覆盖，确保整棵线程归位
        conn.Execute("UPDATE Emails SET Product=@product, Enterprise=@enterprise WHERE Id=@emailId",
            new { emailId, product, enterprise }, tx);
        if (tid > 0)
            conn.Execute("UPDATE Emails SET Product=@product, Enterprise=@enterprise WHERE ThreadId=@tid AND Id<>@emailId",
                new { product, enterprise, tid, emailId }, tx);
        tx.Commit();
    }

    /// <summary>按线程批量设置 产品/客户（只覆盖非空字段，空字段保持原值）。</summary>
    public void SetThreadMeta(long threadId, string? product, string? enterprise)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        if (!string.IsNullOrEmpty(product))
            conn.Execute("UPDATE Emails SET Product=@product WHERE ThreadId=@tid", new { product, tid = threadId }, tx);
        if (!string.IsNullOrEmpty(enterprise))
            conn.Execute("UPDATE Emails SET Enterprise=@enterprise WHERE ThreadId=@tid", new { enterprise, tid = threadId }, tx);
        tx.Commit();
    }

    /// <summary>
    /// 按根邮件 Id 定位线程并设置 产品/客户（根邮件 Id 稳定，不随线程重建变化）。
    /// 线程重建后 ThreadId 会重新分配，界面里的 ThreadId 可能已过期，因此先按根邮件 Id 查实时 ThreadId 再更新该线程全部邮件。
    /// </summary>
    public void SetThreadMetaByRootEmail(long rootEmailId, string? product, string? enterprise)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var tid = conn.ExecuteScalar<long>(
            "SELECT ThreadId FROM Emails WHERE Id=@id", new { id = rootEmailId }, tx);
        if (tid > 0)
        {
            if (!string.IsNullOrEmpty(product))
                conn.Execute("UPDATE Emails SET Product=@product WHERE ThreadId=@tid", new { product, tid }, tx);
            if (!string.IsNullOrEmpty(enterprise))
                conn.Execute("UPDATE Emails SET Enterprise=@enterprise WHERE ThreadId=@tid", new { enterprise, tid }, tx);
        }
        tx.Commit();
    }

    /// <summary>按根邮件 Id 定位线程并更新 Threads 表的产品/客户（只覆盖非空字段）。
    /// 与 SetThreadMetaByRootEmail 配套：挪动线索时同步更新 Threads 表，免去重建整个线程表。</summary>
    public void UpdateThreadMetaByRootEmail(long rootEmailId, string? product, string? enterprise)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var tid = conn.ExecuteScalar<long>(
            "SELECT ThreadId FROM Emails WHERE Id=@id", new { id = rootEmailId }, tx);
        if (tid > 0)
        {
            if (!string.IsNullOrEmpty(product))
                conn.Execute("UPDATE Threads SET Product=@product WHERE Id=@tid", new { product, tid }, tx);
            if (!string.IsNullOrEmpty(enterprise))
                conn.Execute("UPDATE Threads SET Enterprise=@enterprise WHERE Id=@tid", new { enterprise, tid }, tx);
        }
        tx.Commit();
    }

    /// <summary>每个线程最早的一封（树的首封/根）不做 AI 提炼，返回这些邮件的 Id 集合。</summary>
    public HashSet<long> GetFirstEmailIdsPerThread()
    {
        using var conn = Open();
        var rows = conn.Query("""
            SELECT Id FROM Emails e
            WHERE ThreadId > 0
              AND Id = (
                  SELECT e2.Id FROM Emails e2
                  WHERE e2.ThreadId = e.ThreadId
                  ORDER BY e2.DateSent, e2.Id
                  LIMIT 1
              )
            """).ToList();
        return rows.Select(r => (long)r.Id).ToHashSet();
    }

    /// <summary>
    /// 清空每个线程首封邮件的 AI 标题：中文主题的首封保留原主题（清空 AI 标题）；
    /// 英文主题的首封保留 AI 翻译标题（不在此清空）；「工单受理/关闭通知」类首封也不清空 ——
    /// 它本身不是标题，它的 AiTitle 是代码/ AI 从线程里提炼出来的真实标题，清了就白干。
    /// 一次查询取出首封 (Id, Subject) 后在内存判断，再批量更新，避免原先逐封 SELECT+UPDATE 的 N+1 往返；
    /// UPDATE 带 AiTitle <> '' 条件：已为空的行不再被改写（避免“加载即写库”在 WAL 里持续堆写入）。
    /// </summary>
    public void ClearFirstEmailTitles()
    {
        using var conn = Open();
        var firsts = conn.Query("""
            SELECT e.Id, e.Subject FROM Emails e
            WHERE e.ThreadId > 0
              AND e.Id = (
                  SELECT e2.Id FROM Emails e2
                  WHERE e2.ThreadId = e.ThreadId
                  ORDER BY e2.DateSent, e2.Id
                  LIMIT 1
              )
            """).ToList();
        var toClear = firsts
            .Where(r =>
            {
                var s = (string)r.Subject;
                return !string.IsNullOrEmpty(s) && SubjectParser.ContainsCjk(s) && !SubjectParser.IsAutoNotice(s);
            })
            .Select(r => (long)r.Id)
            .ToList();
        foreach (var chunk in toClear.Chunk(500))
            conn.Execute("UPDATE Emails SET AiTitle='' WHERE Id IN @ids AND AiTitle <> ''", new { ids = chunk });
    }

    /// <summary>取某线程的全部邮件（按时间）。给“首封只是回执”的线索找真实标题用。</summary>
    public List<EmailMessage> LoadEmailsByThread(long threadId)
    {
        using var conn = Open();
        return conn.Query("SELECT * FROM Emails WHERE ThreadId = @id ORDER BY DateSent, Id", new { id = threadId })
                   .Select(MapEmail).ToList();
    }

    // ================= Threads =================

    /// <summary>全量重建线程表：清空 Threads、重置 ThreadId，再按新线程写回；保留已有线程的 AI 状态/总结（按工单号匹配）。</summary>
    public void PersistThreads(List<TicketThread> threads)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        // 重建前保留已有线程的 AI 状态/总结/手工理由，避免手工设置产品/客户等重建后丢失。
        // 键：有工单号用“t:工单号”；无工单号的线程（自动回复/通知等）用“e:根邮件 Email Id”（邮件 Id 在 Upsert 中稳定，
        // 重建后仍可对上）——否则无工单号线程的手工/AI 状态每次重建都会被抹掉。
        var old = new Dictionary<string, (string Status, string Summary, string Reason)>(StringComparer.OrdinalIgnoreCase);
        // 线程 → 根邮件（每线程最早一封）：一次性查出。原先对每个无工单号线程单独 SELECT 一次（N+1）。
        var rootByThread = new Dictionary<long, long>();
        foreach (var r in conn.Query("SELECT ThreadId, Id FROM Emails WHERE ThreadId > 0 ORDER BY DateSent ASC, Id ASC"))
        {
            var tid = (long)r.ThreadId;
            if (!rootByThread.ContainsKey(tid)) rootByThread[tid] = (long)r.Id;
        }
        foreach (var r in conn.Query("SELECT Id, TicketNumber, Status, StatusSummary, StatusReason FROM Threads"))
        {
            var ticket = ((string)r.TicketNumber).Trim();
            string key;
            if (ticket.Length > 0)
            {
                key = "t:" + ticket;
            }
            else
            {
                if (!rootByThread.TryGetValue((long)r.Id, out var rid) || rid <= 0) continue;
                key = "e:" + rid;
            }
            old[key] = ((string)r.Status, (string)r.StatusSummary, (string)r.StatusReason);
        }

        conn.Execute("DELETE FROM Threads", transaction: tx);
        conn.Execute("UPDATE Emails SET ThreadId = 0", transaction: tx);
        foreach (var t in threads)
        {
            var ticket = t.TicketNumber.Trim();
            string key;
            if (ticket.Length > 0)
            {
                key = "t:" + ticket;
            }
            else
            {
                var rootId = t.Emails.OrderBy(e => e.DateSent).ThenBy(e => e.Id).FirstOrDefault()?.Id ?? 0;
                key = rootId > 0 ? "e:" + rootId : "";
            }
            (string Status, string Summary, string Reason) prev = default;
            var hasOld = key.Length > 0 && old.TryGetValue(key, out prev);
            var status = hasOld ? prev.Status : t.Status;
            var summary = hasOld ? prev.Summary : t.StatusSummary;
            var reason = hasOld ? prev.Reason : ""; // 保留手工设置的状态理由
            var tid = conn.ExecuteScalar<long>("""
                INSERT INTO Threads (TicketNumber, Product, Enterprise, Status, StatusSummary, StatusReason, FirstActivity, LastActivity)
                VALUES (@TicketNumber, @Product, @Enterprise, @Status, @StatusSummary, @StatusReason, @FirstActivity, @LastActivity);
                SELECT last_insert_rowid();
                """,
                new
                {
                    t.TicketNumber, t.Product, t.Enterprise, Status = status, StatusSummary = summary,
                    StatusReason = reason,
                    FirstActivity = t.FirstActivity.ToString("o"),
                    LastActivity = t.LastActivity.ToString("o")
                }, tx);
            t.Id = tid;
        }
        // 批量写回 ThreadId：整树重建时邮件量大，原先逐封 UPDATE 很慢，改为按线程分块 IN 更新
        foreach (var t in threads)
        {
            if (t.Emails.Count == 0) continue;
            var ids = t.Emails.Select(e => e.Id).ToList();
            foreach (var chunk in ids.Chunk(500))
                conn.Execute("UPDATE Emails SET ThreadId = @tid WHERE Id IN @ids",
                    new { tid = t.Id, ids = chunk }, tx);
        }
        tx.Commit();
    }

    public List<TicketThread> LoadThreads()
    {
        using var conn = Open();
        var threadRows = conn.Query("SELECT * FROM Threads").ToList();
        var emailRows = conn.Query("SELECT * FROM Emails WHERE ThreadId > 0").ToList();
        var emails = emailRows.Select(MapEmail).ToList();
        // 一次性分组，避免每个线程都对全量邮件线性过滤（O(T×E) → O(E)）
        var emailsByThread = emails.GroupBy(e => e.ThreadId)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.DateSent).ToList());

        var threads = new List<TicketThread>();
        foreach (var tr in threadRows)
            threads.Add(MapThreadHeader(tr, emailsByThread));
        return threads.OrderByDescending(t => t.LastActivity).ToList();
    }

    /// <summary>只加载线索表头（不含邮件），供同步结束刷新时使用：调用方随后自己一次性加载全部邮件，
    /// 避免 LoadThreads 与 LoadAllEmails 各自把 BodyText 全读一遍。</summary>
    public List<TicketThread> LoadThreadHeaders()
    {
        using var conn = Open();
        var rows = conn.Query("SELECT * FROM Threads").ToList();
        var threads = new List<TicketThread>(rows.Count);
        foreach (var tr in rows)
            threads.Add(MapThreadHeader(tr, null));
        return threads.OrderByDescending(t => t.LastActivity).ToList();
    }

    private static TicketThread MapThreadHeader(dynamic tr, Dictionary<long, List<EmailMessage>>? emailsByThread)
    {
        var tid = (long)tr.Id;
        return new TicketThread
        {
            Id = tid,
            TicketNumber = (string)tr.TicketNumber,
            Product = (string)tr.Product,
            Enterprise = (string)tr.Enterprise,
            Status = (string)tr.Status,
            StatusSummary = (string)tr.StatusSummary,
            StatusReason = (string)tr.StatusReason,
            FirstActivity = ParseDate((string)tr.FirstActivity),
            LastActivity = ParseDate((string)tr.LastActivity),
            Emails = emailsByThread != null && emailsByThread.TryGetValue(tid, out var list)
                ? list
                : new List<EmailMessage>()
        };
    }

    /// <summary>加载某个线索的全部邮件（用于只刷新单个线索的 AI 状态，避免加载整库）。</summary>
    public List<EmailMessage> LoadEmailsByThreadId(long threadId)
    {
        using var conn = Open();
        return conn.Query("SELECT * FROM Emails WHERE ThreadId = @tid ORDER BY DateSent",
                new { tid = threadId })
            .Select(MapEmail).ToList();
    }

    /// <summary>一次性载入 Zoho 侧已知的线程 Id 与该文件夹已知的 (文件夹, 消息 Id) 键，供同步扫描时在内存里判重，
    /// 避免为每封列表摘要各查一次 SQLite。</summary>
    public (HashSet<long> ThreadIds, HashSet<string> MessageKeys) LoadZohoKeys(string folder)
    {
        using var conn = Open();
        var threadIds = new HashSet<long>(conn.Query<long>("SELECT ZohoThreadId FROM Emails WHERE ZohoThreadId > 0"));
        var keys = new HashSet<string>(conn.Query<string>(
                "SELECT ZohoMessageId FROM Emails WHERE Folder = @folder AND ZohoMessageId <> ''",
                new { folder })
            .Select(id => ZohoKey(folder, id)));
        return (threadIds, keys);
    }

    internal static string ZohoKey(string folder, string messageId) => folder + "\u001f" + messageId;

    public void UpdateThreadStatus(long threadId, string status, string summary, string reason = "")
    {
        using var conn = Open();
        conn.Execute("""
            UPDATE Threads SET Status = @status, StatusSummary = @summary, StatusReason = @reason
            WHERE Id = @threadId
            """, new { threadId, status, summary, reason });
    }

    /// <summary>按根邮件 Id 查该邮件当前所属线程 Id（线程重建后 ThreadId 会变，界面里的可能已过期）。</summary>
    public long ResolveThreadId(long rootEmailId)
    {
        using var conn = Open();
        return conn.ExecuteScalar<long>("SELECT ThreadId FROM Emails WHERE Id=@id", new { id = rootEmailId });
    }

    /// <summary>按根邮件 Id 定位线程并更新状态/总结/理由（根邮件 Id 稳定，避免 ThreadId 过期导致更新 0 行）。</summary>
    public void UpdateThreadStatusByRootEmail(long rootEmailId, string status, string summary, string reason = "")
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var tid = conn.ExecuteScalar<long>(
            "SELECT ThreadId FROM Emails WHERE Id=@id", new { id = rootEmailId }, tx);
        if (tid > 0)
            conn.Execute("""
                UPDATE Threads SET Status=@status, StatusSummary=@summary, StatusReason=@reason
                WHERE Id=@tid
                """, new { tid, status, summary, reason }, tx);
        tx.Commit();
    }

    public void ClearAiData()
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET AiTitle = ''");
        conn.Execute("UPDATE Threads SET Status = '', StatusSummary = '', StatusReason = ''");
    }

    /// <summary>所有标记为“新同步”的邮件 Id。</summary>
    public List<long> GetNewEmailIds()
    {
        using var conn = Open();
        return conn.Query<long>("SELECT Id FROM Emails WHERE IsNew = 1").ToList();
    }

    /// <summary>所有标记为“新同步”的邮件所属线索 Id（去重，>0）。</summary>
    public HashSet<long> GetNewThreadIds()
    {
        using var conn = Open();
        var rows = conn.Query<long>(
            "SELECT DISTINCT ThreadId FROM Emails WHERE IsNew = 1 AND ThreadId > 0").ToList();
        return rows.ToHashSet();
    }

    /// <summary>清除“新同步”标记（用户已查看/跳转后调用）。</summary>
    public void MarkEmailsSeen()
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET IsNew = 0 WHERE IsNew = 1");
    }

    /// <summary>清除单封邮件的新同步标记（点击查看后即已读）。</summary>
    public void MarkEmailSeen(long id)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET IsNew = 0 WHERE Id = @id", new { id });
    }

    /// <summary>设置/清除某封邮件的星标。</summary>
    public void SetEmailStarred(long id, bool starred)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET Starred = @s WHERE Id = @id", new { s = starred ? 1 : 0, id });
    }

    /// <summary>设置/清除某封邮件的“忽略”标记（被忽略的邮件不加入任何线索）。</summary>
    public void SetEmailIgnored(long id, bool ignored)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET Ignored = @i WHERE Id = @id", new { i = ignored ? 1 : 0, id });
    }

    /// <summary>回填某封邮件的附件元数据（按需拉取附件名后写入）。</summary>
    public void UpdateEmailAttachments(long id, List<EmailAttachment> attachments)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET Attachments = @a WHERE Id = @id",
            new { id, a = System.Text.Json.JsonSerializer.Serialize(attachments) });
    }

    /// <summary>回填某封邮件的 Zoho folderId（历史邮件为 0，按文件夹名匹配后写入）。</summary>
    public void UpdateEmailZohoFolderId(long id, long folderId)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET ZohoFolderId = @fid WHERE Id = @id", new { id, fid = folderId });
    }

    /// <summary>回填某封邮件的正文与内嵌图片文件名（历史邮件重新提取内嵌图片后写入）。</summary>
    public void UpdateEmailBodyAndInline(long id, string bodyText, List<string> inlineImages)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET BodyText = @body, InlineImages = @imgs WHERE Id = @id",
            new { id, body = bodyText, imgs = System.Text.Json.JsonSerializer.Serialize(inlineImages) });
    }

    /// <summary>加载所有被忽略的邮件（新到旧排序，供“被忽略的邮件”分组展示）。</summary>
    public List<EmailMessage> LoadIgnoredEmails()
    {
        using var conn = Open();
        var rows = conn.Query("SELECT * FROM Emails WHERE Ignored = 1 ORDER BY DateReceived DESC").ToList();
        return rows.Select(MapEmail).ToList();
    }

    /// <summary>含星标邮件的线索 Id 集合（供“仅星标”过滤）。</summary>
    public HashSet<long> GetStarredThreadIds()
    {
        using var conn = Open();
        var rows = conn.Query<long>(
            "SELECT DISTINCT ThreadId FROM Emails WHERE Starred = 1 AND ThreadId > 0").ToList();
        return rows.ToHashSet();
    }

    /// <summary>按邮件 Id 列表批量清除“新同步”标记（客户/产品右键“全部已读”）。</summary>
    public void MarkEmailsSeen(IEnumerable<long> ids)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return;
        using var conn = Open();
        foreach (var chunk in idList.Chunk(500))
            conn.Execute("UPDATE Emails SET IsNew = 0 WHERE Id IN @ids AND IsNew = 1", new { ids = chunk });
    }

    /// <summary>把指定线索（ThreadId）内的所有新同步邮件标记为已读（“全部已读”）。</summary>
    public void MarkThreadSeen(long threadId)
    {
        using var conn = Open();
        conn.Execute("UPDATE Emails SET IsNew = 0 WHERE ThreadId = @threadId AND IsNew = 1", new { threadId });
    }

    /// <summary>读取线程状态的手工设置理由（无则空串）。</summary>
    public string GetThreadStatusReason(long threadId)
    {
        using var conn = Open();
        return conn.ExecuteScalar<string>(
            "SELECT StatusReason FROM Threads WHERE Id = @threadId", new { threadId }) ?? "";
    }

    /// <summary>清空下载到本地的邮件与工单，并重置同步游标（保留全部配置）。</summary>
    public void ClearAllData()
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        conn.Execute("DELETE FROM Emails", transaction: tx);
        conn.Execute("DELETE FROM Threads", transaction: tx);
        // 仅重置同步游标，使下次同步按首次同步（最近 FirstSyncDays 天）重新拉取；其余配置保留
        conn.Execute("DELETE FROM Settings WHERE \"Key\" LIKE 'lastuid:%' OR \"Key\" LIKE 'lastzoho:%'", transaction: tx);
        tx.Commit();
    }

    // ================= mapping =================

    /// <summary>元数据行映射：与 MapEmail 相同，但 BodyText/Translation/AiTitle/ContentHash 保持空（对应 LoadEmailsMeta 未查询的列）。</summary>
    private static EmailMessage MapEmailLight(dynamic r) => new()
    {
        Id = (long)r.Id,
        Folder = (string)r.Folder,
        Uid = (uint)(long)r.Uid,
        MessageId = (string)r.MessageId,
        InReplyTo = (string)r.InReplyTo,
        References = (string)r.References,
        ZohoMessageId = (string)r.ZohoMessageId,
        ZohoThreadId = r.ZohoThreadId == null ? null : (long)r.ZohoThreadId,
        FromAddress = (string)r.FromAddress,
        FromName = (string)r.FromName,
        ToAddresses = (string)r.ToAddresses,
        CcAddresses = (string)r.CcAddresses,
        Subject = (string)r.Subject,
        AiTitle = (string)r.AiTitle,
        DateSent = ParseDate((string)r.DateSent),
        DateReceived = ParseDate((string)r.DateReceived),
        ThreadId = (long)r.ThreadId,
        TicketNumber = (string)r.TicketNumber,
        Product = (string)r.Product,
        Enterprise = (string)r.Enterprise,
        FaultDescription = (string)r.FaultDescription,
        IsNew = (long)r.IsNew != 0,
        Starred = (long)r.Starred != 0,
        Ignored = (long)r.Ignored != 0,
        Attachments = DeserializeAttachments((string)r.Attachments),
        InlineImages = DeserializeStringList((string)r.InlineImages),
        ZohoFolderId = (long)r.ZohoFolderId
    };

    private static EmailMessage MapEmail(dynamic r) => new()
    {
        Id = (long)r.Id,
        Folder = (string)r.Folder,
        Uid = (uint)(long)r.Uid,
        MessageId = (string)r.MessageId,
        InReplyTo = (string)r.InReplyTo,
        References = (string)r.References,
        ZohoMessageId = (string)r.ZohoMessageId,
        ZohoThreadId = r.ZohoThreadId == null ? null : (long)r.ZohoThreadId,
        FromAddress = (string)r.FromAddress,
        FromName = (string)r.FromName,
        ToAddresses = (string)r.ToAddresses,
        CcAddresses = (string)r.CcAddresses,
        Subject = (string)r.Subject,
        AiTitle = (string)r.AiTitle,
        DateSent = ParseDate((string)r.DateSent),
        DateReceived = ParseDate((string)r.DateReceived),
        BodyText = (string)r.BodyText,
        ContentHash = (string)r.ContentHash,
        ThreadId = (long)r.ThreadId,
        TicketNumber = (string)r.TicketNumber,
        Product = (string)r.Product,
        Enterprise = (string)r.Enterprise,
        FaultDescription = (string)r.FaultDescription,
        IsNew = (long)r.IsNew != 0,
        Starred = (long)r.Starred != 0,
        Ignored = (long)r.Ignored != 0,
        Attachments = DeserializeAttachments((string)r.Attachments),
        InlineImages = DeserializeStringList((string)r.InlineImages),
        ZohoFolderId = (long)r.ZohoFolderId
    };

    /// <summary>反序列化字符串列表（JSON 数组，兼容空串/旧数据）。</summary>
    private static List<string> DeserializeStringList(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<string>();
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (Exception ex)
        {
            // 旧数据/手工改库可能留下坏 JSON：按空处理，但必须留痕，便于发现数据损坏
            App.Log("Database.DeserializeStringList", ex);
            return new List<string>();
        }
    }
    private static List<EmailAttachment> DeserializeAttachments(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<EmailAttachment>();
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<EmailAttachment>>(json) ?? new List<EmailAttachment>();
        }
        catch (Exception ex)
        {
            App.Log("Database.DeserializeAttachments", ex);
            return new List<EmailAttachment>();
        }
    }

    private static DateTimeOffset ParseDate(string s)
        => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
            ? d : DateTimeOffset.MinValue;

    public void Dispose() { }
}
