using System.Runtime.InteropServices;

namespace Emu.App;

/// <summary>
/// Resolución del monitor en pantalla completa, como "fullresolution" de DOSBox. El cambio se hace con
/// CDS_FULLSCREEN: es temporal y Windows vuelve a la del escritorio si el programa termina sin restaurarla.
/// </summary>
static class DisplayModes
{
    /// <summary>Nombre de dispositivo (\\.\DISPLAY1...) del monitor donde está la ventana.</summary>
    public static string? MonitorOf(IntPtr hwnd)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfoEx { cbSize = Marshal.SizeOf<MonitorInfoEx>() };
        return GetMonitorInfo(monitor, ref info) ? info.szDevice : null;
    }

    /// <summary>Resoluciones de 32 bits de al menos 640×480 que admite el monitor, de menor a mayor.</summary>
    public static IReadOnlyList<(int Width, int Height)> Available(string? device)
    {
        var modes = new SortedSet<(int, int)>();
        var mode = NewDevMode();
        for (int i = 0; EnumDisplaySettings(device, i, ref mode); i++)
            if (mode.dmBitsPerPel == 32 && mode.dmPelsWidth >= 640 && mode.dmPelsHeight >= 480)
                modes.Add(((int)mode.dmPelsWidth, (int)mode.dmPelsHeight));
        return [.. modes];
    }

    /// <summary>Resolución actual del escritorio en ese monitor.</summary>
    public static (int Width, int Height)? Current(string? device)
    {
        var mode = NewDevMode();
        return EnumDisplaySettings(device, EnumCurrentSettings, ref mode) ? ((int)mode.dmPelsWidth, (int)mode.dmPelsHeight) : null;
    }

    /// <summary>Cambia la resolución del monitor (temporalmente). Devuelve un mensaje de error, o null si se cambió.</summary>
    public static string? Apply(string? device, int width, int height)
    {
        var mode = NewDevMode();
        mode.dmPelsWidth = (uint)width;
        mode.dmPelsHeight = (uint)height;
        mode.dmBitsPerPel = 32;
        mode.dmFields = DmPelsWidth | DmPelsHeight | DmBitsPerPel;
        int result = ChangeDisplaySettingsEx(device, ref mode, IntPtr.Zero, CdsFullScreen, IntPtr.Zero);
        return result == 0 ? null : T($"El monitor no admite {width} × {height} (código {result}).");
    }

    /// <summary>Vuelve a la resolución del escritorio.</summary>
    public static void Restore(string? device) => ChangeDisplaySettingsEx(device, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);

    static DevMode NewDevMode() => new() { dmSize = (ushort)Marshal.SizeOf<DevMode>(), dmDeviceName = "", dmFormName = "" };

    const int EnumCurrentSettings = -1;
    const uint CdsFullScreen = 0x04, MonitorDefaultToNearest = 2;
    const uint DmBitsPerPel = 0x40000, DmPelsWidth = 0x80000, DmPelsHeight = 0x100000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfoEx
    {
        public int cbSize;
        public int rcMonitorLeft, rcMonitorTop, rcMonitorRight, rcMonitorBottom;
        public int rcWorkLeft, rcWorkTop, rcWorkRight, rcWorkBottom;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW")]
    static extern bool EnumDisplaySettings(string? device, int modeNum, ref DevMode mode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    static extern int ChangeDisplaySettingsEx(string? device, ref DevMode mode, IntPtr hwnd, uint flags, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    static extern int ChangeDisplaySettingsEx(string? device, IntPtr mode, IntPtr hwnd, uint flags, IntPtr param);

    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
}
