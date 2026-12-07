using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>
/// Puerto 92h ("Fast A20" de los PS/2): bit 1 = A20, bit 0 = reinicio rápido de la CPU.
/// HIMEM.SYS lo usa como uno de sus métodos para activar la línea A20.
/// </summary>
public sealed class SystemControlPortA(Action<bool> setA20, Func<bool> getA20, Action reset) : IIoDevice
{
    public void RegisterPorts(IoBus io) => io.Register(0x92, 1, this);

    public byte In8(ushort port) => (byte)(getA20() ? 0x02 : 0x00);

    public void Out8(ushort port, byte value)
    {
        setA20((value & 0x02) != 0);
        if ((value & 0x01) != 0) reset();
    }
}
