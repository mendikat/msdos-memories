using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>
/// Los dos controladores DMA 8237 de un AT: el maestro (canales de 8 bits 0-3, puertos 00h-0Fh) y el esclavo
/// (canales de 16 bits 4-7, puertos C0h-DEh, de dos en dos), con sus registros de página (80h-8Fh).
/// Los dispositivos piden bytes con <see cref="Read"/>; el contador y la dirección avanzan como en el chip,
/// así los programas que leen la posición de la transferencia (puertos 02h/03h, C4h/C6h...) la ven moverse.
/// En los canales de 16 bits la dirección y la cuenta son de palabras: la dirección física es
/// (página AND FEh) · 64 K + dirección · 2, dentro de bloques de 128 KB.
/// </summary>
public sealed class Dma8237 : IIoDevice
{
    sealed class Channel
    {
        public ushort BaseAddress, Address, BaseCount, Count;
        public byte Page, Mode;
        public bool Masked = true;
        public bool AutoInit => (Mode & 0x10) != 0;
        public bool Decrement => (Mode & 0x20) != 0;
    }

    /// <summary>Puerto de página (81h-8Fh, índice bajo) → canal.</summary>
    static readonly int[] PagePortToChannel = [-1, 2, 3, 1, -1, -1, -1, 0, -1, 6, 7, 5, -1, -1, -1, 4];

    readonly MemoryBus _memory;
    readonly Channel[] _channels = [new(), new(), new(), new(), new(), new(), new(), new()];
    readonly byte[] _pageRegs = new byte[16];
    readonly bool[] _flipFlop = new bool[2]; // por controlador; false = byte bajo
    readonly byte[] _status = new byte[2];   // bits 0-3: fin de cuenta alcanzado

    public Dma8237(MemoryBus memory) => _memory = memory;

    public void RegisterPorts(IoBus io)
    {
        io.Register(0x00, 16, this);
        io.Register(0x81, 15, this); // 80h es el puerto de códigos POST: se deja libre
        io.Register(0xC0, 32, this);
    }

    /// <summary>El canal está listo para transferir (desenmascarado).</summary>
    public bool IsActive(int channel) => !_channels[channel].Masked;

    /// <summary>Unidades (bytes o palabras) que faltan en la transferencia del canal (contador + 1).</summary>
    public int Remaining(int channel) => _channels[channel].Count + 1;

    /// <summary>
    /// Transfiere hasta <c>destination.Length</c> bytes de memoria al dispositivo. Devuelve cuántos se leyeron:
    /// menos si el canal está enmascarado o llega al final de cuenta sin autoinicialización. Los canales 4-7
    /// transfieren palabras: hacen falta dos bytes de sitio por cada una.
    /// </summary>
    public int Read(int channel, Span<byte> destination)
    {
        var ch = _channels[channel];
        bool word = channel >= 4;
        int unit = word ? 2 : 1;
        int done = 0;
        while (done + unit <= destination.Length && !ch.Masked)
        {
            if (word)
            {
                uint linear = (uint)(ch.Page & 0xFE) << 16 | (uint)ch.Address << 1;
                destination[done++] = _memory.Read8(linear);
                destination[done++] = _memory.Read8(linear + 1);
            }
            else
            {
                uint linear = (uint)ch.Page << 16 | ch.Address;
                destination[done++] = _memory.Read8(linear);
                Dump?.WriteByte(destination[done - 1]);
            }
            ch.Address = (ushort)(ch.Decrement ? ch.Address - 1 : ch.Address + 1);
            if (ch.Count-- == 0)
            {
                _status[channel >> 2] |= (byte)(1 << (channel & 3));
                if (ch.AutoInit)
                {
                    ch.Address = ch.BaseAddress;
                    ch.Count = ch.BaseCount;
                }
                else
                {
                    ch.Masked = true;
                    ch.Count = 0xFFFF;
                }
            }
        }
        return done;
    }

    /// <summary>
    /// Puerto → (controlador, registro 0-15 como en el maestro). En el esclavo cada registro ocupa dos puertos.
    /// </summary>
    static (int Controller, int Register) Decode(ushort port) =>
        port < 0x10 ? (0, port) : (1, (port - 0xC0) >> 1);

    public byte In8(ushort port)
    {
        if (port is >= 0x80 and < 0xC0) return _pageRegs[port & 0x0F];
        if (port >= 0xC0 && (port & 1) != 0) return 0xFF;
        var (ctl, reg) = Decode(port);
        if (reg < 8)
        {
            var ch = _channels[ctl * 4 + (reg >> 1)];
            ushort value = (reg & 1) == 0 ? ch.Address : ch.Count;
            byte result = _flipFlop[ctl] ? (byte)(value >> 8) : (byte)value;
            _flipFlop[ctl] = !_flipFlop[ctl];
            return result;
        }
        if (reg == 0x08)
        {
            byte status = _status[ctl];
            _status[ctl] &= 0xF0; // leer el estado borra los bits de fin de cuenta
            return status;
        }
        return 0xFF;
    }

    static readonly bool Trace = Environment.GetEnvironmentVariable("EMU_TRACE_DMA") == "1";

    /// <summary>Copia de cada byte transferido (para diagnóstico: EMU_DMA_DUMP=fichero).</summary>
    static readonly FileStream? Dump = Environment.GetEnvironmentVariable("EMU_DMA_DUMP") is { Length: > 0 } path ? File.Create(path) : null;

    public void Out8(ushort port, byte value)
    {
        if (Trace && port != 0x80) Console.Error.WriteLine($"[DMA] OUT {port:X2},{value:X2}");
        if (port is >= 0x80 and < 0xC0)
        {
            _pageRegs[port & 0x0F] = value;
            int ch = PagePortToChannel[port & 0x0F];
            if (ch >= 0) _channels[ch].Page = value;
            return;
        }
        if (port >= 0xC0 && (port & 1) != 0) return;
        var (ctl, reg) = Decode(port);
        int first = ctl * 4;
        if (reg < 8)
        {
            var ch = _channels[first + (reg >> 1)];
            bool address = (reg & 1) == 0;
            ushort old = address ? ch.BaseAddress : ch.BaseCount;
            ushort updated = _flipFlop[ctl] ? (ushort)((old & 0x00FF) | value << 8) : (ushort)((old & 0xFF00) | value);
            _flipFlop[ctl] = !_flipFlop[ctl];
            if (address) ch.BaseAddress = ch.Address = updated;
            else ch.BaseCount = ch.Count = updated;
            return;
        }
        switch (reg)
        {
            case 0x0A: _channels[first + (value & 3)].Masked = (value & 0x04) != 0; break; // máscara de un canal
            case 0x0B: _channels[first + (value & 3)].Mode = value; break;
            case 0x0C: _flipFlop[ctl] = false; break;
            case 0x0D: // borrado maestro
                _flipFlop[ctl] = false;
                _status[ctl] = 0;
                for (int i = 0; i < 4; i++) _channels[first + i].Masked = true;
                break;
            case 0x0E: for (int i = 0; i < 4; i++) _channels[first + i].Masked = false; break;
            case 0x0F: for (int i = 0; i < 4; i++) _channels[first + i].Masked = (value & (1 << i)) != 0; break;
        }
    }
}
