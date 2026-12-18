using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace TuPigVNC.Wpf.Services;

/// <summary>仅接收本进程前台窗口的原始键盘事件；不屏蔽 Windows 的普通输入消息。</summary>
internal sealed class ForegroundRawKeyboard(HwndSource source, Func<bool> eligible, Action<Key, uint, bool> forward, Action reset) : IDisposable
{
    private static ForegroundRawKeyboard? _owner;
    private readonly Dictionary<(nint Device, uint Scan), Key> _pressed = new();
    private readonly Dictionary<Key, int> _counts = new();
    private bool _active;
    internal bool IsActive => _active;
    internal static bool IsSupportedLayout => (GetKeyboardLayout(0).ToInt64() & 0xffff) == 0x0409;

    internal bool Start()
    {
        if (_active) return true;
        if (source.IsDisposed || !eligible() || !IsSupportedLayout || GetForegroundWindow() != source.Handle) return false;
        if (_owner is { } owner && owner != this && !owner.Stop()) return false;
        var device = new Device { Page = 1, Usage = 6, Flags = 0x2000, Target = source.Handle }; // DEVNOTIFY；无后台接收
        if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<Device>())) return false;
        if (_owner != this) source.AddHook(WndProc);
        _owner = this;
        _active = true;
        return true;
    }

    internal bool Stop()
    {
        bool wasActive = _active;
        _active = false;
        _pressed.Clear();
        _counts.Clear();
        if (wasActive) reset();
        if (_owner != this) return true;
        var device = new Device { Page = 1, Usage = 6, Flags = 1 }; // REMOVE 要求空目标
        if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<Device>())) return false;
        _owner = null;
        if (!source.IsDisposed) source.RemoveHook(WndProc);
        return true;
    }

    public void Dispose() => Stop();

    private nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (!_active) return 0;
        if (message == 0x00fe && wParam == 2) // 设备拔出，先释放已有状态
        {
            foreach (var id in _pressed.Keys.Where(id => id.Device == lParam).ToArray())
                Dispatch(id.Device, id.Scan, Key.None, false);
            return 0;
        }
        if (message == 0x0051) { Stop(); return 0; } // 键盘布局切换，回到普通输入
        if (message != 0x00ff || (wParam.ToInt64() & 0xff) != 0 || !eligible() || GetForegroundWindow() != hwnd) return 0;
        uint size = (uint)Marshal.SizeOf<Packet>();
        uint header = (uint)Marshal.SizeOf<Header>();
        if (GetRawInputData(lParam, 0x10000003, out Packet packet, ref size, header) == uint.MaxValue ||
            size < header + 16 || packet.Header.Type != 1) return 0;
        if (!TryMap(packet.MakeCode, packet.Flags, packet.VirtualKey, out uint scan, out Key key)) return 0;
        Dispatch(packet.Header.Device, scan, key, (packet.Flags & 1) == 0);
        return 0; // 保留系统对 WM_INPUT 的默认清理
    }

    internal void Dispatch(nint device, uint scan, Key key, bool down)
    {
        if (down)
        {
            if (!_pressed.TryAdd((device, scan), key)) return;
            int count = _counts.GetValueOrDefault(key);
            _counts[key] = count + 1;
            if (count == 0) forward(key, scan, true);
        }
        else if (_pressed.Remove((device, scan), out key))
        {
            if (--_counts[key] != 0) return;
            _counts.Remove(key);
            forward(key, scan, false);
        }
    }

    internal static bool TryMap(ushort make, ushort flags, ushort vk, out uint scan, out Key key)
    {
        key = Key.None;
        scan = 0;
        if (make is 0 or > 0x7f || vk is 0 or 0xff || (flags & 4) != 0) return false;
        bool extended = (flags & 2) != 0;
        scan = (uint)make | (extended ? 0x80u : 0);
        key = vk switch
        {
            0x10 => make == 0x36 ? Key.RightShift : Key.LeftShift,
            0x11 => extended ? Key.RightCtrl : Key.LeftCtrl,
            0x12 => extended ? Key.RightAlt : Key.LeftAlt,
            0x0d when extended => Key.Separator,
            _ => KeyInterop.KeyFromVirtualKey(vk),
        };
        return key != Key.None;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Device { public ushort Page, Usage; public uint Flags; public nint Target; }
    [StructLayout(LayoutKind.Sequential)] private struct Header { public uint Type, Size; public nint Device, Param; }
    [StructLayout(LayoutKind.Sequential)] private struct Packet { public Header Header; public ushort MakeCode, Flags, Reserved, VirtualKey; public uint Message, Extra; }
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(ref Device devices, uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(nint input, uint command, out Packet packet, ref uint size, uint headerSize);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetKeyboardLayout(uint threadId);
}
