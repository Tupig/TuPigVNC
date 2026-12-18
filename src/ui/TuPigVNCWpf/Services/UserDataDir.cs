using System;
using System.IO;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 用户数据目录（<c>User\</c>）的**唯一**解析入口：安装目录可写就用它，
/// 不可写回退 <c>%LOCALAPPDATA%\TuPigVNC</c>。
///
/// 为什么必须集中：<see cref="HistoryStore"/> 和 <see cref="CredentialStore"/>
/// 曾经各写一份解析逻辑——历史记录有试写探测 + 回退，凭据却写死
/// <c>{app}\User</c>。后果是普通用户装在 <c>C:\Program Files\</c> 时：
/// 连接历史**能存**（回退到 LocalAppData），「记住密码」**必然失败**
/// （<c>Directory.CreateDirectory</c> 抛 UnauthorizedAccessException），
/// 而且用户看不到任何「为什么」。
///
/// 为什么放这里而不是塞进 <see cref="AppPaths"/>：<c>AppPaths</c> 是**纯路径
/// 计算**（<c>RootDir</c>/<c>LogDir</c>/<c>UserDir</c> 都不碰文件系统），
/// 调用方能在任何上下文里安全调用。塞试写探测进去会让它从「算路径」变成
/// 「访问文件系统」——一个 getter 突然可能抛异常、可能做 IO，是坏的惊喜。
/// </summary>
internal static class UserDataDir
{
    /// <summary>解析缓存与测试注入共用一把锁（解析只在首次调用时做一次）。</summary>
    private static readonly object Gate = new();

    /// <summary>解析结果；null 表示还没算过。</summary>
    private static string? _resolved;

    /// <summary>解析时是否走了「回退 LocalAppData」分支。</summary>
    private static bool _isFallback;

    /// <summary>测试注入的「安装目录」；null 表示走 <see cref="AppPaths.UserDir"/>。</summary>
    private static string? _installDirOverride;

    /// <summary>
    /// 测试注入的「回退目标」；null 表示走真实的
    /// <c>%LOCALAPPDATA%\TuPigVNC</c>。
    ///
    /// 为什么必须有：生产回退目标在**项目外**（宿主用户真实的凭据目录）。
    /// 测试若逼出回退分支再调 <c>CredentialStore.Save()</c>，就会往
    /// <c>C:\Users\&lt;user&gt;\AppData\Local\TuPigVNC\credentials.json</c>
    /// 写——那是越界操作，和当初 6 处 <c>Path.GetTempPath()</c> 同类问题。
    /// </summary>
    private static string? _fallbackDirOverride;

    /// <summary>
    /// 可写的用户数据目录。
    ///
    /// **进程生命周期内只解析一次**：<see cref="CredentialStore"/> 的
    /// Save / Load / Forget 每次都会读它，每次都跑试写探针既慢、又会在
    /// 磁盘满/杀毒扫描时给出飘忽不定的结果（第一次可写、第二次不可写，
    /// 数据就分裂到两个目录了）。目录可用性在进程生命周期内基本不变，
    /// 真要变（用户中途改 ACL）重启一次即可。
    /// </summary>
    public static string Resolved
    {
        get
        {
            lock (Gate)
            {
                return _resolved ??= Resolve();
            }
        }
    }

    /// <summary>
    /// 当前是否走到了回退目录。
    ///
    /// 调用方需要它来做「只在安装目录下才有意义」的事——比如
    /// <see cref="HistoryStore"/> 的 <c>bin\User</c> 旧路径迁移：回退到
    /// LocalAppData 时根本没有 <c>bin</c> 层级，去搬一个不存在的目录纯属
    /// 白跑（虽然 <c>Directory.Exists</c> 会兜住，但语义要写清楚）。
    /// </summary>
    public static bool IsFallback
    {
        get
        {
            lock (Gate)
            {
                _ = _resolved ??= Resolve();
                return _isFallback;
            }
        }
    }

    private static string Resolve()
    {
        try
        {
            // 测试注入优先：允许把「安装目录」换成一个确定不可写的路径。
            string userDir = _installDirOverride ?? AppPaths.UserDir;
            Directory.CreateDirectory(userDir);

            // 探针用**唯一**名字：多实例同时启动时不会互相删掉对方刚建的
            // 文件，否则其中一个会误判「目录不可写」而把数据写到另一个位置。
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
            _isFallback = false;
            return userDir;
        }
        // 只接「目录真的不可用」这一类：
        //   · IOException              —— 路径是文件、磁盘不可用、卷被卸载；
        //   · UnauthorizedAccessException —— Program Files 下普通权限（最常见）。
        // 其它异常（OutOfMemory、StackOverflow 等）必须往上抛：静默回退会让
        // 「配置跑到别处去了」难以排查，且掩盖真实故障。
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 安装目录不可写（Program Files 下普通权限、只读介质等），
            // 回退到当前用户必然可写的位置。记一条日志，方便用户排查
            // 「我的配置跑哪去了」。
            RunLog.Warn($"[userdir] 安装目录不可写，回退 LocalAppData：{ex.GetType().Name}");
        }

        _isFallback = true;

        // 测试注入优先：允许把回退目标换到项目内临时目录，
        // 否则测试会写进宿主真实的 %LOCALAPPDATA%\TuPigVNC（越界）。
        if (_fallbackDirOverride is not null)
            return _fallbackDirOverride;

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "TuPigVNC");
    }

    /// <summary>
    /// 仅供测试：把「安装目录」换成一个指定路径，并清掉解析缓存。
    /// 传 null / 空串恢复生产行为。
    ///
    /// 为什么需要：测试不能改宿主真实目录的权限（越界），也不能让测试
    /// 真的往 <c>%LOCALAPPDATA%</c> 写。要测「不可写 → 回退」，
    /// 得能把安装目录换成一个**确定不可写**的路径——最简单的是指向
    /// 一个**已存在的文件**（<c>Directory.CreateDirectory</c> 会抛
    /// IOException），不用碰 ACL。
    /// </summary>
    internal static void SetInstallDirForTest(string? dir)
    {
        lock (Gate)
        {
            _installDirOverride = string.IsNullOrEmpty(dir) ? null : dir;
            _resolved = null; // 让下次 Resolved 重新解析
        }
    }

    /// <summary>
    /// 仅供测试：把「回退目标」换成项目内目录，并清掉解析缓存。
    /// 传 null / 空串恢复生产行为（真实 <c>%LOCALAPPDATA%\TuPigVNC</c>）。
    ///
    /// 为什么必须能换：生产回退目标在项目外。测试逼出回退分支后再读写
    /// 凭据，就会污染宿主真实的 <c>credentials.json</c>——哪怕最后
    /// <c>Forget</c> 清了记录，文件本身也被创建/改动了。注入后测试
    /// 完全不碰宿主。
    ///
    /// 一般与 <see cref="SetInstallDirForTest"/> 成对使用：
    /// 前者把安装目录指向一个文件（触发回退），后者把回退目标指到项目内。
    /// </summary>
    internal static void SetFallbackDirForTest(string? dir)
    {
        lock (Gate)
        {
            _fallbackDirOverride = string.IsNullOrEmpty(dir) ? null : dir;
            _resolved = null;
        }
    }
}
