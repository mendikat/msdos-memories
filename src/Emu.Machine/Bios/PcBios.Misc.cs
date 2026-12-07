using Emu.Core.Timing;
using Emu.Core.X86;
using Emu.Hardware;

namespace Emu.Machine.Bios;

/// <summary>INT 08h, 11h, 12h, 14h, 15h, 17h y 1Ah.</summary>
public sealed partial class PcBios
{
    const uint TicksPerDay = 0x1800B0;

    /// <summary>Tic del temporizador (18,2 Hz): contador de 40:6C con vuelta a medianoche.</summary>
    void Int08()
    {
        uint ticks = Mem.Read16(0x46C) | (uint)Mem.Read16(0x46E) << 16;
        if (++ticks >= TicksPerDay)
        {
            ticks = 0;
            SetBda8(0x70, 1);
        }
        SetBda16(0x6C, (ushort)ticks);
        SetBda16(0x6E, (ushort)(ticks >> 16));
        PollRedirector();
        EnsureMouseVector();
    }

    void SetTicksFromRtc()
    {
        var now = _m.Cmos.Now;
        uint ticks = (uint)(now.TimeOfDay.TotalSeconds * TicksPerDay / 86400.0);
        SetBda16(0x6C, (ushort)ticks);
        SetBda16(0x6E, (ushort)(ticks >> 16));
    }

    ScheduledEvent? _beepOff;

    /// <summary>Pitido del carácter BEL: 896 Hz durante 1/8 s por el altavoz (canal 2 del PIT), como el BIOS de IBM.</summary>
    void Beep()
    {
        var io = _m.Io;
        io.Out8(0x43, 0xB6);
        const int divisor = 1331; // 1193182 / 896
        io.Out8(0x42, divisor & 0xFF);
        io.Out8(0x42, divisor >> 8);
        io.Out8(0x61, (byte)(io.In8(0x61) | 0x03));
        _beepOff?.Cancel();
        // Solo se apaga si nadie ha vuelto a programar el altavoz mientras tanto (p. ej. un SOUND justo después)
        int version = _m.Pit.SpeakerVersion;
        _beepOff = _m.Scheduler.Schedule(_m.Scheduler.MsToTicks(125), () =>
        {
            if (_m.Pit.SpeakerVersion == version) io.Out8(0x61, (byte)(io.In8(0x61) & 0xFC));
        });
    }

    void Int11() => Cpu.AX = Bda16(0x10);

    void Int12() => Cpu.AX = Bda16(0x13);

    /// <summary>Puerto serie DX (0 = COM1) de los que existen, en el orden de 40:00; null si no hay.</summary>
    Emu.Hardware.Serial.Uart16550? SerialPort(int index) =>
        _m.SerialPorts.OfType<Emu.Hardware.Serial.Uart16550>().ElementAtOrDefault(index);

    /// <summary>INT 14h: puertos serie. AH=00h inicializar, 01h enviar, 02h recibir, 03h estado.</summary>
    void Int14()
    {
        if (SerialPort(Cpu.DX) is not { } uart)
        {
            Cpu.AH = 0x80; // tiempo agotado: no existe
            return;
        }
        switch (Cpu.AH)
        {
            case 0x00:
                uart.BiosInit(Cpu.AL);
                Cpu.AX = uart.BiosStatus;
                break;
            case 0x01:
            {
                bool sent = uart.BiosSend(Cpu.AL);
                Cpu.AH = (byte)((uart.BiosStatus >> 8) | (sent ? 0 : 0x80));
                break;
            }
            case 0x02:
            {
                bool got = uart.BiosReceive(out byte value);
                Cpu.AL = value;
                Cpu.AH = (byte)((uart.BiosStatus >> 8) & 0x1E | (got ? 0 : 0x80));
                break;
            }
            case 0x03:
                Cpu.AX = uart.BiosStatus;
                break;
            default:
                Cpu.AH = 0x80;
                break;
        }
    }

    /// <summary>INT 17h: impresora. AH=00h imprimir AL, 01h inicializar, 02h estado. AH = estado.</summary>
    void Int17()
    {
        if (Cpu.DX != 0 || _m.Parallel is not { } lpt)
        {
            Cpu.AH = 0x30; // sin impresora: no seleccionada y sin papel
            return;
        }
        if (Cpu.AH == 0x00) lpt.BiosPrint(Cpu.AL);
        Cpu.AH = lpt.BiosStatus;
    }

