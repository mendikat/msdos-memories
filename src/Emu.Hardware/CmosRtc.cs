using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>
/// CMOS y reloj de tiempo real MC146818 (puertos 70h/71h). La hora se toma del sistema anfitrión;
/// si DOS la cambia se guarda como desplazamiento, sin tocar el reloj de Windows.
/// </summary>
public sealed class CmosRtc : IIoDevice
{
    readonly byte[] _ram = new byte[128];
    int _index;
    TimeSpan _offset = TimeSpan.Zero;

    public CmosRtc(int baseMemoryKb, int extendedMemoryKb, byte floppyTypes, byte hardDiskType)
    {
        _ram[0x0A] = 0x26;          // divisor 32 kHz, frecuencia 1024 Hz
        _ram[0x0B] = 0x02;          // 24 h, BCD
        _ram[0x0D] = 0x80;          // batería correcta
        _ram[0x10] = floppyTypes;   // nibble alto = A:, bajo = B:
        _ram[0x12] = hardDiskType;
        _ram[0x14] = 0x0D;          // equipo: disquete, VGA/EGA, coprocesador no
        _ram[0x15] = (byte)baseMemoryKb;
        _ram[0x16] = (byte)(baseMemoryKb >> 8);
        _ram[0x17] = _ram[0x30] = (byte)extendedMemoryKb;
        _ram[0x18] = _ram[0x31] = (byte)(extendedMemoryKb >> 8);
        UpdateChecksum();
    }

    public void RegisterPorts(IoBus io) => io.Register(0x70, 2, this);

    /// <summary>Fecha y hora vistas por la máquina emulada.</summary>
    public DateTime Now => DateTime.Now + _offset;

    public byte Read(int register)
    {
        var now = Now;
        return register switch
        {
            0x00 => Bcd(now.Second),
            0x02 => Bcd(now.Minute),
            0x04 => Bcd(now.Hour),
            0x06 => (byte)((int)now.DayOfWeek + 1),
            0x07 => Bcd(now.Day),
            0x08 => Bcd(now.Month),
            0x09 => Bcd(now.Year % 100),
            0x32 => Bcd(now.Year / 100),
            0x0A => (byte)(_ram[0x0A] & 0x7F), // nunca "actualizando"
            0x0C => 0,
            _ => _ram[register & 0x7F],
        };
    }

    public void Write(int register, byte value)
    {
        var now = Now;
        int v = FromBcd(value);
        try
        {
            DateTime? changed = register switch
            {
                0x00 => now.AddSeconds(v - now.Second),
                0x02 => now.AddMinutes(v - now.Minute),
                0x04 => now.AddHours(v - now.Hour),
                0x07 => now.AddDays(v - now.Day),
                0x08 => now.AddMonths(v - now.Month),
                0x09 => now.AddYears(v - now.Year % 100),
                0x32 => now.AddYears((v - now.Year / 100) * 100),
                _ => null,
            };
            if (changed is { } c)
            {
                _offset += c - now;
                return;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            return; // fecha imposible: se ignora
        }

        if (register is 0x0C or 0x0D) return; // solo lectura
        _ram[register & 0x7F] = value;
        if (register is >= 0x10 and < 0x2E) UpdateChecksum();
    }

    /// <summary>Fija la hora completa (INT 1Ah AH=03h/05h).</summary>
    public void SetDateTime(DateTime value) => _offset = value - DateTime.Now;

    public byte In8(ushort port) => port == 0x71 ? Read(_index) : (byte)0xFF;

    public void Out8(ushort port, byte value)
    {
        if (port == 0x70) _index = value & 0x7F;
        else Write(_index, value);
    }

    void UpdateChecksum()
    {
        int sum = 0;
        for (int i = 0x10; i < 0x2E; i++) sum += _ram[i];
        _ram[0x2E] = (byte)(sum >> 8);
        _ram[0x2F] = (byte)sum;
    }

    public static byte Bcd(int v) => (byte)(((v / 10) << 4) | (v % 10));

    public static int FromBcd(byte v) => (v >> 4) * 10 + (v & 0x0F);
}
