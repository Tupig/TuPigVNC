using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TuPigVNC.Wpf.Services;

/// <summary>一条连接历史记录（对应旧版 ServerHistoryEntry）。</summary>
internal sealed class HistoryEntry
{
    [JsonPropertyName("host")]
    public string Host { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("lastUsed")]
    public long LastUsed { get; set; }

    [JsonPropertyName("useCount")]
    public int UseCount { get; set; }

    /// <summary>给 WPF 绑定的相对时间文本（不写进 JSON）。</summary>
    [JsonIgnore]
    public string AgoText => HistoryStore.HumanAgo(LastUsed);
}

/// <summary>
/// 连接历史存储。逻辑照搬 ServerDialog.cxx：
/// - 文件位置：exe 目录\User\history.json（不可写时回退 %LOCALAPPDATA%\TuPigVNC\history.json）
/// - 去重：same_server（host + 端口，缺省端口 5900，端口 &lt; 100 视为 base+端口）
/// - 上限 250 条，超出时淘汰「次数最少、最久未用」的记录
/// - 写入：临时文件 + 落盘 + 原子替换
/// - 首次运行：从旧版注册表 HKCU\Software\TuPigVNC\vncviewer\history 迁移
/// </summary>
internal sealed class HistoryStore
{
    public const int MaxEntries = 250;
    private const int BasePort = 5900;
    private const string MutexName = @"Local\TuPigVNC-history";
    private const string LegacyHistoryKey = @"Software\TuPigVNC\vncviewer\history";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly List<HistoryEntry> _entries = new();

    /// <summary>
    /// 上次读取失败（文件被占用、损坏等）。此时 <see cref="_entries"/> 不可信，
    /// 绝不能拿它覆盖磁盘上的原文件——那会把用户的历史整个抹掉。
    /// </summary>
    private bool _loadFailed;

    public IReadOnlyList<HistoryEntry> Entries => _entries;

    /// <summary>history.json 的完整路径（首次访问时解析，并会创建状态目录）。</summary>
    public static string HistoryFilePath { get; } =
        Path.Combine(ResolveStateDir(), "history.json");

    /// <summary>
    /// 实际使用的路径。默认等于 <see cref="HistoryFilePath"/>；
    /// 测试用内部构造注入临时目录，避免读写用户真实历史。
    /// </summary>
    private readonly string _filePath;

    public HistoryStore() : this(HistoryFilePath) { }

    internal HistoryStore(string filePath) => _filePath = filePath;

