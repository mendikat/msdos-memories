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
        double lastReport = 0, budgetSum = 0;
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
                    Thread.Sleep(10);
                    continue;
                }

                if (realMs - emulatedMs > MaxLagMs) emulatedMs = realMs - MaxLagMs; // parón del anfitrión (depurador, suspensión)

                if (emulatedMs < realMs)
                {
                    // Cada rodaja es 1 ms emulado: las instrucciones que quepan y el resto en espera
                    long run = Math.Min(ticksPerSlice, (long)budget);
                    long start = clock.ElapsedTicks;
                    _machine.Run(run);
                    long spent = clock.ElapsedTicks - start;
                    if (run < ticksPerSlice) _machine.Idle(ticksPerSlice - run);
                    emulatedMs += SliceMs;
                    budgetSum += run;
                    slices++;

                    // Coste medio por tick (las esperas en HLT salen casi gratis) → ticks que caben en una fracción de cada
                    // milisegundo real. Solo cuenta lo que tarda en ejecutar: el retraso acumulado no sirve de medida, porque
                    // incluye lo que se pasa de más Thread.Sleep y la carga de otros hilos, y recortaba la CPU sin motivo.
                    double costMs = spent * 1000.0 / Stopwatch.Frequency / Math.Max(1, run);
                    tickCostMs = tickCostMs == 0 ? costMs : tickCostMs + (costMs - tickCostMs) * 0.02;
                    budget = Math.Clamp(Share * SliceMs / tickCostMs, ticksPerSlice * MinBudget, ticksPerSlice);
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
