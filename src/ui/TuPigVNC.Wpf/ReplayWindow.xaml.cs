using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TuPigVNC.Wpf.Services;

namespace TuPigVNC.Wpf;

/// <summary>
/// 录像回放窗口：打开 .tvnc 文件，按时间轴重演。
///
/// 为什么单独开窗口而不是嵌在会话里：
///   · 回放时不需要连服务器，和活动会话是两回事
///   · 可以同时开着回放和实时会话对比
///
/// 播放由 DispatcherTimer 驱动：每 50ms 用真实经过的时间调
/// <see cref="SessionPlayer.AdvanceTo"/>，暂停/倍速都通过改时钟实现。
/// </summary>
public partial class ReplayWindow : Window
{
    private readonly SessionPlayer _player;
    private readonly DispatcherTimer _ticker;
    private readonly WriteableBitmap _bitmap;
    private readonly byte[] _frameBuffer;
    private readonly int _stride;
    /// <summary>
    /// 播放推进用的真实时钟。不能靠「每 tick 固定加 50ms」——
    /// DispatcherTimer 在渲染繁忙时会延后，固定步长会越播越慢，
    /// 且倍速下误差被放大。
    /// </summary>
    private readonly Stopwatch _tickClock = new();

    private TimeSpan _position;
    private TimeSpan _lastTick;
    private double _speed = 1.0;
    private bool _dragging;
    private bool _closing;
    /// <summary>
    /// 程序自己更新滑块时置位，用来区分「用户拖动」和「定时器刷新」。
    /// WPF 的 Slider.ValueChanged 不区分来源，不加这个门就会在
    /// OnTick 里反过来触发 Position_Changed → SeekTo，每帧多做一次
    /// 全表扫描，还可能重复派发已经播过的记录。
    /// </summary>
    private bool _updatingSlider;

    public ReplayWindow(string path)
    {
        InitializeComponent();

        _player = new SessionPlayer(path);

        // 优先从文件名取标题，取不到用完整路径。
        string name = Path.GetFileNameWithoutExtension(path);
        TitleText.Text = string.IsNullOrEmpty(name) ? "回放录像" : name;

        _bitmap = new WriteableBitmap(_player.Width, _player.Height, 96, 96,
            PixelFormats.Bgr32, null);
        _stride = _player.Width * 4;
        _frameBuffer = new byte[_stride * _player.Height];
        FrameImage.Source = _bitmap;

        DurationText.Text = Format(_player.Duration);
        PositionSlider.Maximum = Math.Max(1, _player.Duration.TotalMilliseconds);

        // 超内存限额被截断时必须说出来。否则时间轴照常走、后半段画面
        // 是黑的，用户会以为录像本身坏了，反复重录同一个文件。
        if (_player.Truncated)
        {
            StatusText.Text = "注意：录像超过 500 MB，只加载了前半段画面，"
                            + "后面的部分无法回放（时间轴仍完整）。";
            // 同时留一份常驻的：StatusText 会被播放/暂停状态覆盖，
            // 用户一按播放就再也看不到「后半段没加载」这个真实原因。
            TruncatedText.Text = "⚠ 录像超过 500 MB，后半段画面未加载（时间轴仍完整）。";
            TruncatedText.Visibility = Visibility.Visible;
        }

        _player.OnFrame += OnFrame;
        _player.OnFinished += OnFinished;
        _player.OnClear += OnClear;

        // 只挂定时器、不自动播放：打开录像应该停在第一帧等用户点播放。
        // OnTick 在 _player 未播放时直接返回，空转无副作用。
        _ticker = new DispatcherTimer(TimeSpan.FromMilliseconds(50),
            DispatcherPriority.Render, OnTick, Dispatcher);
        _ticker.Start();

        // 暗色标题栏放在 SourceInitialized 里做：构造期窗口还没有 HWND，
        // 这里调用是空操作（App.ApplyDarkTitleBar 的 hwnd == Zero 直接返回）。
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        // 窗口的 SourceInitialized 在构造之后触发，这里重新应用暗色标题栏。
        App.ApplyDarkTitleBar(this, systemRoundCorners: false);
    }

