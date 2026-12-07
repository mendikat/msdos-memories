namespace Emu.Core.Timing;

/// <summary>
/// Reloj de la máquina y cola de eventos. El tiempo emulado se mide en "ticks" (una instrucción = un tick);
/// <see cref="TicksPerMs"/> fija cuántos ticks equivalen a un milisegundo emulado.
/// Todo se ejecuta en el hilo de emulación.
/// </summary>
public sealed class Scheduler
{
    readonly PriorityQueue<ScheduledEvent, long> _queue = new();

    public Scheduler(double ticksPerMs)
    {
        if (ticksPerMs <= 0) throw new ArgumentOutOfRangeException(nameof(ticksPerMs));
        TicksPerMs = ticksPerMs;
    }

    public double TicksPerMs { get; }

    /// <summary>Tiempo actual en ticks.</summary>
    public long Now;

    public double NowMs => Now / TicksPerMs;

    public long MsToTicks(double ms) => (long)(ms * TicksPerMs);

    /// <summary>Programa una acción dentro de <paramref name="delayTicks"/> ticks (mínimo 1).</summary>
    public ScheduledEvent Schedule(long delayTicks, Action action)
    {
        var ev = new ScheduledEvent(Now + Math.Max(1, delayTicks), action);
        _queue.Enqueue(ev, ev.Time);
        return ev;
    }

    /// <summary>Programa una acción en un instante absoluto en milisegundos emulados.</summary>
    public ScheduledEvent ScheduleAtMs(double ms, Action action) => Schedule((long)Math.Ceiling(ms * TicksPerMs) - Now, action);

    /// <summary>Instante del siguiente evento pendiente (long.MaxValue si no hay).</summary>
    public long NextEventTime
    {
        get
        {
            while (_queue.TryPeek(out var ev, out long time))
            {
                if (!ev.Cancelled) return time;
                _queue.Dequeue();
            }
            return long.MaxValue;
        }
    }

    /// <summary>Ejecuta los eventos cuyo instante ya ha llegado.</summary>
    public void RunDue()
    {
        while (_queue.TryPeek(out var ev, out long time) && time <= Now)
        {
            _queue.Dequeue();
            if (!ev.Cancelled) ev.Action();
        }
    }

    public void Clear() => _queue.Clear();
}

public sealed class ScheduledEvent(long time, Action action)
{
    public long Time { get; } = time;
    public Action Action { get; } = action;
    public bool Cancelled { get; private set; }
    public void Cancel() => Cancelled = true;
}
