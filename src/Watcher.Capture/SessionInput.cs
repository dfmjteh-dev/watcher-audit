using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Watcher.Capture;

// Сигнал сеанса. Коды клавиш, кнопки и координаты не запрашиваются.
[SupportedOSPlatform("windows")]
internal sealed class SessionInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetLastInputInfo(ref LastInput info);

    private uint? _previous;

    internal bool? Recent()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref info)) return null;
        return Classify(unchecked((uint)Environment.TickCount), info.Time);
    }

    internal bool? Classify(uint now, uint last)
    {
        // Вычитание по модулю 2^32 учитывает переход через ноль.
        uint age = unchecked(now - last);
        if (age > int.MaxValue) return null;
        if (_previous is uint prior && unchecked(last - prior) > int.MaxValue)
        {
            _previous = null;
            return null;
        }
        _previous = last;
        return age < 60_000;
    }
}