    private void OnFrame(int x, int y, int w, int h, byte[] pixels)
    {
        if (_closing) return;

        // 边界保护：损坏文件可能给出越界的矩形，直接丢弃。
        // 必须用 long 算右下角：x=w=int.MaxValue 时 int 加法会溢出成负数，
        // 越界检查被绕过，后面的 BlockCopy 偏移同样溢出成负数抛异常。
        // 而 SeekTo 是直接调这个回调的（不走 Dispatch 的 try/catch），
        // 异常从滑块事件里穿出去就是未处理崩溃。
        if (x < 0 || y < 0 || w <= 0 || h <= 0 ||
            (long)x + w > _player.Width || (long)y + h > _player.Height)
            return;
        if ((long)pixels.Length < (long)w * h * 4) return;

        // 拷进整帧缓冲，再整块刷到位图上。
        for (int row = 0; row < h; row++)
        {
            Buffer.BlockCopy(pixels, row * w * 4, _frameBuffer,
                (y + row) * _stride + x * 4, w * 4);
        }
        _bitmap.WritePixels(new Int32Rect(x, y, w, h), _frameBuffer, _stride,
            y * _stride + x * 4);
        EmptyPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 拖动进度条时清空画布。
    ///
    /// 录像只存脏矩形，跳到任意位置前必须把整帧缓冲和位图都擦掉，
    /// 否则上一次停留的画面会残留在新脏区没盖到的地方——时间轴已经
    /// 跳过去了，画面却还混着旧内容，看起来像录像坏了。
    /// </summary>
    private void OnClear()
    {
        if (_closing) return;
        Array.Clear(_frameBuffer);
        _bitmap.WritePixels(new Int32Rect(0, 0, _player.Width, _player.Height),
            _frameBuffer, _stride, 0);
        EmptyPanel.Visibility = Visibility.Visible;
    }

    private void OnFinished()
    {
        PlayPauseText.Text = "播放";
        StatusText.Text = "回放结束。";
        _ticker.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_closing || _dragging) return;
        // 状态唯一来源是 _player.IsPlaying，不要看按钮文字：播放结束时
        // OnFinished 会把文字改回「播放」，两处口径不一致会互相打架。
        if (!_player.IsPlaying) return;

        // 按真实经过时间推进，不用固定 50ms：定时器会漂移。
        var now = _tickClock.Elapsed;
        var delta = now - _lastTick;
        _lastTick = now;
        _position += TimeSpan.FromMilliseconds(delta.TotalMilliseconds * _speed);
        if (_position >= _player.Duration)
        {
            _position = _player.Duration;
            // AdvanceTo 到达末尾时自己会调 OnFinished（SessionPlayer.cs 里），
            // 这里不能再调一次，否则结束逻辑执行两遍。
            _player.AdvanceTo(_position);
            // 结束这一帧也要把滑块和文字同步到末尾。提前 return 的话，
            // 界面停在最后一次刷新处——短于一个定时周期的录像会永远
            // 显示 00:00 / 起点，和实际已经播完的状态对不上。
            SyncPositionUi();
            return;
        }

        _player.AdvanceTo(_position);
        SyncPositionUi();
    }

