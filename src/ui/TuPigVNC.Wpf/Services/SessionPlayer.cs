using System.IO;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 会话回放器：读 .tvnc 文件，按时间轴重演。
///
/// 回放不连服务器——纯本地重放录下的帧和事件，所以随时能看，
/// 也不需要对方在线。这是录制回放的价值所在。
///
/// 用法：
/// <code>
/// using var player = new SessionPlayer(path);
/// player.OnFrame += (x,y,w,h,pixels) => 画到缓冲;
/// player.OnPointer += (x,y,mask) => 显示光标;
/// player.Play();
/// </code>
/// 播放由调用方驱动（<see cref="AdvanceTo"/> 按实际时钟推进），
/// 这样 WPF 的 DispatcherTimer 能直接接管，不用在服务里起线程。
/// </summary>
internal sealed class SessionPlayer : IDisposable
{
    private const uint Magic = 0x434E5654; // "TVNC"
    /// <summary>
    /// 回放时所有帧像素加起来的内存上限（500MB）。超过就停止加载后续帧记录，
    /// 只保留时间轴和事件——总比 OutOfMemoryException 把进程整个搞崩强。
    /// 正常录屏（脏区小）远达不到这个量；只有全屏视频才可能触发。
    /// </summary>
    private const long MaxFrameMemory = 500L * 1024 * 1024;

    private readonly List<SessionRecord> _records = new();
    private int _next;
    private bool _disposed;
    private bool _playing;
    /// <summary>已加载帧像素的总字节数（用于 MaxFrameMemory 限额）。</summary>
    private long _frameBytes;

    /// <summary>播放到一块帧变化时触发。像素是 BGRX，w*h*4 字节。</summary>
    public event Action<int, int, int, int, byte[]>? OnFrame;

    /// <summary>
    /// 请求清空整帧缓冲（拖动进度条时用）。
    ///
    /// 为什么需要：录像只存脏矩形，跳到任意位置都必须先擦干净再重放，
    /// 否则上一次的画面会残留在没被新脏区覆盖的地方。回放侧收到这个
    /// 事件后把画布涂黑（或填成背景色）即可。
    /// </summary>
    public event Action? OnClear;

    /// <summary>播放到鼠标事件时触发。</summary>
    public event Action<int, int, int>? OnPointer;

    /// <summary>播放到键盘事件时触发。</summary>
    public event Action<uint, bool>? OnKey;

    /// <summary>播放到时间标记时触发（可用于显示注释）。</summary>
    public event Action<string>? OnBookmark;

    /// <summary>播放结束。</summary>
    public event Action? OnFinished;

