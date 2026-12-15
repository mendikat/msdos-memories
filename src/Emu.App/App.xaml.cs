using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace Emu.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // netcoredbg (el depurador de la extensión de C# de los editores derivados de VS Code) no entiende
        // «Run Without Debugging»: se engancha igual y el JIT deja de optimizar, con lo que la emulación va
        // unas 4 veces más lenta. La configuración rápida de launch.json pone esta variable: la aplicación
        // se vuelve a lanzar sola, ya sin depurador, y este proceso termina.
        if (Debugger.IsAttached && Environment.GetEnvironmentVariable("EMU_SIN_DEPURADOR") == "1"
            && Environment.ProcessPath is { } exe)
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
            foreach (var arg in e.Args) psi.ArgumentList.Add(arg);
            psi.Environment.Remove("EMU_SIN_DEPURADOR");
            Process.Start(psi);
            Environment.Exit(0);
        }

        // Temporizador del sistema a 1 ms para que el hilo de emulación duerma con precisión.
        timeBeginPeriod(1);
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        timeEndPeriod(1);
        base.OnExit(e);
    }

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint period);
}