    /// <summary>
    /// 把 <see cref="_position"/> 同步到位置文字和滑块。
    /// 程序更新滑块必须置门，否则 ValueChanged 会把 _dragging 打开、
    /// 再反向 SeekTo 一次（见 Position_Changed）。
    /// </summary>
    private void SyncPositionUi()
    {
        PositionText.Text = Format(_position);
        _updatingSlider = true;
        try { PositionSlider.Value = _position.TotalMilliseconds; }
        finally { _updatingSlider = false; }
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        // 状态唯一来源是 _player.IsPlaying，不要再用按钮文字二次判断——
        // 播放结束时 OnFinished 会把文字改回「播放」，两处状态会打架。
        if (_player.IsPlaying)
        {
            // 暂停
            _player.Pause();
            _ticker.Stop();
            PlayPauseText.Text = "播放";
            StatusText.Text = $"已暂停（{Format(_position)}）。";
            return;
        }

        // 播完了再点是重播。
        if (_position >= _player.Duration)
            RewindToStart();

        StartPlayback("正在回放…");
    }

    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        RewindToStart();
        StartPlayback("从头回放…");
    }

    /// <summary>回到开头：位置、滑块、文字一起归零。</summary>
    private void RewindToStart()
    {
        _position = TimeSpan.Zero;
        _player.SeekTo(TimeSpan.Zero);
        // 归零也要过门：否则 ValueChanged 会把它当成用户拖动再 SeekTo 一次。
        _updatingSlider = true;
        try { PositionSlider.Value = 0; }
        finally { _updatingSlider = false; }
        PositionText.Text = "00:00";
        // 时钟统一在 StartPlayback 里重置；这里只把位置归零。
    }

    /// <summary>
    /// 进入播放态（构造、播放键、重播键共用）。
    /// 必须同时把 _tickClock 拉起来并重置 _lastTick：OnTick 用
    /// _tickClock 的差值推进位置，没 Start 的话它恒为 0，画面
    /// 一帧都不会动。
    /// </summary>
    private void StartPlayback(string status)
    {
        _player.Play();
        _tickClock.Restart();
        _lastTick = TimeSpan.Zero;
        _ticker.Start();
        PlayPauseText.Text = "暂停";
        StatusText.Text = status;
    }

    private void Speed_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SpeedBox.SelectedItem is System.Windows.Controls.ComboBoxItem item
            // 固定 InvariantCulture：Tag 是 "0.5" 这种点号小数，
            // 逗号做小数点的区域设置下会解析失败或解析错。
            && double.TryParse(item.Tag?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double speed))
        {
            _speed = speed;
        }
    }

    private void Position_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // 只在用户拖动时跳转。_updatingSlider 是 OnTick 自己改滑块时置的
        // 门——WPF 的 Slider 不区分「用户拖动」和「代码赋值」，只看值变化。
        if (_closing || _updatingSlider) return;
        _dragging = true;
        try
        {
            _position = TimeSpan.FromMilliseconds(e.NewValue);
            // 拖动不改变播放状态：暂停时拖完仍应保持暂停，再点「播放」
            // 才真正开始播。resumePlaying 传 _player.IsPlaying 而不是
            // 无条件 true，否则暂停态拖进度条会把 _playing 偷偷改回 true。
            _player.SeekTo(_position, _player.IsPlaying);
            // SeekTo 是同步的：它要把目标之前的帧全部重放一遍，长录像
            // 可能卡住几百毫秒。播放中拖动时 _tickClock 一直在跑，
            // 不重置的话下次 OnTick 会把这段重建耗时当成「已经过去了
            // 这么久」，位置直接跳过用户选定的点，重建够慢时甚至跳到结尾。
            // 重置时钟等于告诉播放器：这一帧从**现在**开始算。
            if (_player.IsPlaying)
            {
                _tickClock.Restart();
                _lastTick = TimeSpan.Zero;
            }
            PositionText.Text = Format(_position);
        }
        finally { _dragging = false; }
    }

    private static string Format(TimeSpan time) =>
        $"{(int)time.TotalMinutes:D2}:{time.Seconds:D2}";

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        _ticker.Stop();
        _player.OnFrame -= OnFrame;
        _player.OnFinished -= OnFinished;
        _player.OnClear -= OnClear;
        _player.Dispose();
        base.OnClosed(e);
    }
}