    /// <summary>INT 15h AH=84h: joystick. DX=0 botones (bits 4-7 de AL), DX=1 posiciones en AX, BX, CX y DX.</summary>
    void Joystick()
    {
        if (_m.GamePort is not { } port)
        {
            Cpu.AH = 0x86;
            SetCallerFlag(Cpu.CF, true);
            return;
        }
        if (Cpu.DX == 0) Cpu.AL = (byte)(port.In8(Emu.Hardware.GamePort.Port) & 0xF0);
        else
        {
            // Lo que contaría el bucle del BIOS de IBM: proporcional a la duración del pulso (≈ 0-255)
            ushort Count(int axis, bool connected) => connected ? (ushort)(port.PulseMs(axis) * 225) : (ushort)0;
            Cpu.AX = Count(0, port.ConnectedA);
            Cpu.BX = Count(1, port.ConnectedA);
            Cpu.CX = Count(2, port.ConnectedB);
            Cpu.DX = Count(3, port.ConnectedB);
        }
        SetCallerFlag(Cpu.CF, false);
    }

    static readonly bool TraceInt15 = Environment.GetEnvironmentVariable("EMU_TRACE_SPEAKER") == "1";

    void Int15()
    {
        if (TraceInt15 && Cpu.AH != 0x4F) Console.Error.WriteLine($"[INT 15h {_m.Scheduler.NowMs,10:F2} ms] AX={Cpu.AX:X4} CX={Cpu.CX:X4} DX={Cpu.DX:X4}");
        switch (Cpu.AH)
        {
            case 0x4F: // intercepción de teclado: procesar el scancode normalmente
                SetCallerFlag(Cpu.CF, true);
                break;
            case 0x90: // dispositivo ocupado
            case 0x91: // interrupción completa
                Cpu.AH = 0;
                SetCallerFlag(Cpu.CF, false);
                break;
            case 0x88 when Cpu.Model >= CpuModel.I80286: // memoria extendida en KB
                Cpu.AX = (ushort)_m.ExtendedMemoryKb;
                SetCallerFlag(Cpu.CF, false);
                break;
            case 0xE8 when Cpu.AL == 0x01 && Cpu.Model >= CpuModel.I80286:
            {
                // E801h: KB entre 1 y 16 MB, y bloques de 64 KB por encima de 16 MB
                int below16 = Math.Min(_m.ExtendedMemoryKb, 15 * 1024);
                int above16 = Math.Max(0, (_m.Memory.RamSize - 16 * 1024 * 1024) / 65536);
                Cpu.AX = Cpu.CX = (ushort)below16;
                Cpu.BX = Cpu.DX = (ushort)above16;
                SetCallerFlag(Cpu.CF, false);
                break;
            }
            case 0x87 when Cpu.Model >= CpuModel.I80286:
                BlockMove();
                break;
            case 0xC0:
                // Tabla de configuración del sistema en F000:E6F5
                Cpu.ES = RomSeg;
                Cpu.BX = ConfigTable;
                Cpu.AH = 0;
                SetCallerFlag(Cpu.CF, false);
                break;
            case 0x24 when Cpu.Model >= CpuModel.I80286: // puerta A20
                switch (Cpu.AL)
                {
                    case 0: Mem.A20Enabled = false; Cpu.AH = 0; break;
                    case 1: Mem.A20Enabled = true; Cpu.AH = 0; break;
                    case 2: Cpu.AL = (byte)(Mem.A20Enabled ? 1 : 0); Cpu.AH = 0; break;
                    case 3: Cpu.BX = 0x0003; Cpu.AH = 0; break;
                }
                SetCallerFlag(Cpu.CF, false);
                break;
            case 0x84: // joystick
                Joystick();
                break;
            case 0xC2 when Cpu.Model >= CpuModel.I80286: // ratón PS/2 (PcBios.Mouse.cs)
                Int15Mouse();
                break;
            default:
                // Incluye 89h (modo protegido) y lo demás que no hay
                Cpu.AH = 0x86;
                SetCallerFlag(Cpu.CF, true);
                break;
        }
    }

    /// <summary>
    /// Plazos de las esperas de INT 15h AH=86h en curso. Es una pila porque un manejador de interrupción puede
    /// hacer su propia espera mientras el programa interrumpido espera; la interior acaba siempre antes.
    /// </summary>
    readonly Stack<long> _waitDeadlines = new();

