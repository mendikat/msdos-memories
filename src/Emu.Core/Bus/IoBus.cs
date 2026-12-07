namespace Emu.Core.Bus;

/// <summary>Dispositivo en el espacio de puertos de E/S.</summary>
public interface IIoDevice
{
    byte In8(ushort port);
    void Out8(ushort port, byte value);
}

/// <summary>Espacio de E/S de 64K puertos. Los puertos sin dispositivo devuelven 0xFF (bus abierto).</summary>
public sealed class IoBus
{
    readonly IIoDevice?[] _ports = new IIoDevice?[0x10000];

    /// <summary>
    /// Se invoca en cada acceso a un puerto. En un PC cada acceso al bus ISA tarda ~1 µs, mucho más que una
    /// instrucción normal, y los programas lo usan como retardo (p. ej. para esperar al temporizador de la AdLib).
    /// La máquina lo usa para adelantar el reloj emulado.
    /// </summary>
    public Action? AccessDelay { get; set; }

    public void Register(ushort firstPort, int count, IIoDevice device)
    {
        for (int i = 0; i < count; i++) _ports[(ushort)(firstPort + i)] = device;
    }

    public void Unregister(ushort firstPort, int count)
    {
        for (int i = 0; i < count; i++) _ports[(ushort)(firstPort + i)] = null;
    }

    /// <summary>Depuración: se invoca tras cada acceso (puerto, valor, true si es escritura).</summary>
    public Action<ushort, byte, bool>? Trace { get; set; }

    public byte In8(ushort port)
    {
        AccessDelay?.Invoke();
        byte value = _ports[port]?.In8(port) ?? 0xFF;
        Trace?.Invoke(port, value, false);
        return value;
    }

    public void Out8(ushort port, byte value)
    {
        AccessDelay?.Invoke();
        _ports[port]?.Out8(port, value);
        Trace?.Invoke(port, value, true);
    }

    public ushort In16(ushort port) => (ushort)(In8(port) | (In8((ushort)(port + 1)) << 8));

    public void Out16(ushort port, ushort value)
    {
        Out8(port, (byte)value);
        Out8((ushort)(port + 1), (byte)(value >> 8));
    }
}