    /// <summary>从磁盘读取历史；文件不存在时尝试从旧版迁移。</summary>
    public void Load()
    {
        _entries.Clear();
        _loadFailed = false;

        string path = _filePath;
        using var _ = new HistoryLock();

        if (!File.Exists(path))
        {
            MigrateOldHistoryLocked();
            return;
        }

        try
        {
            string content = File.ReadAllText(path, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<HistoryEntry>>(content, JsonOptions);
            if (list is not null)
            {
                foreach (var e in list)
                {
                    // 手工编辑或旧版本写出的文件里可能有 null 元素。
                    // 不加这行，e.Host 直接 NRE → 外层 catch → _loadFailed
                    // → 整场会话历史只读，界面还只显示空列表不告诉原因。
                    // 一个 null 元素就让功能全废，代价太大。
                    if (e is null) continue;
                    if (string.IsNullOrEmpty(e.Host))
                        continue;
                    if (string.IsNullOrEmpty(e.Name))
                        e.Name = e.Host;
                    if (!_entries.Exists(x => SameServer(x.Host, e.Host)))
                        _entries.Add(e);
                }
            }
            Prune();
        }
        catch (Exception ex)
        {
            // 读失败时 _entries 是不完整的。标记出来，阻止后续 Save 覆盖原文件。
            _loadFailed = true;
            RunLog.Warn($"[history] 读取失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 原子写入历史文件。返回 true 表示确实落盘了。
    ///
    /// 为什么要有返回值：载入失败（_loadFailed）时会跳过保存以免覆盖
    /// 原文件——但这不是「成功」。调用方若把它当成功，就会提示「已保存」
    /// 并收起面板，而磁盘根本没动，用户的修改静默丢失。必须把「没写」
    /// 如实告诉调用方。
    /// </summary>
    public bool Save()
    {
        // 上次读取失败时列表不完整，写回去等于删掉用户的历史。
        if (_loadFailed)
        {
            RunLog.Warn("[history] 载入失败，跳过保存以免覆盖原文件");
            return false;
        }

        string path = _filePath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var _ = new HistoryLock();
        // 关键：锁内**重新读盘并合并**，不能直接拿内存快照整份覆盖。
        //
        // 互斥量只能串行化「这一次写」，拦不住「实例 A 启动时读到旧文件、
        // 十分钟后实例 B 也启动、B 先存、A 再存」——A 的快照里没有 B 新增
        // 的记录，整份覆盖就把 B 的抹掉了。用户在两个窗口各连过一台服务器，
        // 重启后只剩一台，且没有任何报错。
        //
        // 合并规则：以磁盘为准做基底，把内存里「次数更多 / 更晚使用」的
        // 记录叠上去。删除是有意的（Remove 后内存里就没有这条），所以
        // 不能反过来用内存覆盖磁盘——那样删掉的记录会复活。
        MergeFromDisk();
        SaveLocked();
        // 写盘成功：磁盘已经是内存的镜像，墓碑使命完成。
        // 写盘失败会抛出去，墓碑保留，下次重试仍然有效。
        _deletedHosts.Clear();
        return true;
    }

    /// <summary>
    /// 锁内把磁盘上的记录合并进内存（调用方必须已持有 <see cref="HistoryLock"/>）。
    ///
    /// 只合并「同一台服务器」的计数和时间戳，不新增内存里没有的记录——
    /// 内存里的列表代表用户本轮的**期望状态**（含删除），磁盘是别人的
    /// 写入。合并时取两者中更「新」的那份，既保住别人新增的，也不让
    /// 自己删掉的复活。
    /// </summary>
    private void MergeFromDisk()
    {
        string path = _filePath;
        if (!File.Exists(path)) return;

        List<HistoryEntry>? disk;
        try
        {
            disk = JsonSerializer.Deserialize<List<HistoryEntry>>(
                File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        }
        catch (Exception ex)
        {
            // 读盘失败**必须放弃这次保存**。
            //
            // 原来这里 return 之后调用方照常 SaveLocked()，等于拿内存
            // 里那份旧快照整份覆盖磁盘。共享冲突、磁盘满这类临时错误
            // 一过，别的实例新增的记录就被永久抹掉，而且 Save 还返回成功。
            // 宁可这次保存失败（界面如实提示），也不能冒丢数据的风险。
            RunLog.Warn($"[history] 合并时读取磁盘失败，放弃本次保存：{ex.Message}");
            throw new IOException($"读取历史文件失败，未保存以免覆盖：{ex.Message}", ex);
        }
        if (disk is null) return;

        foreach (var d in disk)
        {
            // null 元素必须跳过：手工编辑或旧版本可能往数组里写出 null，
            // Load 那边已经防了，这里不防的话每次保存都抛 NullReference，
            // 主窗口显示「保存失败」，该文件存在期间历史修改永远落不了盘。
            if (d is null) continue;
            if (string.IsNullOrEmpty(d.Host)) continue;

            // 用户本轮删掉的记录：**不能**从磁盘加回来。
            //
            // 这是本轮修复引入的回归：原来 Save 直接拿内存快照整份覆盖，
            // 删除能生效；加了「锁内重读磁盘合并」之后，磁盘上还在的
            // 记录会被当成「别的实例新增的」加回内存——删除等于没做，
            // 界面上点了「删除」列表纹丝不动。
            // 墓碑是在 Remove 时登记的，只有它能把「磁盘有、内存没有」
            // 区分为「用户删了」还是「别人新增了」。
            if (_deletedHosts.Contains(d.Host)) continue;

            var mine = _entries.Find(e => SameServer(e.Host, d.Host));
            if (mine is null)
            {
                // 磁盘上多出来、又没被删过：是别的实例新增的，保留。
                _entries.Add(d);
            }
            else if (d.LastUsed > mine.LastUsed)
            {
                // 别人用过更新的版本：保留它更新的计数（用户关心的是
                // 「最近用的排前面」）。
                mine.LastUsed = d.LastUsed;
                if (d.UseCount > mine.UseCount) mine.UseCount = d.UseCount;
            }
        }
        // 合并后可能超上限。
        Prune();
    }

    /// <summary>已存在则累加次数并置顶，否则插入新记录。</summary>
    public void AddOrTouch(string host)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var existing = _entries.Find(e => SameServer(e.Host, host));
        if (existing is not null)
        {
            _entries.Remove(existing);
            existing.UseCount++;
            existing.LastUsed = now;
            _entries.Insert(0, existing);
        }
        else
        {
            _entries.Insert(0, new HistoryEntry
            {
                Host = host,
                Name = host,
                LastUsed = now,
                UseCount = 1,
            });
        }
        Prune();
    }

    /// <summary>
    /// 本轮被删除的服务器（墓碑）。
    ///
    /// 为什么需要：<see cref="Save"/> 会先 <see cref="MergeFromDisk"/>
    /// 把磁盘上的记录合并进内存。没有墓碑的话，「磁盘有、内存没有」
    /// 会被一律当成「别的实例新增的」加回来——用户删掉的记录复活，
    /// 删除功能形同虚设。
    /// 只有 Save 成功后清空：Save 失败时内存和磁盘还是旧的，墓碑要
    /// 留着下次重试。
    /// </summary>
    private readonly HashSet<string> _deletedHosts = new(StringComparer.OrdinalIgnoreCase);

    public bool Remove(HistoryEntry entry)
    {
        if (!_entries.Remove(entry)) return false;
        _deletedHosts.Add(entry.Host);
        return true;
    }

    // ------------------------------------------------------------------
    // 内部实现
    // ------------------------------------------------------------------

    private void SaveLocked()
    {
        string path = _filePath;
        // 用唯一临时名：多实例并发时不会互相踩，也不会误删别人正在写的文件。
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string content = JsonSerializer.Serialize(_entries, JsonOptions);

        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                sw.Write(content);
                sw.Flush();
                fs.Flush(true); // 落盘
            }

            // 替换目标文件：目标已存在用 File.Replace，不存在才 File.Move。
            //
            // 事实订正（2026-12-11 反编译 .NET 11 实测）：
            // 早先这里写着「Windows 上 File.Move(overwrite:true) 不是原子的，
            // 内部先删后建」——**这是错的**。.NET 的
            // File.Move(src, dst, overwrite:true) 最终调的是
            // Kernel32.MoveFileExPrivate(MOVEFILE_REPLACE_EXISTING)，
            // 和 File.Replace 一样是单次内核替换，同样原子。
            // 所以「换成 File.Replace」本身不带来原子性收益。
            //
            // 那为什么还留 File.Replace？因为 File.Replace 支持
            // 备份文件参数（这里传 null 不用），而且和
            // CredentialStore、VncConfiguration 保持同一套写法，
            // 读代码时不用逐个判断「这个为什么不一样」。属于一致性，不是正确性。
            //
            // 为什么重试：杀毒软件、Windows Search 索引器、OneDrive 同步
            // 都可能在这一瞬间持有目标文件句柄，替换抛 IOException。
            // 短暂退避几次，仍失败就抛给调用方，绝不假装成功。
            // 这段重试才是真正的行为改进——旧代码一次失败就放弃。
            const int maxAttempts = 5;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                        File.Replace(tmp, path, null);
                    else
                        File.Move(tmp, path);
                    break;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    // 100ms、200ms、400ms、800ms 退避，等占用文件的进程松手。
                    System.Threading.Thread.Sleep(100 << (attempt - 1));
                }
                catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                {
                    System.Threading.Thread.Sleep(100 << (attempt - 1));
                }
            }
        }
        catch
        {
            // 写失败时清掉临时文件，不给用户留垃圾；异常本身照常往上抛。
            try { File.Delete(tmp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private void Prune()
    {
        while (_entries.Count > MaxEntries)
        {
            var worst = _entries[0];
            foreach (var e in _entries)
            {
                if (e.UseCount < worst.UseCount ||
                    (e.UseCount == worst.UseCount && e.LastUsed < worst.LastUsed))
                    worst = e;
            }
            _entries.Remove(worst);
        }
    }

    private void MigrateOldHistoryLocked()
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(LegacyHistoryKey);
            if (key is null)
                return;

            var old = new List<string>();
            for (int i = 0; ; i++)
            {
                object? value = key.GetValue(i.ToString());
                if (value is null)
                    break;
                string text = value.ToString() ?? "";
                if (text.Length > 0)
                    old.Add(text);
            }

            long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (string host in old)
            {
                if (_entries.Exists(x => SameServer(x.Host, host)))
                    continue;
                _entries.Add(new HistoryEntry
                {
                    Host = host,
                    Name = host,
                    LastUsed = ts--,
                    UseCount = 1,
                });
            }

            if (_entries.Count > 0)
                SaveLocked();
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[history] 旧版迁移失败：{ex.Message}");
        }
    }

    /// <summary>把「最后使用时间」转成中文相对时间（照搬 humanAgo）。</summary>
    public static string HumanAgo(long lastUsed)
    {
        if (lastUsed <= 0)
            return "从未";

        long diff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - lastUsed;
        if (diff < 60)
            return "刚刚";
        if (diff < 3600)
            return (diff / 60) + " 分钟前";
        if (diff < 86400)
            return (diff / 3600) + " 小时前";
        if (diff < 86400 * 7)
            return (diff / 86400) + " 天前";
        return (diff / (86400 * 7)) + " 周前";
    }

    /// <summary>判断两个服务器地址是否指向同一台机器（照搬 same_server）。</summary>
    public static bool SameServer(string a, string b)
    {
        if (!TryParseHostPort(a, out string ha, out int pa))
            return false;
        if (!TryParseHostPort(b, out string hb, out int pb))
            return false;
        return string.Equals(ha, hb, StringComparison.Ordinal) && pa == pb;
    }

    /// <summary>连接和配置共用的地址检查；历史兼容解析保持不变。</summary>
    public static bool TryParseConnectionAddress(string? input, out string host, out int port)
    {
        host = "";
        port = BasePort;
        if (string.IsNullOrEmpty(input) || input.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            input.IndexOfAny(new[] { '/', '\\', '?', '#', '@' }) >= 0)
            return false;
        if (input[0] == '[')
        {
            int close = input.IndexOf(']');
            if (close <= 1 || !System.Net.IPAddress.TryParse(input[1..close], out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return false;
        }
        else if (input.IndexOfAny(new[] { '[', ']' }) >= 0)
            return false;
        if (!TryParseHostPort(input, out host, out port)) return false;
        // 保留 :1 和 ::5900 这两种本机地址简写，但拒绝畸形 IPv6。
        if (host.Contains(':') && !System.Net.IPAddress.TryParse(host, out _)) return false;
        return !string.IsNullOrEmpty(host);
    }

    /// <summary>
    /// 解析 "host:port" / "[::1]:5900" / "host" 等写法。
    /// 逻辑与 network::getHostAndPort(..., basePort=5900) 一致。
    /// </summary>
    public static bool TryParseHostPort(string? input, out string host, out int port)
    {
        host = "localhost";
        port = BasePort;
        if (input is null)
            return false;

        int len = input.Length;
        int i = 0;
        while (i < len && char.IsWhiteSpace(input[i]))
            i++;

        int hostStart, hostEnd;
        int portStart = -1;

        if (i < len && input[i] == '[')
        {
            // [IPv6]:port 形式
            hostStart = i + 1;
            int close = input.IndexOf(']', hostStart);
            if (close < 0)
                return false;
            hostEnd = close;
            portStart = close + 1;
            if (IsAllSpace(input, portStart))
                portStart = -1;
        }
        else
        {
            hostStart = i;
            int lastColon = input.LastIndexOf(':');
            if (lastColon < i)
            {
                // 没有端口
                hostEnd = len;
                portStart = -1;
            }
            else
            {
                hostEnd = lastColon;
                if (hostEnd > hostStart && input[hostEnd - 1] == ':')
                    hostEnd--; // 末尾 "::" 是隧道写法
                int firstColon = input.IndexOf(':', hostStart);
                if (firstColon != hostEnd)
                {
                    // 多个冒号，按 IPv6 字面量处理，不带端口
                    hostEnd = len;
                    portStart = -1;
                }
                else
                {
                    portStart = firstColon;
                }
            }
        }

        while (hostEnd > hostStart && char.IsWhiteSpace(input[hostEnd - 1]))
            hostEnd--;

        host = hostStart == hostEnd
            ? "localhost"
            : input.Substring(hostStart, hostEnd - hostStart);

        if (portStart < 0)
        {
            port = BasePort;
            return true;
        }

        if (portStart >= len || input[portStart] != ':')
            return false;

        int numStart = portStart + 1;
        if (numStart < len && input[numStart] == ':')
            numStart++; // "::" 隧道语法

        int p = numStart;
        while (p < len && char.IsDigit(input[p]))
            p++;

        int value;
        if (p == numStart)
        {
            // 没有数字：strtol 返回 0，剩余必须是空白
            value = 0;
            if (!IsAllSpace(input, numStart))
                return false;
        }
        else
        {
            if (!int.TryParse(input.AsSpan(numStart, p - numStart), out value))
                return false;
            if (!IsAllSpace(input, p))
                return false;
        }

        if (portStart + 1 >= len || numStart >= len || p == numStart)
            return false;
        if (input[portStart + 1] != ':' && value < 100)
            value += BasePort;
        if (value <= 0 || value > 65535)
            return false;

        port = value;
        return true;
    }

    private static bool IsAllSpace(string s, int start)
    {
        for (int i = start; i < s.Length; i++)
        {
            if (!char.IsWhiteSpace(s[i]))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 状态目录：应用根目录下的 User\（可写则用），否则 %LOCALAPPDATA%\TuPigVNC。
    /// 应用根目录由 <see cref="AppPaths"/> 解析——安装后 exe 在 bin\，
    /// 会正确落到 {app}\User 而不是 bin\User。
    /// </summary>
    private static string ResolveStateDir()
    {
        try
        {
            string userDir = AppPaths.UserDir;
            Directory.CreateDirectory(userDir);

            // 旧版本曾把数据写到 {app}\bin\User（AppPaths 修复前）。
            // 升级后要把它并回 {app}\User，否则用户的连接历史「丢了」——
            // 其实只是还在旧位置。只搬历史文件，不覆盖已有数据。
            MigrateLegacyBinUser(userDir);

            // 探针用唯一名字：多实例同时启动时不会互相删掉对方刚建的文件，
            // 否则其中一个会误判「目录不可写」而把历史写到另一个位置。
            string probe = Path.Combine(userDir, ".write_probe_" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(probe, "");
            }
            finally
            {
                // 必须把 UnauthorizedAccessException 一起接住：权限不足时
                // File.Delete 抛的是它，不是 IOException。漏掉的话异常
                // 会从 finally 冒出去被外层 catch 接住 → 把「可写目录」
                // 误判成「不可写」回退 LocalAppData，同时探针文件永久
                // 残留在安装目录里越积越多。
                try { File.Delete(probe); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return userDir;
        }
        catch
        {
            // 安装目录不可写，回退到用户本地应用数据
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "TuPigVNC");
    }

    /// <summary>
    /// 把旧版本误写到 <c>{app}\bin\User</c> 的整个目录并回 <c>{app}\User</c>。
    ///
    /// 为什么整目录搬而不是只认 history.json：<c>User</c> 里除了历史，
    /// 还可能有配置文件等其它东西。只搬历史会让它们永远留在旧位置，
    /// 用户以为数据丢了。
    ///
    /// 冲突策略：同名文件两边都有时，**新位置为准**（旧文件删掉）——
    /// 新位置是程序当前在用的，旧位置只是历史遗留，不能反过来覆盖。
    /// 全部搬完后删掉整个旧目录。
    ///
    /// 迁移失败静默——锦上添花，不能挡住程序启动。
    /// </summary>
    private static void MigrateLegacyBinUser(string userDir)
    {
        try
        {
            string? root = Path.GetDirectoryName(userDir);
            if (string.IsNullOrEmpty(root)) return;
            string legacyDir = Path.Combine(root, "bin", "User");
            if (string.Equals(
                    Path.GetFullPath(legacyDir).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(userDir).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
                return; // 绿色版 exe 就在根下，没有 bin 层级
            if (!Directory.Exists(legacyDir)) return;

            // 递归搬所有文件；同名以新位置为准，删掉旧份。
            foreach (string legacyFile in Directory.GetFiles(legacyDir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(legacyDir, legacyFile);
                string targetFile = Path.Combine(userDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
                if (File.Exists(targetFile))
                {
                    // 新位置已有：以它为准，旧份是历史遗留，删掉。
                    File.Delete(legacyFile);
                }
                else
                {
                    File.Move(legacyFile, targetFile);
                }
            }

            // 搬空后整个旧目录删掉（老板实机看到 bin\User 还留着）。
            // 递归删：搬完剩下的只可能是空子目录。
            Directory.Delete(legacyDir, recursive: true);
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[history] 旧路径迁移失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 跨进程命名互斥量：串行化多个实例对 history.json 的「读-改-写」。
    /// Windows 互斥量可重入，同一线程重复获取不会死锁。
    /// </summary>
    private sealed class HistoryLock : IDisposable
    {
        private Mutex? _mutex;
        private bool _acquired;

        public HistoryLock()
        {
            try
            {
                _mutex = new Mutex(false, MutexName);
                _acquired = _mutex.WaitOne(TimeSpan.FromSeconds(10));
                if (!_acquired)
                    RunLog.Warn("[history] 等待互斥量超时，将在无锁状态下继续");
            }
            catch (AbandonedMutexException ex)
            {
                // 上个持有者（另一个实例）在写盘中途崩溃，系统把互斥量
                // 判给被遗弃状态并**交给本次调用**——也就是说我们其实
                // 已经拿到了锁。必须把 _acquired 置 true，否则 Dispose
                // 不会 ReleaseMutex，这个「已占用」状态一直挂着：
                // 后续所有实例都走 Abandoned 分支，且本次是在无锁状态下
                // 写盘的，等于互斥量完全失效。
                _acquired = true;
                RunLog.Warn($"[history] 接手上个实例遗留的互斥量：{ex.Message}");
            }
            catch (Exception ex)
            {
                RunLog.Warn($"[history] 获取互斥量失败：{ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_mutex is null)
                return;
            try
            {
                if (_acquired)
                    _mutex.ReleaseMutex();
            }
            catch
            {
                // 忽略释放异常
            }
            _mutex.Dispose();
            _mutex = null;
        }
    }
}
