using System;
using System.Collections.Generic;

namespace TuPigVNC.Wpf.Services
{
    /// <summary>
    /// 滚轮幅度放大器（智能加速）。
    ///
    /// 背景：对端 macOS 屏幕共享对一格滚轮（RFB 按下+松开一对）的响应
    /// 幅度小于 Windows 本地（本地一格 = WheelScrollLines=3 行）。
    /// 业界同问题：RustDesk #13519，修法 PR #11680 客户端乘数（2.5 倍）。
    /// 用户拍板（2026-12-28）：智能加速——普通格按乘数放大 + 快速连滚追加加速。
    ///
    /// <para>不变量（属性测试 loopzoom-prop，变异验证覆盖）：</para>
    /// <para>1. 任意 Delta 序列下，发出的总格数 = Σ放大格数（按乘数与加速
    /// 状态计算），**不丢格、不变向**——放大是「一格变 N 格」，不是「吃掉一格」。</para>
    /// <para>2. 放大格数下界 ≥1：任何输入（含 Delta=±30 微格）至少发 1 格，
    /// 与旧行为 Max(1, ...) 兼容。</para>
    /// <para>3. 加速只追加、不叠加爆量：速率档上限 MaxBoost=2（即最多
    /// 乘数×(1+2)），连滚停顿（>QuietMs）后回落到基础乘数。</para>
    /// <para>4. 方向翻转立即生效：反向滚动时加速状态清零（换方向的用户
    /// 预期是回到基础速度，不带着上次的加速冲过头）。</para>
    /// <para>5. 幅度守恒（2026-12-29 修）：产出格数必须随 |Delta| 线性——
    /// Delta=240 的产出 = 2 × Delta=120 的产出（合并事件不许被吞幅度）。</para>
    /// </summary>
    internal sealed class WheelAmplifier
    {
        /// <summary>基础乘数（1~5）。默认 3 = 对齐 Windows 本地一格 3 行。</summary>
        private readonly int _multiplier;
        /// <summary>判定「快速连滚」的窗口：窗口内事件数达到阈值则追加加速。</summary>
        private const int BoostWindowMs = 200;
        private const int BoostThresholdEvents = 4;
        /// <summary>加速档上限（追加倍数增量）。</summary>
        public const int MaxBoost = 2;
        /// <summary>
        /// 单次滚轮事件最多放大的格数（issue #95）。
        /// 不变量 7：任意 int delta 的产出格数都不得超过这个值。
        /// 来历：delta=int.MaxValue 时按原始公式会产出 53,686,091 格，
        /// 调用点随后循环发 5000 万次 pointer 事件 → 界面卡死。
        /// 10 格已远超真实物理滚轮一次事件的合理范围（触控板快速滑动
        /// 一般合并 2~5 格），钳制后最坏情况仍是有限次可响应的事件。
        /// </summary>
        public const int MaxNotchesPerEvent = 10;
        /// <summary>静默判定：距上次滚动超过该毫秒数视为「重新开始」，加速清零。</summary>
        private const int QuietMs = 400;

        private long _lastTickMs = -1;
        private readonly Queue<long> _recentTicks = new();
        private int _boost;          // 0..MaxBoost
        private int _lastDirection;  // 1 上 / -1 下 / 0 无

        public WheelAmplifier(int multiplier = 3)
        {
            // 乘数边界：0 或负数会把「放大」变「吞格」（违反不变量 1），
            // 超过 5 是配置错误（一格滚 15 行没法用），都钳回安全值。
            _multiplier = multiplier is >= 1 and <= 5 ? multiplier : 3;
        }

        /// <summary>当前加速档（诊断/测试用）。</summary>
        public int BoostLevel => _boost;

        /// <summary>
        /// 输入一次 WPF 滚轮事件（Delta 120/格），返回要发给远端的格数
        /// （正数=向上 N 格，负数=向下 N 格；0 不会出现——见不变量 2）。
        /// </summary>
        public int Amplify(int delta)
        {
            if (delta == 0)
                return 1;   // 防御：不产生 0 格（0 格 = 事件凭空消失）

            int direction = delta > 0 ? 1 : -1;
            long now = Environment.TickCount64;

            // 修复（双子代理审查 #5，2026-12-29）：Delta 是「幅度」，一格=120。
            // 触控板/高速滚动会合并出 Delta=240（两格）这类事件，原实现只取
            // 正负号丢掉幅度——两格被当一格放大，少滚一半。
            // 不变量 5（新）：放大格数必须随 |Delta| 线性增长——|Delta|=240
            // 的产出 = 2 × |Delta|=120 的产出。先换算成格数再放大。
            //
            // 【不变量 6（2026-01-02，issue #95）】对**任意** int delta
            //   都必须返回一个有限格数，不得抛异常。
            //   为什么必须成立：WPF MouseWheelEventArgs.Delta 的文档明写
            //   「effective upper and lower ranges ... are therefore not
            //   defined」——异常输入设备或直接构造事件的调用方可以传任何
            //   int，包括 int.MinValue。调用点 SessionWindow.xaml.cs:1383
            //   没有 try/catch，异常会直接冒到 UI 线程。
            //   原写法 `Math.Abs(delta)` 在 delta==int.MinValue 时抛
            //   OverflowException（-int.MinValue 在补码里溢出）。
            //   改用 long 取幅度：long 装得下 |int.MinValue|。
            //
            // 【不变量 7（同 #95）】格数必须有上限。
            //   delta=int.MaxValue 时按原公式会产出 53,686,091 格，
            //   调用点随后 `for (i < 格数)` 发 5000 万次 pointer 事件 ——
            //   等价于界面卡死。所以把「单次事件的最大格数」钳到
            //   MaxNotchesPerEvent（10 格）。理由：一次物理滚轮事件
            //   现实中最多合并几十格（触控板快速滑动），10 格已远超正常
            //   使用，而钳制后最坏情况仍是可响应的有限次事件。
            long absDelta = delta < 0 ? -(long)delta : delta;
            long unitsLong = absDelta / 120;
            if (unitsLong == 0)
                unitsLong = 1;                     // 微格 <120 也按 1 格起算（不变量 2）
            if (unitsLong > MaxNotchesPerEvent)
                unitsLong = MaxNotchesPerEvent;    // 不变量 7：上限钳制
            int units = (int)unitsLong;

            // 不变量 4：方向翻转或停顿超时 → 加速清零
            if (direction != _lastDirection || (_lastTickMs >= 0 && now - _lastTickMs > QuietMs))
            {
                _boost = 0;
                _recentTicks.Clear();
            }
            _lastDirection = direction;
            _lastTickMs = now;

            // 滑动窗口数速率：窗口内事件数 ≥ 阈值 → 升一档（不超过 MaxBoost）
            _recentTicks.Enqueue(now);
            while (_recentTicks.Count > 0 && now - _recentTicks.Peek() > BoostWindowMs)
                _recentTicks.Dequeue();
            if (_recentTicks.Count >= BoostThresholdEvents && _boost < MaxBoost)
            {
                _boost++;
                _recentTicks.Clear();   // 升档后重新累计窗口，避免连续跳档
            }

            // 不变量 1+2+5：总格数 = 事件格数 × 基础乘数 × (1 + 加速档)，至少 1
            int notches = Math.Max(1, units * _multiplier * (1 + _boost));
            return direction * notches;
        }

        /// <summary>清零全部状态（会话断开/重连时调用）。</summary>
        public void Reset()
        {
            _lastTickMs = -1;
            _lastDirection = 0;
            _boost = 0;
            _recentTicks.Clear();
        }

    }
}
