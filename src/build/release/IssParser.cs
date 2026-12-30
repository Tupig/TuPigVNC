using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Inno Setup .iss 安装脚本解析器（从 InstallerManifest.cmake 迁来的 iss_get /
// unix_glob_match / iss_parse_install_set / iss_parse_icon_targets /
// iss_parse_dirs 五个函数）。
//
// 【不变量】只有能静态判定「装哪些文件、装到哪」的 [Files] 行才会进入结果；
// 任何让文件集合无法静态判定的写法（条件安装、递归子目录、外部文件、
// 跳过不存在的源、带路径的 Excludes）一律报错退出，绝不静默放行。
//
// 用法：IssParser <iss脚本> <变量映射文件> <输出json>
//   变量映射文件：每行 "VARNAME=/abs/path"，还原 {#VARNAME}
//   输出 json：{"pairs":[{"source":"...","target":"..."}],
//               "icons":["..."], "dirs":["..."]}
if (args.Length != 3)
{
    Console.Error.WriteLine("用法: IssParser <iss脚本> <变量映射文件> <输出json>");
    return 2;
}
try
{
    string issPath = args[0];
    if (!File.Exists(issPath)) throw new InvalidDataException($"找不到安装脚本：{issPath}");
    // 变量映射文件可以为空路径（只解析 [Icons]/[Dirs] 时不需要它）。
    var vars = string.IsNullOrEmpty(args[1]) ? new Dictionary<string, string>()
        : LoadVarMap(args[1]);
    string text = Normalize(File.ReadAllText(issPath));
    var lines = StripComments(text).Split('\n');

    // 模式：all（默认，三样都解析）/ icons / dirs。
    // 只取 [Icons]/[Dirs] 时不解析 [Files]——那需要变量映射，
    // 而快捷方式/目录核对根本用不到文件集合，不该被它的前置条件拖累。
    string? mode = Environment.GetEnvironmentVariable("ISS_PARSE_MODE");
    var pairs = mode == "icons" || mode == "dirs"
        ? new List<(string Source, string Target)>()
        : ParseFiles(lines, vars);
    var icons = mode == "dirs" ? new List<string>() : ParseIcons(lines);
    var dirs = mode == "icons" ? new List<string>() : ParseDirs(lines);

    // 手工构造 JSON：反射式序列化在裁剪/AOT 下会报 IL2026/IL3050，
    // 这个工具不需要那种能力，显式建节点最干净。
    var pairArray = new JsonArray();
    foreach (var p in pairs)
        pairArray.Add((JsonNode)new JsonObject
        {
            ["source"] = JsonValue.Create(p.Source),
            ["target"] = JsonValue.Create(p.Target),
        });
    var iconArray = new JsonArray();
    foreach (string i in icons) iconArray.Add((JsonNode)JsonValue.Create(i)!);
    var dirArray = new JsonArray();
    foreach (string d in dirs) dirArray.Add((JsonNode)JsonValue.Create(d)!);
    var root = new JsonObject
    {
        ["pairs"] = pairArray,
        ["icons"] = iconArray,
        ["dirs"] = dirArray,
    };
    File.WriteAllText(args[2], root.ToJsonString(), new UTF8Encoding(false));
    Console.WriteLine($"解析完成：{pairs.Count} 个安装文件，{icons.Count} 个快捷方式目标，{dirs.Count} 个目录");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

// 统一换行 + 去注释。Inno 里行首（可带空白）的 ';' 是注释。
static string Normalize(string text) =>
    text.Replace("\r\n", "\n").Replace("\r", "\n");

static string StripComments(string text) =>
    Regex.Replace(text, @"(?m)^[ \t]*;[^\n]*$", "");

static Dictionary<string, string> LoadVarMap(string path)
{
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (string raw in File.ReadAllLines(path))
    {
        string line = raw.Trim();
        if (line.Length == 0) continue;
        int eq = line.IndexOf('=');
        if (eq <= 0) continue;
        map[line[..eq]] = line[(eq + 1)..].Replace('\\', '/');
    }
    return map;
}

// ---- 参数取值：Key: "value" / Key: value / Key: """value""" ----
//
// 引号外的分号才是参数分隔符；引号内的分号是值的一部分（Windows 路径合法字符）。
// 三引号 """x""" 的语义是值本身带一对引号："x"。
static string IssGet(string line, string key)
{
    foreach (string seg in SplitParams(line))
    {
        string part = seg.Trim();
        if (part.Length == 0) continue;
        int colon = part.IndexOf(':');
        if (colon <= 0) continue;
        if (!part[..colon].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
        string value = part[(colon + 1)..].Trim();
        if (value.Length >= 6 && value.StartsWith("\"\"\"", StringComparison.Ordinal)
            && value.EndsWith("\"\"\"", StringComparison.Ordinal))
            return "\"" + value[3..^3] + "\"";
        if (value.Length >= 2 && value.StartsWith('"') && value.EndsWith('"'))
            return value[1..^1];
        return value;
    }
    return "";
}

static List<string> SplitParams(string line)
{
    var segments = new List<string>();
    var cur = new StringBuilder();
    int i = 0;
    while (i < line.Length)
    {
        char ch = line[i];
        if (ch == '"')
        {
            // 三引号段：整体取出，值语义是内容自带一对引号
            if (i + 2 < line.Length && line[i + 1] == '"' && line[i + 2] == '"')
            {
                int end = line.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                if (end >= 0)
                {
                    cur.Append("\"\"\"").Append(line[(i + 3)..end]).Append("\"\"\"");
                    i = end + 3;
                    continue;
                }
            }
            // 普通引号：把引号内的内容原样收进当前参数（含引号内的分号）
            int close = line.IndexOf('"', i + 1);
            if (close < 0)
            {
                cur.Append(line[i..]);
                i = line.Length;
                continue;
            }
            cur.Append(line[i..(close + 1)]);
            i = close + 1;
            continue;
        }
        if (ch == ';')
        {
            segments.Add(cur.ToString());
            cur.Clear();
            i++;
            continue;
        }
        cur.Append(ch);
        i++;
    }
    segments.Add(cur.ToString());
    return segments;
}

// ---- [Files] 段 ----
static List<(string Source, string Target)> ParseFiles(string[] lines, Dictionary<string, string> vars)
{
    var result = new List<(string, string)>();
    var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    bool inFiles = false;
    foreach (string rawLine in lines)
    {
        if (TrySegment(rawLine, out string segment))
        {
            inFiles = segment == "files";
            continue;
        }
        if (!inFiles) continue;
        string line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith(';')) continue;
        if (!line.StartsWith("Source:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"安装脚本 [Files] 段有无法解析的行：{line}");

        // 改变「装哪些文件」的参数 → 静态核对不了，直接拒绝
        foreach (string bad in new[] { "Tasks", "Components", "Check", "SinceVersion", "UnlessVersion" })
        {
            string v = IssGet(line, bad);
            if (v.Length > 0)
                throw new InvalidDataException($"安装脚本 [Files] 段用了 {bad} 参数，无法静态核对安装载荷：{line}");
        }
        // Flags 里影响文件集合的那几个（名字大小写不敏感，Inno 语义）
        string flags = IssGet(line, "Flags").ToLowerInvariant();
        foreach (string flag in new[] { "recursesubdirs", "dontcopy", "external", "download", "skipifsourcedoesntexist" })
        {
            if (Regex.IsMatch(flags, $"(^| ){Regex.Escape(flag)}( |$)"))
                throw new InvalidDataException($"安装脚本 [Files] 段用了 {flag} 标志，无法静态核对安装载荷：{line}");
        }

        string source = IssGet(line, "Source");
        string destDir = IssGet(line, "DestDir");
        if (source.Length == 0 || destDir.Length == 0)
            throw new InvalidDataException($"安装脚本 [Files] 段的 Source 行缺少 Source 或 DestDir：{line}");
        if (!Regex.IsMatch(destDir, @"^\{app\}[/\\]?"))
            throw new InvalidDataException($"安装脚本 DestDir 必须位于 {{app}} 下，无法与载荷清单对应：{line}");
        string destRel = NormalizeRel(Regex.Replace(destDir, @"^\{app\}", ""));
        string destName = IssGet(line, "DestName");

        bool isDir = false;
        var m = Regex.Match(source, @"^\{#([A-Za-z0-9_]+)\}$");
        if (m.Success)
        {
            string name = m.Groups[1].Value;
            if (!vars.TryGetValue(name, out string? vpath) || string.IsNullOrEmpty(vpath))
                throw new InvalidDataException($"安装脚本引用了未登记的路径变量 {{#{name}}}：{line}");
            source = vpath;
        }
        else
        {
            source = source.Replace('\\', '/');
            if (!Regex.IsMatch(source, @"^[A-Za-z]:"))
                throw new InvalidDataException($"安装脚本的 Source 不是绝对路径：{line}");
            if (source.IndexOfAny(new[] { '*', '?' }) >= 0) isDir = true;
        }

        if (isDir)
        {
            string srcDir = Path.GetDirectoryName(source.Replace('/', Path.DirectorySeparatorChar))?.Replace('\\', '/') ?? "";
            string pattern = Path.GetFileName(source);
            if (!Directory.Exists(srcDir))
                throw new InvalidDataException($"安装脚本的 Source 目录不存在：{srcDir}");
            // Source 的通配符不跨目录分隔符：只取本层文件
            var found = Directory.EnumerateFiles(srcDir)
                .Select(Path.GetFileName).Where(n => n is not null).Cast<string>()
                .Where(n => UnixGlobMatch(pattern, n))
                .OrderBy(n => n, StringComparer.Ordinal).ToList();
            var excludes = IssGet(line, "Excludes");
            var patterns = excludes.Length == 0
                ? new List<string>()
                : excludes.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            foreach (string pat in patterns)
                if (pat.IndexOfAny(new[] { '/', '\\' }) >= 0)
                    throw new InvalidDataException($"安装脚本的 Excludes 用了带路径的模式，静态核对不支持：{pat}");
            foreach (string rel in found)
            {
                if (patterns.Any(p => UnixGlobMatch(p, rel))) continue;
                string target = destName.Length == 0 ? rel : destName;
                if (destRel.Length > 0) target = destRel + "/" + target;
                Add(target, srcDir + "/" + rel);
            }
        }
        else
        {
            if (!File.Exists(source))
                throw new InvalidDataException($"安装脚本引用的文件不存在：{source}");
            string target = destName.Length == 0 ? Path.GetFileName(source) : destName;
            if (destRel.Length > 0) target = destRel + "/" + target;
            Add(target, source);
        }

        void Add(string target, string src)
        {
            if (!seenTargets.Add(target))
                throw new InvalidDataException($"安装脚本有两个条目装到同一路径：{target}");
            result.Add((src, target));
        }
    }
    return result;
}

static string NormalizeRel(string value)
{
    string rel = Regex.Replace(value, @"^[/\\]", "").Replace('\\', '/');
    return rel;
}

// ---- [Icons] 段：收集指向 {app} 下的目标 ----
static List<string> ParseIcons(string[] lines)
{
    var targets = new List<string>();
    bool inIcons = false;
    foreach (string rawLine in lines)
    {
        if (TrySegment(rawLine, out string segment)) { inIcons = segment == "icons"; continue; }
        if (!inIcons) continue;
        string line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith(';')) continue;
        if (!line.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"安装脚本 [Icons] 段有无法解析的行：{line}");
        string fname = IssGet(line, "Filename");
        if (fname.Length == 0)
            throw new InvalidDataException($"安装脚本 [Icons] 段的 Name 行缺少 Filename：{line}");
        string ifname = IssGet(line, "IconFilename");
        foreach (string cand in new[] { fname, ifname })
        {
            if (cand.Length == 0) continue;
            // 只核对 {app} 下的产品文件；{sys}/{uninstallexe}/URL 不归 [Files] 管
            if (!cand.StartsWith("{app}", StringComparison.OrdinalIgnoreCase)) continue;
            targets.Add(NormalizeRel(cand["{app}".Length..]));
        }
    }
    return targets;
}

// ---- [Dirs] 段：收集 {app} 下创建的目录 ----
//
// 【为什么需要】判断快捷方式指向的是文件还是文件夹，不能靠「有没有扩展名」猜：
// {app}\bin\Missing（无扩展名的文件）会被当文件夹漏检；
// {app}\folder.name（带点的文件夹）会被当文件误拦。Inno 的文件夹由 [Dirs] 创建。
static List<string> ParseDirs(string[] lines)
{
    var dirs = new List<string>();
    bool inDirs = false;
    foreach (string rawLine in lines)
    {
        if (TrySegment(rawLine, out string segment)) { inDirs = segment == "dirs"; continue; }
        if (!inDirs) continue;
        string line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith(';')) continue;
        if (!line.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"安装脚本 [Dirs] 段有无法解析的行：{line}");
        string dname = IssGet(line, "Name");
        if (dname.Length == 0)
            throw new InvalidDataException($"安装脚本 [Dirs] 段的 Name 行缺少 Name：{line}");
        if (!dname.StartsWith("{app}", StringComparison.OrdinalIgnoreCase)) continue;
        dirs.Add(NormalizeRel(dname["{app}".Length..]));
    }
    return dirs;
}

// 段名大小写不敏感：ISCC 接受 [files]/[icons]/[dirs] 小写并照常安装，
// 只认大写会漏掉整个段 → 算出的集合偏小 → 静态核对给出错误的「一致」结论。
static bool TrySegment(string line, out string lowerName)
{
    var m = Regex.Match(line, @"^\[([A-Za-z]+)\]");
    lowerName = m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
    return m.Success;
}

// Inno 的 Excludes 用 Unix 风格通配：点号始终有意义（*.* 不匹配无扩展名文件），
// 所以不能用 Windows 通配语义。
static bool UnixGlobMatch(string pattern, string text)
{
    var sb = new StringBuilder();
    foreach (char ch in pattern.ToLowerInvariant())
    {
        sb.Append(ch switch
        {
            '?' => ".",
            '*' => ".*",
            _ => Regex.Escape(ch.ToString()),
        });
    }
    return Regex.IsMatch(text.ToLowerInvariant(), "^" + sb + "$");
}
