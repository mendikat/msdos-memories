using Emu.Core.Bus;
using Emu.Core.X86;

namespace Emu.Hardware;

/// <summary>
/// Pareja de PIC 8259A como en el PC/AT: maestro en 20h-21h (IRQ0-7) y esclavo en A0h-A1h (IRQ8-15)
/// en cascada sobre la IRQ2. Prioridad fija (IRQ0 la más alta), modo totalmente anidado.
/// </summary>
public sealed class DualPic : IIoDevice, IInterruptSource
{
    sealed class Chip
    {
        public byte Irr, Isr, Imr = 0xFF;
        public byte VectorBase;
        public int InitStep;      // 0 = operando; 2/3/4 = esperando ICW2/3/4
        public bool NeedIcw4, Single, AutoEoi, ReadIsr;

        /// <summary>IRQ local de mayor prioridad que puede interrumpir, o -1.</summary>
        public int Pending(byte extraRequests = 0)
        {
            int req = (Irr | extraRequests) & ~Imr;
            for (int i = 0; i < 8; i++)
            {
                int bit = 1 << i;
                if ((Isr & bit) != 0) return -1; // hay algo de igual o mayor prioridad en servicio
                if ((req & bit) != 0) return i;
            }
            return -1;
        }

        public void NonSpecificEoi()
        {
            for (int i = 0; i < 8; i++)
            {
                if ((Isr & (1 << i)) != 0)
                {
                    Isr &= (byte)~(1 << i);
                    return;
                }
            }
        }
    }

    readonly Chip _master = new() { VectorBase = 0x08 };
    readonly Chip _slave = new() { VectorBase = 0x70 };

    public void RegisterPorts(IoBus io)
    {
        io.Register(0x20, 2, this);
        io.Register(0xA0, 2, this);
    }

    /// <summary>Activa una petición de interrupción (flanco).</summary>
    public void RaiseIrq(int irq)
    {
        if (irq < 8) _master.Irr |= (byte)(1 << irq);
        else _slave.Irr |= (byte)(1 << (irq - 8));
        UpdateLine();
    }

    /// <summary>Estado para trazas: IRR/ISR/IMR y bases de vector de ambos chips.</summary>
    public string DebugState =>
        $"M irr={_master.Irr:X2} isr={_master.Isr:X2} imr={_master.Imr:X2} v={_master.VectorBase:X2} | " +
        $"E irr={_slave.Irr:X2} isr={_slave.Isr:X2} imr={_slave.Imr:X2} v={_slave.VectorBase:X2}";

    public void LowerIrq(int irq)
    {
        if (irq < 8) _master.Irr &= (byte)~(1 << irq);
        else _slave.Irr &= (byte)~(1 << (irq - 8));
        UpdateLine();
    }

    /// <summary>Copia de <see cref="HasPendingInterrupt"/> que se recalcula tras cada cambio de estado del PIC.</summary>
    public InterruptLine Line { get; } = new();

    InterruptLine? IInterruptSource.Line => Line;

    void UpdateLine() => Line.Pending = HasPendingInterrupt;

    byte SlaveCascade => _slave.Pending() >= 0 ? (byte)0x04 : (byte)0;

    // Se consulta antes de cada instrucción: lo normal es que no haya peticiones sin enmascarar, y eso se ve sin recorrer bits
    public bool HasPendingInterrupt =>
        ((_master.Irr & ~_master.Imr) | (_slave.Irr & ~_slave.Imr)) != 0 && _master.Pending(SlaveCascade) >= 0;

    public byte AcknowledgeInterrupt()
    {
        byte vector = Acknowledge();
        UpdateLine();
        return vector;
    }

    byte Acknowledge()
    {
        int irq = _master.Pending(SlaveCascade);
        if (irq < 0) return (byte)(_master.VectorBase + 7); // espuria

        if (irq == 2 && _slave.Pending() is var s and >= 0)
        {
            if (!_master.AutoEoi) _master.Isr |= 0x04;
            _slave.Irr &= (byte)~(1 << s);
            if (!_slave.AutoEoi) _slave.Isr |= (byte)(1 << s);
            return (byte)(_slave.VectorBase + s);
        }

        _master.Irr &= (byte)~(1 << irq);
        if (!_master.AutoEoi) _master.Isr |= (byte)(1 << irq);
        return (byte)(_master.VectorBase + irq);
    }

    public byte In8(ushort port)
    {
        var chip = port >= 0xA0 ? _slave : _master;
        if ((port & 1) == 1) return chip.Imr;
        return chip.ReadIsr ? chip.Isr : chip.Irr;
    }

    public void Out8(ushort port, byte value)
    {
        Write(port, value);
        UpdateLine();
    }

    void Write(ushort port, byte value)
    {
        var chip = port >= 0xA0 ? _slave : _master;
        if ((port & 1) == 0)
        {
            if ((value & 0x10) != 0)
            {
                // ICW1: empieza la inicialización
                chip.Imr = 0;
                chip.Isr = 0;
                chip.Irr = 0;
                chip.NeedIcw4 = (value & 0x01) != 0;
                chip.Single = (value & 0x02) != 0;
                chip.AutoEoi = false;
                chip.ReadIsr = false;
                chip.InitStep = 2;
            }
            else if ((value & 0x08) != 0)
            {
                // OCW3
                if ((value & 0x02) != 0) chip.ReadIsr = (value & 0x01) != 0;
            }
            else
            {
                // OCW2
                switch (value >> 5)
                {
                    case 1: case 5: chip.NonSpecificEoi(); break;            // EOI (con o sin rotación)
                    case 3: case 7: chip.Isr &= (byte)~(1 << (value & 7)); break; // EOI específico
                }
            }
            return;
        }

        switch (chip.InitStep)
        {
            case 2:
                chip.VectorBase = (byte)(value & 0xF8);
                chip.InitStep = chip.Single ? (chip.NeedIcw4 ? 4 : 0) : 3;
                break;
            case 3:
                chip.InitStep = chip.NeedIcw4 ? 4 : 0;
                break;
            case 4:
                chip.AutoEoi = (value & 0x02) != 0;
                chip.InitStep = 0;
                break;
            default:
                chip.Imr = value; // OCW1
                break;
        }
    }
}
