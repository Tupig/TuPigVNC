using System;
using System.Threading;

namespace TuPigVNC.Wpf.Services
{
    /// <summary>驱动器对会话的最小依赖面（测试注入桩用）。
    /// 与 VncSession 的同名方法一一对应。</summary>
    internal interface ILoopSession
    {
        int LoopPrepare();
        int PumpOnce(int timeoutMs);
        void LoopComplete();
        void RequestStop();
    }

    /// <summary>
    /// 缝迁移第 3 步：托管事件循环驱动器。
    ///
    /// 职责：起一个专职线程，逐轮调用原生 vnc_pump_once，把「事件循环
    /// 的驱动权」从 C++ 内部线程（vnc_start_loop）搬到托管侧。
    ///
    /// <para>不变量（属性测试覆盖，见 logs/cache/tests/loopdriver-prop）：</para>
    /// <para>1. 状态机单迁移：Prepare→Running→Stopped 是唯一合法序列，
    /// 任何方法在错误状态下调用都是无操作（幂等），不抛异常。</para>
    /// <para>2. pump 返回 false 后驱动线程恰好调用一次 vnc_loop_complete，
    /// 不多不少（多调会把 loopStarted_ 复位两次并可能重复派发 reaper）。</para>
    /// <para>3. Stop 语义：任何线程调用 Stop 都安全——先置停止请求，
    /// 再调 vnc_stop（其内部 shutdown socket 打断阻塞的 select/recv），
    /// 最后 Join 驱动线程。驱动线程自己调 Stop 不 join 自己。</para>
    /// <para>4. pump 轮询间隙响应停止：连续 pump(100ms) 之间检查
    /// _stopRequested，停止延迟上界 = 单轮 pump 超时 + 一轮处理时间。</para>
    /// </summary>
    internal sealed class VncLoopDriver : IDisposable
    {
        // 与 C++ 侧 pollTimeoutUsec=100ms 对齐：驱动节拍与原 C++ 循环一致，
        // 行为基线不漂移（queuePeak/回调密度同形态）。
        private const int PumpTimeoutMs = 100;

        private readonly ILoopSession _session;
        private Thread? _thread;
        private volatile bool _stopRequested;
        // 状态机：0=Created 1=Running 2=Stopped。只单向前进。
        private int _state;

        public VncLoopDriver(ILoopSession session)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
        }

        public bool IsRunning => Volatile.Read(ref _state) == 1;

        /// <summary>准备并启动驱动线程。返回 false 表示无法开始
        /// （原生侧 loopPrepare 拒绝 / 已在跑）。重复调用幂等返回 false。</summary>
        public bool Start()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
                return false;

            try
            {
                if (_session.LoopPrepare() == 0)
                {
                    Volatile.Write(ref _state, 0);
                    return false;
                }
            }
            catch
            {
                Volatile.Write(ref _state, 0);
                throw;
            }

            _stopRequested = false;
            _thread = new Thread(PumpLoop)
            {
                Name = "VncLoopDriver",
                IsBackground = true,
            };
            _thread.Start();
            return true;
        }

        /// <summary>请求停止。任何线程可调；不等待线程退出
        /// （等待用 Join，见 Dispose）。幂等。</summary>
        public void Stop()
        {
            _stopRequested = true;
            // 原生侧 requestStop：shutdown socket 打断阻塞中的 select/recv，
            // 让 pump_once 尽快返回 false。驱动线程自己调也安全——
            // 托管路径下 C++ 不再拥有 loopThread_，requestStop 里没有 join。
            try { _session.RequestStop(); } catch { /* 停止路径不抛 */ }
        }

        /// <summary>等待驱动线程退出。须先 Stop。</summary>
        public void Join(int millisecondsTimeout)
        {
            var t = _thread;
            if (t != null && t != Thread.CurrentThread)
                t.Join(millisecondsTimeout);
        }

        private void PumpLoop()
        {
            try
            {
                // 不变量 2 的载体：pump 返回 false 后 complete 恰好调一次。
                // complete 只在这一条路径上调用；异常退出（见 catch）时
                // 也保证调用——否则 loopStarted_ 悬着 true，会话永远无法重连。
                bool keepGoing = true;
                while (keepGoing && !_stopRequested)
                {
                    // 不变量 4：单轮超时 100ms，停止延迟上界可控。
                    int r = _session.PumpOnce(PumpTimeoutMs);
                    keepGoing = r != 0;
                }
                _session.LoopComplete();
            }
            catch (ObjectDisposedException)
            {
                // 会话句柄已被销毁（如回调线程里 vnc_destroy）。
                // 原生侧 deferred delete 已接管收尾，这里不再调 complete——
                // 但状态要推进到 Stopped，满足不变量 1。
                Volatile.Write(ref _state, 2);
                return;
            }
            catch
            {
                // 驱动线程绝不让异常逃出去变成进程崩溃；
                // 仍要调 complete 收尾（不变量 2 的异常路径）。
                try { _session.LoopComplete(); } catch { }
            }
            Volatile.Write(ref _state, 2);
        }

        public void Dispose()
        {
            Stop();
            Join(2000);
        }
    }
}
