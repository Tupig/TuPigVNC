using System.Diagnostics;
using System.IO;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 会话录制器：把远程画面变化和键鼠事件按时间轴录下来，用于回放。
///
/// 这是 RDP 完全没有的独有能力——录下来能给别人看，能当培训材料，
/// 能复盘操作过程。
///
/// **文件格式**（自定义 .tvnc，二进制）：
/// <code>
/// 文件头：
///   magic      4 字节  "TVNC"
///   version    uint16  1
///   width      uint32  画面宽
///   height     uint32  画面高
///   reserved   uint32  0
/// 记录（循环）：
///   type       byte    0=帧 1=鼠标 2=键盘 3=标记
///   timestamp  uint64  毫秒（从录制开始）
///   length     uint32  数据长度
///   data       byte[]  按 type 解释
///
/// 帧记录：  x,y,w,h (int32×4) + 像素数据（BGRX，w*h*4 字节）
/// 鼠标记录：x,y (int32×2) + mask (byte)
/// 键盘记录：keysym (uint32) + down (byte)
/// 标记记录：UTF-8 文本（用户打的标签）
/// </code>
///
/// 为什么只录脏区：整帧录 1080p 一分钟就几个 G，脏区通常只有几 K，
/// 压缩后更小。回放时按顺序把脏区贴回整帧缓冲即可。
///
/// **隐私注意**：录像包含屏幕内容，可能涉及敏感信息。文件默认
/// 不加密，路径由用户选；界面上要提示「录下的画面包含屏幕上的一切」。
/// </summary>
internal sealed class SessionRecorder : IDisposable
{
    private const uint Magic = 0x434E5654; // "TVNC" little-endian
    private const ushort Version = 1;

    private readonly object _lock = new();
    private readonly Stopwatch _clock = new();
    private readonly Stream _stream;
    private readonly BinaryWriter _writer;
    private bool _disposed;
    private long _frameCount;
    private long _eventCount;

    public SessionRecorder(string path, int width, int height)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);

        Width = width;
        Height = height;

        _stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        _writer = new BinaryWriter(_stream, Encoding.UTF8, leaveOpen: true);

        // 文件头
        _writer.Write(Magic);
        _writer.Write(Version);
        _writer.Write((uint)width);
        _writer.Write((uint)height);
        _writer.Write(0u); // reserved

        _clock.Start();
    }

    public int Width { get; }
    public int Height { get; }
    public long FrameCount { get { lock (_lock) return _frameCount; } }
    public long EventCount { get { lock (_lock) return _eventCount; } }
    public TimeSpan Elapsed => _clock.Elapsed;
    public string? Path { get; init; }

    /// <summary>录一块帧变化。像素是 BGRX，w*h*4 字节。</summary>
    public void RecordFrame(int x, int y, int w, int h, ReadOnlySpan<byte> pixels)
    {
        if (w <= 0 || h <= 0) return;
        // 尺寸不自洽时宁可丢弃这一帧，也不能写出损坏文件。
        if (pixels.Length < (long)w * h * 4) return;

        lock (_lock)
        {
            if (_disposed) return;

            // 数据 = 16 字节矩形信息 + 像素。
            //
            // 必须用 long 算再转 int：上面虽然用 long 检查过
            // pixels.Length，但 w*h*4 在 int 下仍会溢出——例如
            // w=30000,h=30000 时 w*h*4 = 3.6e9 超出 int.MaxValue，
            // 变成负数，紧接着 Write((uint)...) 写出一个巨大的
            // 长度字段，回放时解析器会去分配 4GB 内存。
            long total = 16L + (long)w * h * 4;
            if (total > uint.MaxValue) return;   // 单块超过 4GB 不可能，直接丢弃
            int recordBytes = (int)total;
            int pixelBytes = recordBytes - 16;
            _writer.Write((byte)RecordType.Frame);
            _writer.Write((ulong)_clock.ElapsedMilliseconds);
            _writer.Write((uint)(16 + pixelBytes));
            _writer.Write(x);
            _writer.Write(y);
            _writer.Write(w);
            _writer.Write(h);
            _writer.Write(pixels[..pixelBytes]);

            _frameCount++;
        }
    }

    /// <summary>录一次鼠标事件。</summary>
    public void RecordPointer(int x, int y, int mask)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _writer.Write((byte)RecordType.Pointer);
            _writer.Write((ulong)_clock.ElapsedMilliseconds);
            _writer.Write((uint)9); // x,y,mask
            _writer.Write(x);
            _writer.Write(y);
            _writer.Write((byte)Math.Clamp(mask, 0, 255));
            _eventCount++;
        }
    }

    /// <summary>录一次键盘事件。</summary>
    public void RecordKey(uint keysym, bool down)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _writer.Write((byte)RecordType.Key);
            _writer.Write((ulong)_clock.ElapsedMilliseconds);
            _writer.Write((uint)5);
            _writer.Write(keysym);
            _writer.Write((byte)(down ? 1 : 0));
            _eventCount++;
        }
    }

    /// <summary>打一个时间标记（用户主动加的注释）。</summary>
    public void RecordBookmark(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        lock (_lock)
        {
            if (_disposed) return;
            _writer.Write((byte)RecordType.Bookmark);
            _writer.Write((ulong)_clock.ElapsedMilliseconds);
            _writer.Write((uint)bytes.Length);
            _writer.Write(bytes);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _clock.Stop();
            try
            {
                _writer.Flush();
                // 必须刷盘：录像动辄几十上百 MB，全在系统缓存里。
                // 用户点「停止录制」后直接关机/蓝屏，文件尾部会缺一大截，
                // 回放时要么打不开、要么只能播到中间——录制白做。
                // FileStream.Flush(true) 会真正写进磁盘。
                // _stream 声明成 Stream（没有 Flush(bool) 重载），
                // 但构造时就是 FileStream，这里强转即可。
                if (_stream is FileStream fs) fs.Flush(flushToDisk: true);
                else _stream.Flush();
            }
            catch (Exception ex) { RunLog.Warn($"[recorder] 刷盘失败：{ex.GetType().Name}"); }
            try { _writer.Dispose(); } catch { }
            try { _stream.Dispose(); } catch { }
        }
    }

    internal enum RecordType : byte
    {
        Frame = 0,
        Pointer = 1,
        Key = 2,
        Bookmark = 3,
    }
}

/// <summary>
/// 录制文件里的一条记录。
/// </summary>
internal abstract record SessionRecord(ulong TimestampMs);

internal sealed record FrameRecord(ulong TimestampMs, int X, int Y, int Width, int Height,
                                   byte[] Pixels) : SessionRecord(TimestampMs);

internal sealed record PointerRecord(ulong TimestampMs, int X, int Y, int Mask)
    : SessionRecord(TimestampMs);

internal sealed record KeyRecord(ulong TimestampMs, uint Keysym, bool Down)
    : SessionRecord(TimestampMs);

internal sealed record BookmarkRecord(ulong TimestampMs, string Text)
    : SessionRecord(TimestampMs);

/// <summary>录制文件头信息。</summary>
internal sealed record SessionFileInfo(int Version, int Width, int Height, long RecordCount,
                                       TimeSpan Duration);
