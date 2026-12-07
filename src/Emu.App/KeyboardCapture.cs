using System.Runtime.InteropServices;

namespace Emu.App;

/// <summary>
/// Captura el teclado a nivel de mensajes Win32 para obtener los scancodes físicos (set 1) tal como
/// los genera el teclado. La distribución la aplica el propio DOS (KEYB SP), igual que en un PC real.
/// Distingue teclas extendidas (prefijo E0) y filtra el Ctrl izquierdo falso que Windows añade a AltGr.
/// </summary>
sealed class KeyboardCapture
{
    const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_CHAR = 0x102, WM_DEADCHAR = 0x103,
              WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105, WM_SYSCHAR = 0x106, WM_SYSDEADCHAR = 0x107;
    const int VK_CONTROL = 0x11, VK_MENU = 0x12, VK_PAUSE = 0x13, VK_F4 = 0x73, VK_NUMLOCK = 0x90, VK_SNAPSHOT = 0x2C;

    readonly HashSet<int> _down = [];
    readonly Action<byte[]> _send;

    public KeyboardCapture(Action<byte[]> send) => _send = send;

    /// <summary>Procesa un mensaje de ventana. Devuelve true si se ha consumido.</summary>
    public bool Process(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_CHAR or WM_SYSCHAR or WM_DEADCHAR or WM_SYSDEADCHAR:
                return true; // evita pitidos y la activación del menú con Alt
            case WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP:
                break;
            default:
                return false;
        }

        int vk = (int)wParam;
        long lp = lParam.ToInt64();
        int scan = (int)(lp >> 16) & 0xFF;
        bool extended = (lp & 0x01000000) != 0;
        bool release = msg is WM_KEYUP or WM_SYSKEYUP;

        // Alt+F4 sigue cerrando la ventana
        if (vk == VK_F4 && msg == WM_SYSKEYDOWN) return false;

        if (vk == VK_PAUSE)
        {
            if (!release) _send([0xE1, 0x1D, 0x45, 0xE1, 0x9D, 0xC5]);
            return true;
        }
        if (vk == VK_SNAPSHOT) return true; // Impr Pant: el BIOS no la usa
        if (vk == VK_NUMLOCK) extended = false; // Windows la marca como extendida, pero no lleva E0
        if (scan == 0) return true;

        // AltGr = Ctrl izquierdo falso + Alt derecho con la misma marca de tiempo
        if (vk == VK_CONTROL && !extended && !release && IsFollowedByAltGr(hwnd)) return true;

        int key = (extended ? 0xE000 : 0) | scan;
        if (release)
        {
            _down.Remove(key);
            Send(key, release: true);
        }
        else
        {
            _down.Add(key);
            Send(key, release: false);
        }
        return true;
    }

    /// <summary>Suelta todas las teclas pulsadas (al perder el foco, para que no se queden "pegadas").</summary>
    public void ReleaseAll()
    {
        foreach (int key in _down) Send(key, release: true);
        _down.Clear();
    }

    void Send(int key, bool release)
    {
        byte code = (byte)(key & 0x7F | (release ? 0x80 : 0));
        _send((key & 0xE000) != 0 ? [0xE0, code] : [code]);
    }

    static bool IsFollowedByAltGr(IntPtr hwnd)
    {
        if (!PeekMessage(out var next, hwnd, WM_KEYDOWN, WM_SYSKEYDOWN, PM_NOREMOVE)) return false;
        return next.message is WM_KEYDOWN or WM_SYSKEYDOWN
               && (int)next.wParam == VK_MENU
               && (next.lParam.ToInt64() & 0x01000000) != 0
               && next.time == GetMessageTime();
    }

    const uint PM_NOREMOVE = 0;

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hwnd;
        public int message;
        public IntPtr wParam;
        public IntPtr lParam;
        public int time;
        public int ptX, ptY;
    }

    [DllImport("user32.dll")]
    static extern bool PeekMessage(out MSG msg, IntPtr hwnd, int filterMin, int filterMax, uint remove);

    [DllImport("user32.dll")]
    static extern int GetMessageTime();
}