    /// <summary>INT 15h AH=86h: empieza a esperar CX:DX microsegundos.</summary>
    void WaitStart()
    {
        if (TraceInt15) Console.Error.WriteLine($"[INT 15h {_m.Scheduler.NowMs,10:F2} ms] AX={Cpu.AX:X4} CX={Cpu.CX:X4} DX={Cpu.DX:X4}");
        uint micros = (uint)Cpu.CX << 16 | Cpu.DX;
        _waitDeadlines.Push(_m.Scheduler.Now + _m.Scheduler.MsToTicks(micros / 1000.0));
    }

    /// <summary>Bucle de la espera: ZF=1 (y CF=0 para el llamador) cuando se ha cumplido el plazo.</summary>
    void WaitPoll()
    {
        bool done = _waitDeadlines.Count == 0 || _m.Scheduler.Now >= _waitDeadlines.Peek();
        Cpu.SetFlag(Cpu.ZF, done);
        if (!done) return;
        if (_waitDeadlines.Count > 0) _waitDeadlines.Pop();
        Cpu.AH = 0;
        SetCallerFlag(Cpu.CF, false);
    }

    void Int1A()
    {
        var cmos = _m.Cmos;
        switch (Cpu.AH)
        {
            case 0x00:
                Cpu.CX = Bda16(0x6E);
                Cpu.DX = Bda16(0x6C);
                Cpu.AL = Bda8(0x70);
                SetBda8(0x70, 0);
                break;
            case 0x01:
                SetBda16(0x6E, Cpu.CX);
                SetBda16(0x6C, Cpu.DX);
                SetBda8(0x70, 0);
                break;
            case 0x02:
            {
                var now = cmos.Now;
                Cpu.CH = CmosRtc.Bcd(now.Hour);
                Cpu.CL = CmosRtc.Bcd(now.Minute);
                Cpu.DH = CmosRtc.Bcd(now.Second);
                Cpu.DL = 0;
                SetCallerFlag(Cpu.CF, false);
                break;
            }
            case 0x03:
            {
                var now = cmos.Now;
                TrySetClock(() => new DateTime(now.Year, now.Month, now.Day,
                    CmosRtc.FromBcd(Cpu.CH), CmosRtc.FromBcd(Cpu.CL), CmosRtc.FromBcd(Cpu.DH)));
                break;
            }
            case 0x04:
            {
                var now = cmos.Now;
                Cpu.CH = CmosRtc.Bcd(now.Year / 100);
                Cpu.CL = CmosRtc.Bcd(now.Year % 100);
                Cpu.DH = CmosRtc.Bcd(now.Month);
                Cpu.DL = CmosRtc.Bcd(now.Day);
                SetCallerFlag(Cpu.CF, false);
                break;
            }
            case 0x05:
            {
                var now = cmos.Now;
                TrySetClock(() => new DateTime(CmosRtc.FromBcd(Cpu.CH) * 100 + CmosRtc.FromBcd(Cpu.CL),
                    CmosRtc.FromBcd(Cpu.DH), CmosRtc.FromBcd(Cpu.DL), now.Hour, now.Minute, now.Second));
                break;
            }
            default:
                SetCallerFlag(Cpu.CF, true); // alarmas no soportadas
                break;
        }
    }

    /// <summary>
    /// INT 15h AH=87h: copia CX palabras entre direcciones físicas descritas en una GDT en ES:SI
    /// (descriptor origen en +10h, destino en +18h). Se hace directamente, sin pasar a modo protegido.
    /// </summary>
    void BlockMove()
    {
        uint gdt = Linear(Cpu.ES, Cpu.SI);
        uint DescriptorBase(uint d) =>
            Mem.Read16(d + 2) | (uint)Mem.Read8(d + 4) << 16 | (uint)Mem.Read8(d + 7) << 24;

        uint source = DescriptorBase(gdt + 0x10);
        uint dest = DescriptorBase(gdt + 0x18);
        int bytes = Cpu.CX * 2;
        var memory = _m.Memory;
        bool a20 = memory.A20Enabled;
        memory.A20Enabled = true;
        for (int i = 0; i < bytes; i++) memory.Write8(dest + (uint)i, memory.Read8(source + (uint)i));
        memory.A20Enabled = a20;

        Cpu.AH = 0;
        SetCallerFlag(Cpu.CF, false);
        SetCallerFlag(Cpu.ZF, true);
    }

    void TrySetClock(Func<DateTime> build)
    {
        try
        {
            _m.Cmos.SetDateTime(build());
            SetCallerFlag(Cpu.CF, false);
        }
        catch (ArgumentOutOfRangeException)
        {
            SetCallerFlag(Cpu.CF, true);
        }
    }
}
