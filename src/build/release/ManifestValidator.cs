using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// 安装载荷清单生成器 + 双向核对（从 InstallerManifest.cmake 的 validate 阶段迁来）。
//
// 【不变量】安装器**实际会拷贝**的文件集合，与清单登记的路径集合必须完全相等；
// 每个条目的源文件大小/哈希，必须与清单记录一致。任何一条不满足就整体失败。
//
// 三层核对：
//   1. WPF 清单（WpfManifest.json）登记的每个文件，发布目录里必须存在且大小哈希一致；
//      反过来，发布目录里采集到的文件集合必须与清单集合完全相等。
//   2. 方向 A（脚本 → 清单）：.iss 会装的每个文件，清单里必须登记。
//   3. 方向 B（清单 → 脚本）：清单里每个必装项，.iss 必须真的会装。
//   4. 方向 C：[Icons] 指向的 {app} 文件，必须由 [Files] 装或 [Dirs] 创建。
//   5. 内容核对：两侧按目标路径排序后一一对应，源文件大小/哈希必须与清单记录一致。
//
// 用法：ManifestValidator <参数文件> <输出 json>
//   参数文件：每行 "KEY=value"
using System.Text.RegularExpressions;

if (args.Length != 2)
{
    Console.Error.WriteLine("用法: ManifestValidator <参数文件> <输出json>");
    return 2;
}
try
{
    var opt = LoadOptions(args[0]);
    string publishDir = Need(opt, "PUBLISH_DIR");
    string appVersion = Need(opt, "APP_VERSION");
    string serverExe = Need(opt, "SERVER_EXE");
    string hooksDll = Need(opt, "HOOKS_DLL");
    string vncConfigExe = Need(opt, "VNCCONFIG_EXE");
    string readmeFile = Need(opt, "README_FILE");
    string licenceFile = Need(opt, "LICENCE_FILE");
    string issScript = Need(opt, "ISS_SCRIPT");
    string parserJson = Need(opt, "ISS_PARSE_JSON");

    // ---- 1. WPF 清单 ----
    string manifestPath = Path.Combine(publishDir, "WpfManifest.json");
    RejectLink(manifestPath);
    if (!File.Exists(manifestPath))
        throw new InvalidDataException($"缺少或链接清单: {manifestPath}");
    using var wpf = JsonDocument.Parse(File.ReadAllText(manifestPath));
    var root = wpf.RootElement;
    if (root.GetProperty("schema").GetString() != "tupigvnc-wpf-publish-manifest"
        || root.GetProperty("scope").GetString() != "wpf-only"
        || root.GetProperty("appVersion").GetString() != appVersion
        || root.GetProperty("fileCount").GetInt32() != root.GetProperty("files").GetArrayLength()
        || root.GetProperty("files").GetArrayLength() < 1)
        throw new InvalidDataException("WPF 清单格式、版本或数量不符");

    var records = new List<Record>();
    var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var item in root.GetProperty("files").EnumerateArray())
    {
        string path = item.GetProperty("path").GetString() ?? throw new InvalidDataException("清单路径为空");
        long size = item.GetProperty("size").GetInt64();
        string hash = item.GetProperty("sha256").GetString() ?? throw new InvalidDataException("清单哈希为空");
        // 路径必须落在四个已知目录之一，且不能跳转、不能含反斜杠或分号
        if (!Regex.IsMatch(path, @"^(bin/[^/]+|bin/zh-Hans/[^/]+\.resources\.dll|bin/runtime/[^/]+|lib/[^/]+\.dll)$")
            || Regex.IsMatch(path, @"(^|/)\.\.?(/|$)|[\\;]"))
            throw new InvalidDataException($"清单路径非法: {path}");
        if (!expected.Add(path))
            throw new InvalidDataException($"清单路径重复: {path}");
        string full = Path.Combine(publishDir, path);
        RejectLink(full);
        if (!File.Exists(full)) throw new InvalidDataException($"清单文件缺失或是链接: {path}");
        var info = new FileInfo(full);
        string realHash = Sha256(full);
        if (info.Length != size || !realHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"清单大小或哈希不符: {path}");
        records.Add(new Record("wpf", path, info.Length, realHash, 0));
    }

    // 发布目录里实际采集到的文件集合，必须与清单集合完全相等
    var actual = new List<string>();
    foreach (var (dir, pattern) in new[]
    {
        ("bin", "*"), ("bin/zh-Hans", "*.resources.dll"), ("bin/runtime", "*"), ("lib", "*.dll"),
    })
    {
        string fullDir = Path.Combine(publishDir, dir);
        if (!Directory.Exists(fullDir)) continue;
        foreach (string f in Directory.EnumerateFiles(fullDir, pattern))
            actual.Add(Path.GetRelativePath(publishDir, f).Replace('\\', '/'));
    }
    actual = actual
        .Where(p => !Regex.IsMatch(p, @"^bin/([^/]*\.pdb|TuPigVNCServer\.exe|wm_hooks\.dll)$"))
        .OrderBy(p => p, StringComparer.Ordinal).ToList();
    if (!expected.OrderBy(p => p, StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal))
        throw new InvalidDataException("WPF 清单与安装器采集文件集合不一致");

    // ---- 2. 额外安装项 ----
    AddExtra(serverExe, "bin/TuPigVNCServer.exe", "server");
    AddExtra(hooksDll, "bin/wm_hooks.dll", "server");
    AddExtra(vncConfigExe, "bin/vncconfig.exe", "server");
    AddExtra(readmeFile, "README.rst", "documentation");
    AddExtra(licenceFile, "LICENCE.TXT", "documentation");

    // ---- 3. 读 .iss 解析结果 ----
    using var parsed = JsonDocument.Parse(File.ReadAllText(parserJson));
    var pairs = parsed.RootElement.GetProperty("pairs").EnumerateArray()
        .Select(e => (Src: e.GetProperty("source").GetString()!,
                      Dst: e.GetProperty("target").GetString()!))
        .ToList();
    if (pairs.Count == 0)
        throw new InvalidDataException("安装脚本 [Files] 段解析不出任何文件，核对失效");
    var icons = parsed.RootElement.GetProperty("icons").EnumerateArray()
        .Select(e => e.GetString()!).ToList();
    var dirs = parsed.RootElement.GetProperty("dirs").EnumerateArray()
        .Select(e => e.GetString()!).ToList();

    // 脚本侧：目标路径去重（不区分大小写，Windows 语义）
    var issTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var (_, dst) in pairs)
        if (!issTargets.Add(dst))
            throw new InvalidDataException($"安装脚本有两个条目装到同一路径：{dst}");

    // ---- 4. 方向 A：脚本会装的，清单必须登记 ----
    var manifestPaths = records.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
    foreach (string dst in issTargets)
        if (!manifestPaths.Contains(dst))
            throw new InvalidDataException(
                $"安装脚本与载荷清单不一致：脚本会安装 {dst}，但清单里没有登记 —— CI 的安装目录校验会把它误判成多余文件");

    // ---- 5. 方向 B：清单必装项，脚本必须真的会装 ----
    foreach (var rec in records.Where(r => r.Optional == 0))
        if (!issTargets.Contains(rec.Path))
            throw new InvalidDataException(
                $"安装脚本与载荷清单不一致：{rec.Path} 在清单里是必装项，但安装脚本不会安装它 —— 会装不上");

    // ---- 6. 方向 C：快捷方式指向的 {app} 文件必须存在 ----
    var dirSet = dirs.Select(d => d.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
    foreach (string icon in icons)
    {
        string lower = icon.ToLowerInvariant();
        // 判据是「在 [Files] 或 [Dirs] 里」，不是靠扩展名猜：
        // 无扩展名的文件会被漏检，带点的文件夹会被误拦。
        if (dirSet.Contains(lower)) continue;
        if (issTargets.Contains(icon)) continue;
        throw new InvalidDataException(
            $"安装脚本不一致：开始菜单入口指向 {icon}，但 [Files] 段不会安装它、[Dirs] 段也不会创建它 —— 快捷方式会指向不存在的文件");
    }

    // ---- 7. 内容核对：按目标路径排序后一一配对 ----
    if (records.Count != issTargets.Count)
        throw new InvalidDataException($"安装载荷数量对不上：清单 {records.Count} 项，安装脚本 {issTargets.Count} 项");
    var sortedRecords = records.OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
    var sortedPairs = pairs.OrderBy(p => p.Dst, StringComparer.OrdinalIgnoreCase).ToList();
    for (int i = 0; i < sortedRecords.Count; i++)
    {
        var rec = sortedRecords[i];
        var pair = sortedPairs[i];
        if (!rec.Path.Equals(pair.Dst, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"安装载荷与清单记录错位：清单 {rec.Path}，脚本 {pair.Dst}");
        var info = new FileInfo(pair.Src);
        if (!info.Exists)
            throw new InvalidDataException($"安装源文件不存在：{pair.Src}");
        string actualHash = Sha256(pair.Src);
        if (info.Length != rec.Size || !actualHash.Equals(rec.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"安装载荷与清单记录不一致：{pair.Dst}（源 {pair.Src}）大小/哈希与清单不符");
    }

    // ---- 8. 输出 JSON ----
    var files = new JsonArray();
    foreach (var r in records)
        files.Add((JsonNode)new JsonObject
        {
            ["component"] = JsonValue.Create(r.Component),
            ["optional"] = JsonValue.Create(r.Optional),
            ["path"] = JsonValue.Create(r.Path),
            ["size"] = JsonValue.Create(r.Size),
            ["sha256"] = JsonValue.Create(r.Sha256),
        });
    var doc = new JsonObject
    {
        ["schema"] = JsonValue.Create("tupigvnc-installer-payload-manifest"),
        ["schemaVersion"] = JsonValue.Create(1),
        ["appVersion"] = JsonValue.Create(appVersion),
        ["scope"] = JsonValue.Create("installer-file-inputs"),
        ["files"] = files,
    };
    File.WriteAllText(args[1], FormatManifest(doc.ToJsonString()), new UTF8Encoding(false));
    Console.WriteLine($"安装载荷清单: {records.Count} 项");
    return 0;

    void AddExtra(string source, string path, string component)
    {
        RejectLink(source);
        if (!File.Exists(source)) throw new InvalidDataException($"安装输入缺失或是链接: {source}");
        if (!Path.GetFileName(source).Equals(Path.GetFileName(path), StringComparison.Ordinal))
            throw new InvalidDataException($"安装输入文件名不符: {Path.GetFileName(source)}，期望 {Path.GetFileName(path)}");
        if (expected.Contains(path)) throw new InvalidDataException($"安装目标路径重复: {path}");
        expected.Add(path);
        var info = new FileInfo(source);
        // optional=0：被控端是强制安装，标成可选会让 CI 放过真正的漏装。
        records.Add(new Record(component, path, info.Length, Sha256(source), 0));
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static Dictionary<string, string> LoadOptions(string path)
{
    var map = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (string raw in File.ReadAllLines(path))
    {
        if (raw.Length == 0) continue;
        int eq = raw.IndexOf('=');
        if (eq <= 0) continue;
        map[raw[..eq]] = raw[(eq + 1)..];
    }
    return map;
}

static string Need(Dictionary<string, string> opt, string key) =>
    opt.TryGetValue(key, out string? v) && v.Length > 0 ? v : throw new InvalidDataException($"缺少参数 {key}");

static void RejectLink(string path)
{
    if (!File.Exists(path) && !Directory.Exists(path)) return;
    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        throw new InvalidDataException($"拒绝链接路径: {path}");
}

static string Sha256(string path) =>
    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

// 输出格式与旧 CMake 版逐字节一致：2 空格缩进、files 数组每项一行、CRLF 行尾。
static string FormatManifest(string compactJson)
{
    using var doc = JsonDocument.Parse(compactJson);
    var root = doc.RootElement;
    var sb = new StringBuilder();
    sb.Append("{\r\n");
    sb.Append("  \"schema\": ").Append(Quote(root.GetProperty("schema").GetString()!)).Append(",\r\n");
    sb.Append("  \"schemaVersion\": ").Append(root.GetProperty("schemaVersion").GetInt32()).Append(",\r\n");
    sb.Append("  \"appVersion\": ").Append(Quote(root.GetProperty("appVersion").GetString()!)).Append(",\r\n");
    sb.Append("  \"scope\": ").Append(Quote(root.GetProperty("scope").GetString()!)).Append(",\r\n");
    sb.Append("  \"files\": [\r\n");
    var items = root.GetProperty("files").EnumerateArray().ToList();
    for (int i = 0; i < items.Count; i++)
    {
        var f = items[i];
        sb.Append("    {");
        sb.Append("\"component\":").Append(Quote(f.GetProperty("component").GetString()!)).Append(',');
        sb.Append("\"optional\":").Append(f.GetProperty("optional").GetInt32()).Append(',');
        sb.Append("\"path\":").Append(Quote(f.GetProperty("path").GetString()!)).Append(',');
        sb.Append("\"size\":").Append(f.GetProperty("size").GetInt64()).Append(',');
        sb.Append("\"sha256\":").Append(Quote(f.GetProperty("sha256").GetString()!));
        sb.Append('}');
        if (i < items.Count - 1) sb.Append(',');
        sb.Append("\r\n");
    }
    sb.Append("  ]\r\n");
    sb.Append("}\r\n");
    return sb.ToString();
}

static string Quote(string value)
{
    var sb = new StringBuilder("\"");
    foreach (char ch in value)
    {
        sb.Append(ch switch
        {
            '\\' => "\\\\",
            '"' => "\\\"",
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            _ => ch.ToString(),
        });
    }
    return sb.Append('"').ToString();
}

sealed record Record(string Component, string Path, long Size, string Sha256, int Optional);
