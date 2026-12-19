using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Emu.App;

/// <summary>Carpetas en el Explorador de Windows.</summary>
static class Shell
{
    public static void OpenFolder(string folder) =>
        Process.Start(new ProcessStartInfo { FileName = RealPath(folder), UseShellExecute = true });

    /// <summary>
    /// Instalada desde Microsoft Store, lo que la aplicación escribe en %APPDATA% va en realidad a la carpeta del
    /// paquete y solo ella lo ve en su sitio: al Explorador hay que darle la ruta verdadera.
    /// </summary>
    static string RealPath(string folder)
    {
        if (PackageFamily is not { } family) return folder;
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string relative = Path.GetRelativePath(roaming, folder);
        if (relative.StartsWith("..") || Path.IsPathRooted(relative)) return folder;
        string real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", family, "LocalCache", "Roaming", relative);
        return Directory.Exists(real) ? real : folder;
    }

    /// <summary>Nombre de familia del paquete MSIX, o null si la aplicación no está empaquetada.</summary>
    static string? PackageFamily
    {
        get
        {
            uint length = 256;
            var name = new char[length];
            return GetCurrentPackageFamilyName(ref length, name) == 0 ? new string(name, 0, (int)length - 1) : null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetCurrentPackageFamilyName(ref uint length, [Out] char[] name);
}
