using System;
using System.IO;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 应用设置的持久化：把「设置」页的改动存到用户数据目录，
/// 下次启动自动读回。
///
/// <para><b>为什么需要（#68 补修）</b>：设置页的「应用」此前只改了内存里的
/// <see cref="VncConfiguration"/>，**从不落盘**；而启动时也没有从任何文件
/// 读回（只有命令行 <c>-config</c> 指定文件时才加载）。结果：用户改完设置
/// 关掉程序，重启后全部回到默认值——「保存了但没生效」。
///
/// <para><b>存哪</b>：<see cref="UserDataDir.Resolved"/>（安装目录的
/// <c>User\</c>，不可写时回退 <c>%LOCALAPPDATA%\TuPigVNC</c>）——
/// 与凭据、连接历史同一套解析，安装升级不丢、卸载可保留。
/// 绝不写 <c>%LOCALAPPDATA%\.vnc\</c> 之类的目录：那是 TigerVNC 客户端的
/// 约定位置，我们和它不是同一个程序，占用同一个文件会让两边互相覆盖。
///
/// <para><b>不变量（可判定）</b>：
/// <list type="number">
/// <item>保存成功后，文件内容必须等于当前内存配置（<c>Serialize()</c>）——
/// 落盘的不是「另算一份」，避免两处逻辑漂移。</item>
/// <item>加载失败（文件不存在/损坏）<b>绝不影响启动</b>：返回空配置，
/// 程序照常起来，用户还能重新设置。只记日志，不抛异常。</item>
/// <item>保存失败<b>不静默</b>：调用方必须能把失败告诉用户
/// （「设置没存上，重启会丢」），否则用户以为存好了。</item>
/// </list>
///
/// <para><b>边界</b>：本类只管「设置」这一份配置。命令行
/// <c>-config</c> 指定的是「连接配置」（含服务器地址），那是另一份文件，
/// 由 <see cref="VncConfiguration"/> 自己负责，不与本类混用。
/// </para>
/// </summary>
internal static class SettingsStore
{
    /// <summary>设置文件名（放在用户数据目录下）。</summary>
    public const string FileName = "settings.tigervnc";

    /// <summary>设置文件的完整路径。</summary>
    public static string FilePath => Path.Combine(UserDataDir.Resolved, FileName);

    /// <summary>
    /// 读回上次保存的设置。文件不存在或损坏时返回<b>空配置</b>，
    /// 不抛异常——设置读不出来不该让程序起不来。
    /// </summary>
    public static VncConfiguration Load()
    {
        try
        {
            string path = FilePath;
            if (!File.Exists(path)) return VncConfiguration.Create();
            return VncConfiguration.Load(path);
        }
        catch (Exception ex)
        {
            // 文件损坏/被占用：照常启动，只是设置回到默认。
            // 用户还能重新设置，不值得为此拒绝启动。
            RunLog.Warn("[settings] 读取设置失败，使用默认设置：" + ex.GetType().Name);
            return VncConfiguration.Create();
        }
    }

    /// <summary>
    /// 保存当前设置到磁盘。
    /// </summary>
    /// <exception cref="IOException">写入失败（磁盘满、目录不可写等）。</exception>
    public static void Save(VncConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string dir = UserDataDir.Resolved;
        Directory.CreateDirectory(dir);
        configuration.Save(Path.Combine(dir, FileName));
    }
}
