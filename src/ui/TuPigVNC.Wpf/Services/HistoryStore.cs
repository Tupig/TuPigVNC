using System.Diagnostics;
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
            Debug.WriteLine($"[history] 读取失败：{ex.Message}");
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
            Debug.WriteLine("[history] 载入失败，跳过保存以免覆盖原文件");
            return false;
        }

        string path = _filePath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var _ = new HistoryLock();
        SaveLocked();
        return true;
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

    public bool Remove(HistoryEntry entry) => _entries.Remove(entry);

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

            // 同目录 move 在 NTFS 上是原子的（覆盖目标）。
            File.Move(tmp, path, overwrite: true);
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
            Debug.WriteLine($"[history] 旧版迁移失败：{ex.Message}");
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
                try { File.Delete(probe); } catch (IOException) { }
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
            Debug.WriteLine($"[history] 旧路径迁移失败：{ex.Message}");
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
                    Debug.WriteLine("[history] 等待互斥量超时，将在无锁状态下继续");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[history] 获取互斥量失败：{ex.Message}");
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
