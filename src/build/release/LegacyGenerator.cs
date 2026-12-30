using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Length != 3)
{
    Console.Error.WriteLine("用法: LegacyGenerator <指纹库> <发布清单> <输出文件>");
    return 2;
}
try
{
    foreach (string path in args)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("路径不能为空");
        if ((File.Exists(path) || Directory.Exists(path)) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"拒绝链接路径: {path}");
    }
    using var fingerprints = JsonDocument.Parse(File.ReadAllText(args[0]));
    using var manifest = JsonDocument.Parse(File.ReadAllText(args[1]));
    if (fingerprints.RootElement.GetProperty("schema").GetString() != "tupigvnc-legacy-fingerprints")
        throw new InvalidDataException("旧文件指纹库格式不符");
    if (manifest.RootElement.GetProperty("schema").GetString() != "tupigvnc-wpf-publish-manifest")
        throw new InvalidDataException("WPF 清单格式不符");
    var shipped = manifest.RootElement.GetProperty("files").EnumerateArray()
        .Select(item => item.GetProperty("path").GetString() ?? throw new InvalidDataException("发布路径为空"))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    var paths = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    int kept = 0;
    foreach (var entry in fingerprints.RootElement.GetProperty("entries").EnumerateArray())
    {
        string path = entry.GetProperty("path").GetString() ?? throw new InvalidDataException("路径为空");
        string sha = entry.GetProperty("sha256").GetString() ?? throw new InvalidDataException("指纹为空");
        string component = entry.GetProperty("component").GetString() ?? throw new InvalidDataException("组件名为空");
        // 不变量：不合规的路径或指纹不得生成删除指令，正在发布的路径不得生成删除指令。
        if (!Regex.IsMatch(path, @"\A(bin|lib)/[A-Za-z0-9_+\-][A-Za-z0-9._+\-]*(/[A-Za-z0-9_+\-][A-Za-z0-9._+\-]*)*\z", RegexOptions.CultureInvariant) ||
            Regex.IsMatch(path, @"(^|/)\.\.?(/|$)|[\\;|]", RegexOptions.CultureInvariant))
            throw new InvalidDataException($"旧文件路径非法: {path}");
        if (Regex.IsMatch(path, @"\A(bin|lib)/(User|logs)(/|$)|\A(bin|lib)/[^/]*\.(log|dat)\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase))
            throw new InvalidDataException($"旧文件清单不得包含用户数据: {path}");
        if (!Regex.IsMatch(sha, @"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException($"旧文件指纹非法: {path}");
        if (shipped.Contains(path)) { kept++; continue; }
        if (!Regex.IsMatch(component, @"\Alegacy-[a-z-]+\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException($"旧文件组件名非法: {component}");
        if (!paths.TryGetValue(path, out var hashes)) paths.Add(path, hashes = []);
        if (!hashes.Contains(sha, StringComparer.Ordinal)) hashes.Add(sha);
    }
    var calls = paths.Select(item => $"  RemoveLegacySatellite('{item.Key.Replace('/', '\\')}', ['{string.Join("', '", item.Value)}'])");
    // 字节级复刻旧 CMake 生成器输出：CRLF 行尾、调用之间空行、行尾无分号。
    string text = $"{{ 由构建自动生成，勿手改。本轮清理 {paths.Count} 项，仍在发布 {kept} 项。 }}\r\nprocedure RemoveLegacyFiles();\r\nbegin\r\n{string.Join("\r\n\r\n", calls)}\r\n\r\nend;\r\n";
    File.WriteAllText(args[2], text, new UTF8Encoding(false));
    Console.WriteLine($"清理 {paths.Count} 项，保留 {kept} 项，SHA256 {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[2]))).ToLowerInvariant()}");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
