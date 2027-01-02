using System;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 远端「一次复制」的文本与富格式配对暂存（#48）。
///
/// <para><b>为什么需要它</b>：远端一份剪贴板里，纯文本和富格式
/// （RTF / HTML）走两条不同的路到达，顺序不保证：
/// 纯文本走传统 ServerCutText，富格式走 Apple 私有 pasteboard 回调。
/// 「谁先到谁写」会让后到的纯文本把先到的富格式冲掉——
/// 用户最后拿到的还是纯文本。</para>
///
/// <para><b>不变量（可判定）</b>：
/// <list type="number">
/// <item>一份富格式必须与**同一份**纯文本一起落地——
/// 不允许「用新文本配旧富格式」（那会把上一次复制的格式
/// 贴到这一次的文本上）。</item>
/// <item>取走一次配对后，待配对的富格式必须**清空**——
/// 残留的富格式会被下一次复制误用。</item>
/// <item>富格式先到、纯文本后到 → 两者一起落地；
/// 纯文本先到、富格式后到 → 必须能用**同一份**文本补写富格式，
/// 且补写时用的仍是那份文本（不是后来的新文本）。</item>
/// <item>纯文本尚未落地时到来的富格式必须**等待**，
/// 不得单独落地（否则剪贴板会先出现「只有富格式」的状态）。</item>
/// </list>
/// </para>
///
/// <para><b>边界</b>：本类只管配对，不碰剪贴板本身，
/// 也不管「该不该落地」（失焦保护由调用方决定）。</para>
/// </summary>
internal sealed class RemoteRichPairing
{
    /// <summary>一次复制的富格式字节（RTF / HTML，可空）。</summary>
    internal readonly record struct Rich(byte[]? Rtf, byte[]? Html)
    {
        /// <summary>两种格式都没有时视为「没有富格式」。</summary>
        internal bool IsEmpty => Rtf is null && Html is null;
    }

    /// <summary>
    /// 一次远端到达的处理结果。
    /// </summary>
    /// <param name="Text">要落地的纯文本（null = 这次不用落地文本）。</param>
    /// <param name="Rich">要与该文本一起落地的富格式（null = 纯文本落地）。</param>
    /// <param name="LandRichOnly">
    /// true 表示「文本已经落地过，这次只用富格式补写」——
    /// 调用方要用 <see cref="PendingText"/> 重新写一次。
    /// </param>
    /// </summary>
    internal readonly record struct Result(string? Text, Rich? Rich, bool LandRichOnly);

    private Rich? _pendingRich;
    private string? _lastText;
    private bool _textLanded;
    /// <summary>当前批次的富格式是否已处理（补写过或到达过）。
    /// 用于区分 OnRich 的「本批迟到补写」与「下一批新富格式」（审查 #4）。</summary>
    private bool _richRoundComplete;

    /// <summary>最近一次收到的纯文本（补写富格式时要用它）。</summary>
    internal string? PendingText => _lastText;

    /// <summary>暂存区里是否有等待配对的富格式。</summary>
    internal bool HasPendingRich => _pendingRich is { IsEmpty: false };

    /// <summary>
    /// 远端来了纯文本。
    ///
    /// <para>不变量：若待配对的富格式已就位，文本与它**一起**落地，
    /// 且取走后待配对区必须清空（不变量 1、2）。</para>
    /// </summary>
    internal Result OnText(string text)
    {
        if (text.Length == 0)
        {
            // 空文本代表远端剪贴板被清空，不落地任何东西，
            // 也不该留着上一份富格式等着配对。
            Reset();
            return new Result(null, null, false);
        }
        _lastText = text;
        if (_pendingRich is { IsEmpty: false } rich)
        {
            // 富格式先到：文本与它一起落地，取走后清空待配对区。
            _pendingRich = null;
            _textLanded = true;
            // 【修复（2026-01-02，issue #96）】该批的富格式**已经用掉了**，
            // round 就是完成的，必须置 true。
            //
            // 不变量 1（跨批次不得错配）在两条到达顺序上都要成立：
            //   a) 文本先到 → 下面分支置 _richRoundComplete = false，
            //      留给本批富格式迟到补写（不变量 3）；
            //   b) **富格式先到 → 本分支必须置 true**，否则 round 会停在
            //      上一批的值（初始 false），后续 OpRich 被误判成
            //      「本批迟到补写」，把下一批的富格式补写到上一批的文本上。
            //
            // 044b96d25 只补了 a 那条路径，b 这条漏了。实测最小反例：
            //   R(rtf) -> T("批次二") -> R(rtf)
            // 第三个操作会返回 LandRichOnly=true 并把富格式补到「批次二」上。
            _richRoundComplete = true;
            return new Result(text, rich, false);
        }
        // 文本先到：先落地纯文本。富格式若随后到达，需用**同一份**文本补写
        // （不变量 3），所以这里必须置 _textLanded；round 未完成（该批
        // 富格式还没来过），迟到补写窗口开着。
        _textLanded = true;
        _richRoundComplete = false;
        return new Result(text, null, false);
    }

    /// <summary>
    /// 远端来了富格式。
    ///
    /// <para>不变量：
    /// <list type="number">
    /// <item>纯文本**尚未**落地 → 富格式必须等待配对，不得单独落地
    /// （不变量 4）。</item>
    /// <item>纯文本**已经**落地 → 必须用**同一份**文本补写
    /// （不变量 3），不得与后来的新文本配对（不变量 1）。</item>
    /// </list>
    /// </para>
    /// </summary>
    internal Result OnRich(Rich rich)
    {
        if (rich.IsEmpty) return new Result(null, null, false);
        if (_textLanded && _lastText is { } text)
        {
            // 修复（双子代理审查 #4，2026-12-29）：「文本已落地」分两种
            // 情况，必须区分——
            // a) 本批文本刚落地、富格式迟到 → 补写（不变量 3）；
            // b) 上一批复制早已结束（其富格式已到过或已放弃）→ 新富格式
            //    属于**下一批**复制，若先于它自己的文本到达，必须进暂存
            //    区等待配对，绝不能补写到上一批的旧文本上（不变量 1）。
            // 判据：_richRoundComplete 表示「上一批的富格式已经处理过」。
            // 文本落地时若富格式还没来过，round 未完成——允许迟到补写；
            // 一旦该批富格式补写过/到达过，round 完成，之后新富格式进暂存。
            if (!_richRoundComplete)
            {
                _richRoundComplete = true;
                return new Result(text, rich, true);
            }
        }
        // 文本还没落地（或上一批已结束）：等待配对，与下一批文本一起落地。
        _pendingRich = rich;
        _textLanded = false;   // 新一批开始：旧文本不再参与补写
        _lastText = null;
        return new Result(null, null, false);
    }

    /// <summary>清空暂存区（一次复制结束、或失焦转前台时丢弃）。</summary>
    internal void Reset()
    {
        _pendingRich = null;
        _lastText = null;
        _textLanded = false;
        _richRoundComplete = false;
    }
}
