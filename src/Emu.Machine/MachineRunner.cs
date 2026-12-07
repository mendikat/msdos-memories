using System.Collections.Concurrent;
using System.Diagnostics;

namespace Emu.Machine;

/// <summary>
/// Ejecuta la máquina en su propio hilo, sincronizada con el reloj real: cada milisegundo real
/// corresponde a <see cref="MachineOptions.CyclesPerMs"/> ticks emulados. Las órdenes desde la
/// interfaz (reinicios, cambio de disquete) se encolan con <see cref="Post"/> y se ejecutan entre rodajas.
/// </summary>
public sealed class MachineRunner : IDisposable
{
    const double SliceMs = 1.0;
    const double MaxLagMs = 100.0;

    readonly PcMachine _machine;
    readonly ConcurrentQueue<Action<PcMachine>> _commands = new();
    Thread? _thread;
    volatile bool _stop;

    public MachineRunner(PcMachine machine) => _machine = machine;

    public PcMachine Machine => _machine;

    public bool IsRunning => _thread is { IsAlive: true };

    /// <summary>Pausa la emulación (el tiempo emulado se detiene).</summary>
    public bool Paused { get; set; }

    /// <summary>Millones de instrucciones por segundo real, medidas en el último segundo.</summary>
    public double Mips { get; private set; }

    /// <summary>
    /// Porcentaje de la velocidad de CPU configurada que el anfitrión consigue dar (100 = toda). El tiempo emulado
    /// sigue siempre al reloj real: si el anfitrión no da abasto, la CPU ejecuta menos instrucciones por milisegundo
    /// (como "cycles=auto" de DOSBox) en lugar de ralentizar temporizadores, juegos y sonido.
    /// </summary>
    public double SpeedPercent { get; private set; } = 100;

    /// <summary>
    /// Fracción de la velocidad de CPU configurada que se usa (0-1): frena la CPU emulada sin frenar el tiempo,
    /// para los juegos que van demasiado deprisa. Con 0 la CPU no avanza, pero los relojes siguen. Se cambia en marcha.
    /// </summary>
    public double Throttle
    {
        get => _throttle;
        set => _throttle = (float)Math.Clamp(value, 0, 1);
    }
    volatile float _throttle = 1;

    /// <summary>
    /// Avance rápido: la máquina entera (CPU, temporizadores, sonido) va tan deprisa como pueda el anfitrión, sin
    /// esperar al reloj real. Para instalaciones y esperas largas.
    /// </summary>
    public bool FastForward { get => _fastForward; set => _fastForward = value; }
    volatile bool _fastForward;

    /// <summary>Milisegundos emulados por milisegundo real en el último segundo (1 = tiempo real; más en avance rápido).</summary>
    public double TimeRate { get; private set; } = 1;

    /// <summary>Error no controlado dentro de la emulación (se notifica en el hilo de emulación).</summary>
    public event Action<Exception>? Faulted;

    public void Start()
    {
        if (IsRunning) return;
        _stop = false;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Emulación", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(2000);
        _thread = null;
    }

    /// <summary>Encola una acción para ejecutarla en el hilo de emulación.</summary>
    public void Post(Action<PcMachine> command) => _commands.Enqueue(command);

    void Loop()
    {
        var clock = Stopwatch.StartNew();
        double emulatedMs = 0;
        long ticksPerSlice = (long)(_machine.Options.CyclesPerMs * SliceMs);
        double budget = ticksPerSlice; // instrucciones por rodaja que el anfitrión puede ejecutar a tiempo
        double tickCostMs = 0;
        long lastInstructions = _machine.Cpu.InstructionCount;
        double lastReport = 0, budgetSum = 0, lastEmulated = 0;
        int slices = 0;

        if (OperatingSystem.IsWindows()) timeBeginPeriod(1); // Sleep(1) duerme 1 ms y no los 15,6 ms por defecto
        try
        {
            while (!_stop)
            {
                while (_commands.TryDequeue(out var command)) command(_machine);

                double realMs = clock.Elapsed.TotalMilliseconds;
                if (Paused)
                {
                    emulatedMs = realMs;
                    lastEmulated = _machine.Scheduler.NowMs;
                    Thread.Sleep(10);
                    continue;
                }

                if (FastForward)
                {
                    // Sin esperar al reloj: rodajas completas seguidas, durante unos 10 ms reales antes de atender órdenes
                    double until = realMs + 10;
                    while (clock.Elapsed.TotalMilliseconds < until && FastForward && !_stop)
                    {
                        _machine.Run(ticksPerSlice);
                        emulatedMs += SliceMs;
                        budgetSum += ticksPerSlice;
                        slices++;
                    }
                    if (emulatedMs < clock.Elapsed.TotalMilliseconds) emulatedMs = clock.Elapsed.TotalMilliseconds;
                }
                else if (realMs - emulatedMs > MaxLagMs) emulatedMs = realMs - MaxLagMs; // parón del anfitrión (depurador, suspensión)

                if (FastForward) { }
                else if (emulatedMs < realMs)
                {
                    // Cada rodaja es 1 ms emulado: las instrucciones que quepan (con el freno, si lo hay) y el resto en espera
                    long run = Math.Min((long)(ticksPerSlice * _throttle), (long)budget);
                    long start = clock.ElapsedTicks;
                    _machine.Run(run);
                    long spent = clock.ElapsedTicks - start;
                    if (run < ticksPerSlice) _machine.Idle(ticksPerSlice - run);
                    emulatedMs += SliceMs;
                    budgetSum += Math.Min(ticksPerSlice, (long)budget); // el freno pedido no cuenta como falta de velocidad
                    slices++;

                    // Coste medio por tick (las esperas en HLT salen casi gratis) → ticks que caben en una fracción de cada
                    // milisegundo real. Solo cuenta lo que tarda en ejecutar: el retraso acumulado no sirve de medida, porque
                    // incluye lo que se pasa de más Thread.Sleep y la carga de otros hilos, y recortaba la CPU sin motivo.
                    // Con un freno fuerte se ejecuta tan poco que la medida no es fiable: se mantiene la anterior
                    if (run >= ticksPerSlice / 20)
                    {
                        double costMs = spent * 1000.0 / Stopwatch.Frequency / Math.Max(1, run);
                        tickCostMs = tickCostMs == 0 ? costMs : tickCostMs + (costMs - tickCostMs) * 0.02;
                        budget = Math.Clamp(Share * SliceMs / tickCostMs, ticksPerSlice * MinBudget, ticksPerSlice);
                    }
                }
                else
                {
                    Thread.Sleep(1);
                }

                if (realMs - lastReport >= 1000)
                {
                    long instructions = _machine.Cpu.InstructionCount;
                    Mips = (instructions - lastInstructions) / ((realMs - lastReport) * 1000.0);
                    SpeedPercent = slices == 0 ? 100 : budgetSum * 100 / (slices * (double)ticksPerSlice);
                    TimeRate = (_machine.Scheduler.NowMs - lastEmulated) / (realMs - lastReport);
                    lastEmulated = _machine.Scheduler.NowMs;
                    budgetSum = 0;
                    slices = 0;
                    lastInstructions = instructions;
                    lastReport = realMs;
                }
            }
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(ex);
        }
        finally
        {
            if (OperatingSystem.IsWindows()) timeEndPeriod(1);
        }
    }

    // Fracción de cada milisegundo real que puede usar la CPU emulada (el resto, para la máquina y el sistema) y
    // mínimo de instrucciones por rodaja.
    const double Share = 0.9, MinBudget = 0.05;

    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    public void Dispose()
    {
        Stop();
        _machine.Dispose();
    }
}
