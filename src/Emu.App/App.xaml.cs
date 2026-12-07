using System.Runtime.InteropServices;
using System.Windows;

namespace Emu.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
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
