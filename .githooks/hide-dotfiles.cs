// 把仓库里点开头的文件/目录设成 Windows 隐藏属性。
//
// 由 .githooks/post-checkout 和 post-merge 调用：Git 检出/合并后，新出现的
// .gitignore、.github、.claude 等条目会自动隐藏，资源管理器里不干扰视线。
//
// 为什么是 .cs 而不是 .ps1：项目规则不允许仓库里放 .ps1（执行策略、跨机器
// 签名问题）。.NET 10 起支持文件级 C# 脚本（dotnet run --file xxx.cs），
// 零项目文件、零编译步骤。
//
// 任何失败都必须吞掉——钩子报错会挡住 Git 操作，违反「不得影响提交推送」。

namespace TuPigVNC.GitHooks;

static class Program
{
    static int Main(string[] args)
    {
        try
        {
            // 仓库根由调用方（post-checkout / post-merge）传第一个参数。
            // 不能用 Assembly.Location 或 AppContext.BaseDirectory——dotnet
            // run --file 会把脚本编译到临时目录执行，那些路径都指向 temp。
            var root = args.Length > 0 ? args[0] : Environment.CurrentDirectory;

            if (!Directory.Exists(root))
            {
                return 0;
            }

            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1) 顶层点开头条目。包含 .git 本身也无害（它本来就是隐藏的），
            //    但排除它避免无谓的属性读取。
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(entry);
                if (name.StartsWith('.') && name != ".git")
                {
                    targets.Add(entry);
                }
            }

            // 2) 已跟踪的点开头条目（子目录里的 .gitignore 等）。
            //    刻意用 ls-files 而不是递归枚举：node_modules、tmp
            //    这类未跟踪目录动辄几万个文件，全量递归会让每次 checkout
            //    明显变慢。
            var tracked = RunGit(root, "ls-files", "-z");
            if (!string.IsNullOrEmpty(tracked))
            {
                foreach (var rel in tracked.Split('\0'))
                {
                    if (string.IsNullOrWhiteSpace(rel)) continue;
                    var leaf = Path.GetFileName(rel);
                    if (!leaf.StartsWith('.')) continue;
                    var full = Path.Combine(root, rel.Replace('/', '\\'));
                    if (File.Exists(full) || Directory.Exists(full))
                    {
                        targets.Add(full);
                    }
                }
            }

            // 3) 未跟踪但没被 ignore 的点开头条目。
            //    「没被 ignore」很重要：--exclude-standard 会跳过被忽略的
            //    路径，所以 .claude\ 这类本地目录不会被列进来（它们由
            //    第 1 步的顶层枚举覆盖）。
            //
            //    为什么加这一步：开发者新写一个 .env / .editorconfig.local
            //    之类，提交前不会触发 checkout/merge，钩子也就不会跑——
            //    这些文件会明晃晃躺在资源管理器里。列出来后由调用方
            //    （手动跑或 pre-commit 钩子）设置隐藏。
            var untracked = RunGit(root, "ls-files", "-z --others --exclude-standard");
            if (!string.IsNullOrEmpty(untracked))
            {
                foreach (var rel in untracked.Split('\0'))
                {
                    if (string.IsNullOrWhiteSpace(rel)) continue;
                    var leaf = Path.GetFileName(rel);
                    if (!leaf.StartsWith('.')) continue;
                    var full = Path.Combine(root, rel.Replace('/', '\\'));
                    if (File.Exists(full) || Directory.Exists(full))
                    {
                        targets.Add(full);
                    }
                }
            }

            // 逐条设置。只加 Hidden 位，不动其它属性（ReadOnly 等照旧）。
            foreach (var path in targets.Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.Hidden) == 0)
                    {
                        File.SetAttributes(path, attrs | FileAttributes.Hidden);
                    }
                }
                catch
                {
                    // 单个条目失败不影响其它条目。
                }
            }
        }
        catch
        {
            // 吞掉一切，绝不让钩子影响 Git。
        }
        return 0;
    }

    static string RunGit(string workingDir, string args1, string args2)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git")
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(args1);
            psi.ArgumentList.Add(args2);
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return "";
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            return output;
        }
        catch
        {
            return "";
        }
    }
}
