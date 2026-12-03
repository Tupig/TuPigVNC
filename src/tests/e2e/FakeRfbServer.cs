using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace E2ETests;

/// <summary>
/// 进程内的最小 RFB 3.8 服务端，只用于测试。
///
/// 协议实现完全对照 <c>src/ui/TuPigVNC.Core/tests/rfb_fixture.py</c>：
/// 版本协商 → 安全类型（仅 None）→ SecurityResult → ClientInit →
/// ServerInit → 按 FramebufferUpdateRequest 发 Raw 帧。
///
/// 与 Python 版相比多了几件事：
/// - 端口用 0 动态分配，取实际端口，避免固定端口冲突；
/// - 服务端侧观察到的事件（键、鼠标、剪贴板、SetDesktopSize、Fence）
///   全部记录并暴露，测试用「等服务端看到」而不是「入队即通过」；
/// - 所有等待都有硬 deadline，超时抛出带原始消息序列的异常。
///
/// 故意不读真实桌面、不注入系统输入——只在回环上收发字节。
/// </summary>
internal sealed class FakeRfbServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private TcpClient? _client;
    private NetworkStream? _stream;

    // 服务端主动维护的帧缓冲尺寸。测试可随时改（模拟远程改分辨率）。
    private readonly object _stateLock = new();
    private int _width;
    private int _height;

    // 服务端侧观察到的事件，测试线程轮询用。
    private readonly List<string> _events = new();
    private readonly object _eventsLock = new();

    public int Port { get; }
    public string DesktopName { get; set; } = "TuPigVNC E2E Server";

    /// <summary>
    /// 握手后是否发一条 fence 通告（TigerVNC 服务端行为，告诉客户端
    /// 「我支持 fence，可以拿来测 RTT」）。默认 false——模拟 Apple
    /// Remote Desktop 这类不支持 fence 的服务器。
    /// </summary>
    public bool AdvertiseFence { get; set; }

    /// <summary>像素生成函数：给定 (x,y)，返回 BGRX 4 字节。默认是坐标渐变花纹。</summary>
    public Func<int, int, (byte B, byte G, byte R, byte X)> PixelAt { get; set; } =
        (x, y) => ((byte)((x * 4) & 0xFF), (byte)((y * 5) & 0xFF), 0x40, 0);

    public FakeRfbServer(int width = 320, int height = 240)
    {
        _width = width;
        _height = height;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Width { get { lock (_stateLock) return _width; } }
    public int Height { get { lock (_stateLock) return _height; } }

    private async Task AcceptLoopAsync()
    {
        try
        {
            _client = await _listener.AcceptTcpClientAsync(_cts.Token);
            _stream = _client.GetStream();
            await HandshakeAsync();
            await MessageLoopAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Record($"SERVER_ERROR {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task HandshakeAsync()
    {
        var s = _stream!;
        // 1. 版本
        await s.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        Record("SENT_VERSION");
        var ver = await ReadExactAsync(12);
        Record($"GOT_VERSION {Encoding.ASCII.GetString(ver).Replace("\n", "\\n")}");
        if (Encoding.ASCII.GetString(ver) != "RFB 003.008\n")
            throw new InvalidOperationException($"版本协商失败：{Encoding.ASCII.GetString(ver)}");

        // 2. 安全类型：只给 None(1)
        await s.WriteAsync(new byte[] { 1, 1 });
        var choice = await ReadExactAsync(1);
        if (choice[0] != 1)
            throw new InvalidOperationException($"客户端选了不支持的安全类型 {choice[0]}");

        // 3. SecurityResult = 0（成功）。3.8 下 None 也可以带，客户端会读。
        await s.WriteAsync(new byte[] { 0, 0, 0, 0 });

        // 4. ClientInit（shared flag）
        await ReadExactAsync(1);

        // 5. ServerInit：宽高 + 像素格式 + 桌面名
        int w, h;
        lock (_stateLock) { w = _width; h = _height; }
        var name = Encoding.UTF8.GetBytes(DesktopName);
        // RFB PixelFormat 固定 16 字节：bpp, depth, bigEndian, trueColour,
        // redMax(2), greenMax(2), blueMax(2), redShift, greenShift, blueShift,
        // padding(3)。前面写错成 13 字节（redMax 等各只写 1 字节），
        // 导致 ServerInit 长度不对，客户端 hasData(24) 永远等不够。
        var pixelFormat = new byte[]
        {
            32, 24, 0, 1,             // bpp, depth, bigEndian=0, trueColour=1
            0, 255, 0, 255, 0, 255,   // redMax, greenMax, blueMax（各 2 字节，大端 255）
            16, 8, 0,                 // redShift, greenShift, blueShift（BGRX）
            0, 0, 0,                  // padding
        };
        await s.WriteAsync(Concat(BE16((ushort)w), BE16((ushort)h), pixelFormat,
            BE32((uint)name.Length), name));
        Record("SERVER_INIT_SENT");

        // 可选：发一条 fence 通告（ServerFence，类型 248，带 request 位），
        // 告诉客户端「我支持 fence，可以拿来测 RTT」。TigerVNC 服务端
        // 握手后就会发这条。Apple Remote Desktop 等不支持 fence 的服务端
        // 不发，客户端就永远不该主动发 fence（否则被踢）。
        if (AdvertiseFence)
        {
            const uint fenceFlagRequest = 1u << 31;
            byte b0 = unchecked((byte)(fenceFlagRequest >> 24));
            byte b1 = unchecked((byte)(fenceFlagRequest >> 16));
            byte b2 = unchecked((byte)(fenceFlagRequest >> 8));
            byte b3 = unchecked((byte)fenceFlagRequest);
            // ServerFence 格式同为 type(1)+pad(3)+flags(4)+len(1)，len=0。
            await s.WriteAsync(Concat(new byte[] { 248, 0, 0, 0 },
                new[] { b0, b1, b2, b3 }, new byte[] { 0 }));
            Record("FENCE_ADVERTISED");
        }

        // 首帧：客户端发 FramebufferUpdateRequest 后推一帧。
        // 这里不主动推，等请求——和真实服务器一致。
    }

    private async Task MessageLoopAsync()
    {
        var s = _stream!;
        bool sentFirstFrame = false;
        while (!_cts.IsCancellationRequested)
        {
            int kind;
            try { kind = (await ReadExactAsync(1))[0]; }
            catch (Exception) { Record("CLIENT_DISCONNECTED"); break; }
            Record($"MSG {kind}");

            switch (kind)
            {
                case 0: // SetPixelFormat
                    await ReadExactAsync(19);
                    break;
                case 2: // SetEncodings
                {
                    var hdr = await ReadExactAsync(3);
                    int n = (hdr[1] << 8) | hdr[2];
                    var body = await ReadExactAsync(n * 4);
                    // 记录具体编码值：用户改编码设置后，必须真的出现在
                    // SetEncodings 里，否则就是「设置被静默丢弃」。
                    var encs = new List<int>(n);
                    for (int i = 0; i < n; i++)
                        encs.Add((body[i * 4] << 24) | (body[i * 4 + 1] << 16)
                                 | (body[i * 4 + 2] << 8) | body[i * 4 + 3]);
                    Record($"SETENCODINGS [{string.Join(",", encs)}]");
                    break;
                }
                case 3: // FramebufferUpdateRequest
                {
                    var hdr = await ReadExactAsync(9);
                    bool incremental = hdr[0] != 0;
                    if (!sentFirstFrame || !incremental)
                    {
                        await SendFullFrameAsync();
                        sentFirstFrame = true;
                    }
                    break;
                }
                case 4: // KeyEvent
                {
                    var p = await ReadExactAsync(7);
                    Record($"KEY down={p[0]} keysym={(p[3] << 24) | (p[4] << 16) | (p[5] << 8) | p[6]}");
                    break;
                }
                case 5: // PointerEvent
                {
                    var p = await ReadExactAsync(5);
                    int x = (p[1] << 8) | p[2];
                    int y = (p[3] << 8) | p[4];
                    Record($"POINTER buttons={p[0]} x={x} y={y}");
                    break;
                }
                case 6: // ClientCutText
                {
                    var hdr = await ReadExactAsync(7);
                    int len = (hdr[3] << 24) | (hdr[4] << 16) | (hdr[5] << 8) | hdr[6];
                    if (len > 1024 * 1024) throw new InvalidOperationException("剪贴板超限");
                    var text = await ReadExactAsync(len);
                    Record($"CLIPBOARD {Encoding.UTF8.GetString(text)}");
                    break;
                }
                case 248: // ClientFence（TigerVNC 扩展；150 不是标准消息类型，别加回来）
                {
                    // ClientFence 消息（TigerVNC CMsgWriter::writeFence）：
                    //   type(1) + padding(3) + flags(4) + len(1) + data(len)
                    // 注意 len 是 **1 字节**，不是 2 字节。之前写成 2 字节
                    // 并读 9 字节，多等 1 字节永远等不到，ReadExactAsync
                    // 卡死，导致后续所有消息解析错位、FENCE 从未记录。
                    var hdr = await ReadExactAsync(8);
                    int len = hdr[7];
                    if (len > 0) await ReadExactAsync(len);
                    uint flags = (uint)((hdr[3] << 24) | (hdr[4] << 16) | (hdr[5] << 8) | hdr[6]);
                    Record($"FENCE flags=0x{flags:X8}");
                    // 收到带 request 位的 fence 要原样回（TigerVNC 语义）。
                    if ((flags & (1u << 31)) != 0)
                        await SendServerFenceAsync(flags);
                    break;
                }
                default:
                    Record($"UNSUPPORTED_MSG {kind}");
                    throw new InvalidOperationException($"服务端不支持的消息类型 {kind}");
            }
        }
    }

    private async Task SendFullFrameAsync()
    {
        int w, h;
        lock (_stateLock) { w = _width; h = _height; }
        var pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var (b, g, r, xx) = PixelAt(x, y);
                int o = (y * w + x) * 4;
                pixels[o] = b; pixels[o + 1] = g; pixels[o + 2] = r; pixels[o + 3] = xx;
            }
        // FramebufferUpdate：type=0, padding, 1 rect
        var msg = Concat(new byte[] { 0, 0 }, BE16(1),
            BE16(0), BE16(0), BE16((ushort)w), BE16((ushort)h), BE32(0), // Raw encoding
            pixels);
        await _stream!.WriteAsync(msg);
        Record("FULL_FRAME_SENT");
    }

    /// <summary>发一块局部更新（模拟只有某区域变化）。</summary>
    public async Task SendIncrementalUpdateAsync(int rx, int ry, int rw, int rh)
    {
        int w;
        lock (_stateLock) w = _width;
        var pixels = new byte[rw * rh * 4];
        for (int y = 0; y < rh; y++)
            for (int x = 0; x < rw; x++)
            {
                var (b, g, r, xx) = PixelAt(rx + x, ry + y);
                int o = (y * rw + x) * 4;
                pixels[o] = b; pixels[o + 1] = g; pixels[o + 2] = r; pixels[o + 3] = xx;
            }
        var msg = Concat(new byte[] { 0, 0 }, BE16(1),
            BE16((ushort)rx), BE16((ushort)ry), BE16((ushort)rw), BE16((ushort)rh),
            BE32(0), pixels);
        await _stream!.WriteAsync(msg);
    }

    /// <summary>改服务端帧缓冲尺寸并主动推一帧（模拟远程改分辨率）。</summary>
    public async Task SendResizeAsync(int newW, int newH)
    {
        lock (_stateLock) { _width = newW; _height = newH; }
        await SendFullFrameAsync();
    }

    /// <summary>
    /// 主动发一个客户端不认识的消息类型（模拟服务器发了私有扩展）。
    /// 客户端应报协议错误并断线——这正是 Apple Remote Desktop 这类
    /// 服务器会触发「连上就断」的路径。
    /// </summary>
    public async Task SendUnsupportedMessageAsync(byte type = 200)
    {
        await _stream!.WriteAsync(new byte[] { type, 0, 0, 0, 0, 0, 0, 0 });
    }

    /// <summary>
    /// 发标准 RFB ServerCutText（消息类型 3），模拟「远端剪贴板变了」。
    /// 这是 Mac 的 Apple Remote Desktop 等标准 RFB 服务器通知剪贴板的
    /// 唯一方式（不发扩展的 clipboardCaps/Notify）。
    ///
    /// 编码：协议规定 ServerCutText 用 **Latin-1**（core::latin1ToUTF8
    /// 在客户端侧解码）。所以这里必须发 Latin-1 字节，发 UTF-8 会双重
    /// 编码成乱码。纯 ASCII 时两者一致；本测试用 ASCII 内容，避免
    /// 假服务器自己引入编码错误。
    /// 格式：type(1) + padding(3) + length(4, 大端) + text(length)。
    /// </summary>
    public async Task SendServerCutTextAsync(string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        var msg = Concat(new byte[] { 3, 0, 0, 0 }, BE32((uint)bytes.Length), bytes);
        await _stream!.WriteAsync(msg);
    }

    /// <summary>发原始字节的 ServerCutText，用于复现「Mac 发 UTF-8 被当 Latin-1 解」的乱码场景。</summary>
    public async Task SendServerCutTextAsyncRaw(byte[] payload)
    {
        var msg = Concat(new byte[] { 3, 0, 0, 0 }, BE32((uint)payload.Length), payload);
        await _stream!.WriteAsync(msg);
    }

    private async Task SendServerFenceAsync(uint flags)
    {
        // ServerFence：type(1)+pad(3)+flags(4)+len(1)。len 单字节。
        var msg = Concat(new byte[] { 248, 0, 0, 0 },
            new[] { (byte)(flags >> 24), (byte)(flags >> 16), (byte)(flags >> 8), (byte)flags },
            new byte[] { 0 });
        await _stream!.WriteAsync(msg);
    }

    // ---- 事件观察 ----

    private void Record(string evt)
    {
        lock (_eventsLock) _events.Add(evt);
    }

    public IReadOnlyList<string> Events
    {
        get { lock (_eventsLock) return _events.ToArray(); }
    }

    /// <summary>等到事件列表里出现某个前缀，超时抛异常并打印全部事件。</summary>
    public string WaitForEvent(string prefix, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            lock (_eventsLock)
                foreach (var e in _events)
                    if (e.StartsWith(prefix, StringComparison.Ordinal)) return e;
            Thread.Sleep(20);
        }
        throw new TimeoutException(
            $"等不到事件「{prefix}」，已收到：\n  " + string.Join("\n  ", Events));
    }

    // ---- 底层读写 ----

    private async Task<byte[]> ReadExactAsync(int count)
    {
        var buf = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = await _stream!.ReadAsync(buf.AsMemory(got, count - got), _cts.Token);
            if (n == 0) throw new EndOfStreamException();
            got += n;
        }
        return buf;
    }

    private static byte[] BE16(ushort v) => new[] { (byte)(v >> 8), (byte)v };
    private static byte[] BE32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static byte[] Concat(params byte[][] parts)
    {
        int total = 0;
        foreach (var p in parts) total += p.Length;
        var r = new byte[total];
        int o = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
        return r;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _client?.Dispose(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
