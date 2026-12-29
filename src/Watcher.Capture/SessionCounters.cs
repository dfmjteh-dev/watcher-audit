using System.Numerics;
using System.Runtime.InteropServices;

namespace Watcher.Capture;

// Один бит на каждые 100 мс с движением. Не сохраняем траекторию или время событий.
internal sealed class InputAccumulator
{
    private int _clicks, _keys, _movement;

    // В RDP абсолютное положение может повторяться при нажатии кнопки.
    // Сравниваем только соседние сообщения одного устройства в пределах замера.
    private (nint Device, int X, int Y)? _lastAbsolute;

    internal void MousePacket(nint device, ushort flags, ushort buttons, int x, int y, uint elapsedMs)
    {
        bool moved;
        if ((flags & 1) != 0)
        {
            moved = _lastAbsolute is { } last && last.Device == device && (last.X != x || last.Y != y);
            _lastAbsolute = (device, x, y);
        }
        else
        {
            _lastAbsolute = null;
            moved = x != 0 || y != 0;
        }
        Mouse(buttons, moved, elapsedMs);
    }

    internal void Mouse(ushort buttons, bool moved, uint elapsedMs)
    {
        // Только DOWN пяти кнопок. Прокрутка не считается кликом.
        _clicks += BitOperations.PopCount((uint)buttons & 0x155);
        if (moved && elapsedMs < 1000) _movement |= 1 << (int)(elapsedMs / 100);
    }

    internal void Keyboard(ushort flags)
    {
        // RI_KEY_BREAK: один отпуск, даже при автоповторе.
        if ((flags & 1) != 0) _keys++;
    }

    internal InputCounters Take(int durationMs)
    {
        var result = new InputCounters(_clicks, _keys, Math.Min(durationMs, BitOperations.PopCount((uint)_movement) * 100));
        _lastAbsolute = null;
        _clicks = _keys = _movement = 0;
        return result;
    }
}

// Отдельная очередь сообщений в интерактивном сеансе Capture.
internal sealed class SessionCounters : IDisposable
{
    private readonly Thread _thread;
    private readonly InputAccumulator _counts = new();
    private volatile bool _stop;
    private bool _ready, _enabled, _failed;
    private uint _start;

    internal SessionCounters()
    {
        _thread = new Thread(Pump) { IsBackground = true, Name = "Session counters" };
        _thread.Start();
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join();
    }

    internal InputCounters? Take(int durationMs)
    {
        lock (_counts)
        {
            var result = _counts.Take(durationMs);
            bool valid = _ready && _enabled && !_failed;
            _enabled = _failed = false;
            return valid ? result : null;
        }
    }

    internal void Begin()
    {
        lock (_counts)
        {
            _start = unchecked((uint)Environment.TickCount);
            _enabled = _ready;
        }
    }

    private void Pump()
    {
        // Встроенный класс STATIC, HWND_MESSAGE. Без перехвата и подмены ввода.
        nint window = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0);
        if (window == 0) return;
        Device[] devices = [new(2, window), new(6, window)];
        uint size = (uint)Marshal.SizeOf<Device>();
        try
        {
            if (!RegisterRawInputDevices(devices, 2, size)) return;
            lock (_counts) _ready = true;
            while (!_stop)
            {
                if (!PeekMessageW(out var msg, window, 0, 0, 1))
                {
                    if (MsgWaitForMultipleObjectsEx(0, 0, 100, 0x04FF, 4) == uint.MaxValue) break;
                    continue;
                }
                if (msg.Id == 0x00FF) // WM_INPUT
                {
                    lock (_counts)
                    {
                        uint elapsed = unchecked(msg.Time - _start);
                        if (_enabled && elapsed < 1500) Read(msg.Data, elapsed);
                    }
                }
                DispatchMessageW(ref msg);
            }
        }
        finally
        {
            lock (_counts) _ready = false;
            RegisterRawInputDevices([new(2, 0), new(6, 0)], 2, size);
            DestroyWindow(window);
        }
    }

    private void Read(nint handle, uint elapsed)
    {
        uint size = 48;
        // RAWINPUTHEADER для win-x64 занимает 24 байта.
        uint read = GetRawInputData(handle, 0x10000003, out var raw, ref size, 24);
        if (read == uint.MaxValue || read < 40) { _failed = true; return; }
        if (raw.Type == 1) _counts.Keyboard(raw.KeyFlags);
        else if (raw.Type == 0 && read == 48)
            _counts.MousePacket(raw.Device, raw.MouseFlags, raw.Buttons, raw.Dx, raw.Dy, elapsed);
    }

    [StructLayout(LayoutKind.Explicit, Size = 48)]
    private struct Raw
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public nint Device;
        [FieldOffset(24)] public ushort MouseFlags;
        [FieldOffset(26)] public ushort KeyFlags;
        [FieldOffset(28)] public ushort Buttons;
        [FieldOffset(36)] public int Dx;
        [FieldOffset(40)] public int Dy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Device(ushort usage, nint target)
    {
        public ushort Page = 1, Usage = usage;
        public uint Flags = target == 0 ? 1u : 0x100u; // REMOVE / INPUTSINK
        public nint Target = target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint Param;
        public nint Data;
        public uint Time;
        public int X, Y, Private;
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint ex, string name, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);
    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint handle, uint command, out Raw data, ref uint size, uint header);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out Message msg, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint handles, uint timeout, uint mask, uint flags);
}