    public SessionPlayer(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Load(path);
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public TimeSpan Duration { get; private set; }
    public int RecordCount => _records.Count;

    public bool IsPlaying => _playing;

    /// <summary>
    /// 录像是否因超过内存上限被截断（后半段没有画面）。
    ///
    /// 真实录像的帧数据超过 500MB 时，只能保留前面的帧、跳过后面的，
    /// 否则整台机器内存被吃爆。跳过的部分回放出来是黑的，界面必须
    /// 明确告诉用户「这是限额导致的，不是录像本身坏了」。
    /// </summary>
    public bool Truncated { get; private set; }

    /// <summary>从当前位置开始播放。重复调用无副作用。</summary>
    public void Play()
    {
        if (_disposed || _playing) return;
        _playing = true;
    }

    public void Pause()
    {
        if (!_playing) return;
        _playing = false;
    }

    /// <summary>
    /// 按实际经过时间推进到 <paramref name="elapsedMs"/>，
    /// 把这段时间内的记录全部触发一遍。
    ///
    /// 为什么由调用方给时间：回放要跟真实时钟走（DispatcherTimer 每
    /// 50ms 调一次），但也允许倍速/跳转——直接传目标时间即可。
    /// </summary>
    public void AdvanceTo(TimeSpan elapsedMs)
    {
        if (_disposed) return;
        ulong target = (ulong)Math.Max(0, elapsedMs.TotalMilliseconds);

        while (_next < _records.Count && _records[_next].TimestampMs <= target)
        {
            Dispatch(_records[_next]);
            _next++;
        }

        if (_next >= _records.Count && target >= (ulong)Duration.TotalMilliseconds)
        {
            _playing = false;
            OnFinished?.Invoke();
        }
    }

    /// <summary>
    /// 跳到指定位置（毫秒）。
    ///
    /// **会重建画面**：录像只存脏矩形，不管往前拖还是往后拖，都不能
    /// 只挪下标——那样画面还停在上一次的位置，时间轴却已经跑了，两边
    /// 对不上。正确做法是：先通知调用方清空整帧缓冲（<see cref="OnClear"/>），
    /// 再把 0 到目标时间之间的所有**帧记录**重放一遍。只重放帧，不重放
    /// 鼠标/键盘——那些是转瞬即逝的事件，补发一遍没有意义。
    /// </summary>
    /// <param name="resumePlaying">
    /// 是否在跳转后进入播放态。默认 true（调用方主动 seek 通常是想继续播）；
    /// 用户暂停后拖进度条必须传 false，否则「暂停 → 拖动 → 再点播放」会
    /// 因为 _playing 已被拖动静默置 true，走进 Pause 分支，表现为
    /// 「点播放反而暂停」。
    /// </param>
    public void SeekTo(TimeSpan positionMs, bool resumePlaying = true)
    {
        if (_disposed) return;
        ulong target = (ulong)Math.Max(0, positionMs.TotalMilliseconds);

        // 1) 清空整帧缓冲：回放侧把画布涂黑，避免旧内容残留。
        OnClear?.Invoke();

        // 2) 从头重放到目标时间，只补帧记录。
        //    二分查找只用来定位下标，真正的画面重建必须从头走。
        //    几万条记录 × 纯内存拷贝，拖动时也能接受；RecordFrame 本身
        //    就是热路径，这里不做额外分配。
        int lo = 0;
        while (lo < _records.Count && _records[lo].TimestampMs <= target)
        {
            if (_records[lo] is FrameRecord f)
                OnFrame?.Invoke(f.X, f.Y, f.Width, f.Height, f.Pixels);
            lo++;
        }

        _next = lo;
        _playing = resumePlaying;
    }

    private void Dispatch(SessionRecord record)
    {
        try
        {
            switch (record)
            {
                case FrameRecord f:
                    OnFrame?.Invoke(f.X, f.Y, f.Width, f.Height, f.Pixels);
                    break;
                case PointerRecord p:
                    OnPointer?.Invoke(p.X, p.Y, p.Mask);
                    break;
                case KeyRecord k:
                    OnKey?.Invoke(k.Keysym, k.Down);
                    break;
                case BookmarkRecord b:
                    OnBookmark?.Invoke(b.Text);
                    break;
            }
        }
        catch (Exception ex)
        {
            // 单个回调异常不能中断整个回放。
            RunLog.Warn($"[player] 回调异常：{ex.GetType().Name}");
        }
    }

    private void Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        if (stream.Length < 18)
            throw new InvalidDataException("文件太小，不是有效的录制文件。");

        uint magic = reader.ReadUInt32();
        if (magic != Magic)
            throw new InvalidDataException("文件头不匹配，不是 TuPigVNC 录制文件。");

        int version = reader.ReadUInt16();
        if (version != 1)
            throw new InvalidDataException($"不支持的录制版本：{version}");

        Width = (int)reader.ReadUInt32();
        Height = (int)reader.ReadUInt32();
        _ = reader.ReadUInt32(); // reserved

        // 尺寸上限必须和「整帧位图要分配多少内存」挂钩，不能只看单边。
        // 65000×65000 单边合法，但 BGRX 位图要 16GB，new WriteableBitmap
        // 会先尝试分配再 OutOfMemory。用和核心一致的 16384 单边上限，
        // 再叠加单帧 256MB 上限（够 8K 的 132MB 用，挡住畸形的超大帧）。
        const int MaxSide = 16384;
        const long MaxFramePixels = 256L * 1024 * 1024;
        if (Width is <= 0 or > MaxSide || Height is <= 0 or > MaxSide)
            throw new InvalidDataException($"录制文件尺寸异常：{Width}×{Height}");
        if ((long)Width * Height * 4 > MaxFramePixels)
            throw new InvalidDataException(
                $"录制文件分辨率过大（{Width}×{Height}），超出可回放的内存上限。");

        ulong lastTimestamp = 0;

        // 记录体长度上限：超过这个值要么是损坏，要么是畸形文件，
        // 不能当成真实长度去分配/读取。
        const uint MaxRecordSize = 512 * 1024 * 1024;

        while (stream.Position < stream.Length)
        {
            // 记录头 13 字节（type 1 + timestamp 8 + length 4）。
            // 录制中途被打断（程序崩溃、强制关窗）时，文件尾部只剩半个头，
            // 读下去会抛 EndOfStreamException。这种情况必须停下并保留
            // 已经完整解析的记录——整个录像不能因为尾部缺几字节就作废。
            if (stream.Length - stream.Position < 13) break;

            var type = (SessionRecorder.RecordType)reader.ReadByte();
            ulong timestamp = reader.ReadUInt64();
            uint length = reader.ReadUInt32();

            // 声明长度超出剩余字节：尾部被截断。同样停止解析、保留已有记录，
            // 不能抛异常让整个文件打不开。
            if (length > MaxRecordSize || length > stream.Length - stream.Position) break;

            lastTimestamp = Math.Max(lastTimestamp, timestamp);

            switch (type)
            {
                case SessionRecorder.RecordType.Frame:
                    if (length < 16) { stream.Seek(length, SeekOrigin.Current); break; }
                    int x = reader.ReadInt32();
                    int y = reader.ReadInt32();
                    int w = reader.ReadInt32();
                    int h = reader.ReadInt32();
                    int pixelBytes = (int)length - 16;
                    // 尺寸不自洽（数据比声明矩形小）说明记录损坏，跳过。
                    // 注意：数据比矩形大是合法的（行对齐 padding），不能当错误。
                    if (w <= 0 || h <= 0 || (long)w * h * 4 > pixelBytes)
                    {
                        stream.Seek(pixelBytes, SeekOrigin.Current);
                        break;
                    }
                    // 内存限额：全屏视频每帧十几 MB，几百帧就吃爆内存。
                    // 超限后只跳过后面的帧记录（时间轴/事件仍完整），
                    // 总比 OutOfMemory 把回放整个搞挂强。
                    //
                    // **必须留下痕迹**：静默跳过后时间轴还在走、画面却
                    // 停住了，用户会以为录像本身就是这样，不会想到是内存
                    // 限额。置位 <see cref="Truncated"/> 让界面能明确提示。
                    if (_frameBytes + pixelBytes > MaxFrameMemory)
                    {
                        Truncated = true;
                        stream.Seek(pixelBytes, SeekOrigin.Current);
                        break;
                    }
                    var pixels = reader.ReadBytes(pixelBytes);
                    _frameBytes += pixelBytes;
                    _records.Add(new FrameRecord(timestamp, x, y, w, h, pixels));
                    break;

                case SessionRecorder.RecordType.Pointer:
                    if (length != 9) { stream.Seek(length, SeekOrigin.Current); break; }
                    int px = reader.ReadInt32();
                    int py = reader.ReadInt32();
                    int mask = reader.ReadByte();
                    _records.Add(new PointerRecord(timestamp, px, py, mask));
                    break;

                case SessionRecorder.RecordType.Key:
                    if (length != 5) { stream.Seek(length, SeekOrigin.Current); break; }
                    uint keysym = reader.ReadUInt32();
                    bool down = reader.ReadByte() != 0;
                    _records.Add(new KeyRecord(timestamp, keysym, down));
                    break;

                case SessionRecorder.RecordType.Bookmark:
                    // 书签也要计入内存限额：只限帧的话，一个几百 MB 的
                    // 畸形书签记录会先分配字节数组再解码成字符串，两条
                    // 都常驻 _records，直接 OutOfMemory。
                    if (_frameBytes + (long)length > MaxFrameMemory)
                    {
                        Truncated = true;
                        stream.Seek(length, SeekOrigin.Current);
                        break;
                    }
                    var textBytes = reader.ReadBytes((int)length);
                    _frameBytes += length;
                    _records.Add(new BookmarkRecord(timestamp, Encoding.UTF8.GetString(textBytes)));
                    break;

                default:
                    // 未知类型（未来版本加的）直接跳过，保持前向兼容。
                    stream.Seek(length, SeekOrigin.Current);
                    break;
            }
        }

        Duration = TimeSpan.FromMilliseconds(lastTimestamp);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _playing = false;
        _records.Clear();
    }
}
