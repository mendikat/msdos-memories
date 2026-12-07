using Emu.Core.Bus;
using Emu.Core.Timing;

namespace Emu.Hardware.Serial;

/// <summary>
/// Lo que hay conectado a un puerto serie: un ratón, un módem, otro PC por la red... Todo se llama desde el hilo de
/// emulación, a la velocidad del puerto (un byte por tiempo de carácter como mucho).
/// </summary>
public interface ISerialPeer
{
    /// <summary>El PC ha enviado un byte.</summary>
    void Transmit(byte value);

    /// <summary>Han cambiado las líneas DTR o RTS del PC.</summary>
    void SetModemControl(bool dtr, bool rts);

    /// <summary>Siguiente byte para el PC, si hay.</summary>
    bool TryReceive(out byte value);

    /// <summary>Líneas de entrada, con la distribución del registro MSR: CTS 10h, DSR 20h, RI 40h, DCD 80h.</summary>
    byte ModemStatus { get; }

    /// <summary>Se llama en cada sondeo del puerto, con el tiempo emulado (temporizadores del dispositivo).</summary>
    void Poll(double nowMs) { }
}

/// <summary>
/// UART 16550A de un puerto COM (8 registros a partir de 3F8h, 2F8h...). Divisor de velocidad, formato de la trama,
/// FIFO de 16 bytes con nivel de disparo, interrupciones (estado de línea, dato recibido, tiempo de espera de la FIFO,
/// transmisor vacío y estado del módem; la salida OUT2 del MCR habilita la línea IRQ, como en el PC), líneas del
/// módem y modo de bucle local. Los bytes se envían y reciben al ritmo de la velocidad programada.
/// </summary>
public sealed class Uart16550 : IIoDevice
{
    public const double ClockHz = 1_843_200;

    readonly Scheduler _scheduler;
    readonly Action _raiseIrq, _lowerIrq;
    readonly Queue<byte> _rx = new(), _tx = new();

    ushort _divisor = 12; // 9600 bit/s
    byte _ier, _lcr, _mcr, _scr, _msr, _fcr;
    bool _overrun, _thrInterrupt, _shifting, _irqHigh, _rxTimeout;
    double _lastRxMs;
    ScheduledEvent? _txDone, _poll;

    public Uart16550(ushort basePort, int irq, Scheduler scheduler, Action raiseIrq, Action lowerIrq)
    {
        BasePort = basePort;
        Irq = irq;
        _scheduler = scheduler;
        _raiseIrq = raiseIrq;
        _lowerIrq = lowerIrq;
    }

    public ushort BasePort { get; }
    public int Irq { get; }

    ISerialPeer? _peer;

    /// <summary>Lo que hay conectado (null: nada; el puerto existe pero no contesta nadie).</summary>
    public ISerialPeer? Peer
    {
        get => _peer;
        set
        {
            _peer = value;
            _peer?.SetModemControl(Dtr, Rts);
            UpdateModemStatus();
            SchedulePoll();
        }
    }

    public void RegisterPorts(IoBus io) => io.Register(BasePort, 8, this);

    bool Dlab => (_lcr & 0x80) != 0;
    bool FifoEnabled => (_fcr & 0x01) != 0;
    bool Loopback => (_mcr & 0x10) != 0;
    public bool Dtr => (_mcr & 0x01) != 0;
    public bool Rts => (_mcr & 0x02) != 0;
    bool Out2 => (_mcr & 0x08) != 0;
    int RxCapacity => FifoEnabled ? 16 : 1;
    int TxCapacity => FifoEnabled ? 16 : 1;
    int RxTrigger => FifoEnabled ? (_fcr >> 6) switch { 0 => 1, 1 => 4, 2 => 8, _ => 14 } : 1;

    /// <summary>Velocidad programada en bit/s.</summary>
    public double BitsPerSecond => ClockHz / 16 / (_divisor == 0 ? 65536 : _divisor);

    /// <summary>Tiempo de un carácter (bit de inicio, datos, paridad y parada) en ms.</summary>
    public double CharMs
    {
        get
        {
            int bits = 1 + 5 + (_lcr & 3) + ((_lcr & 0x08) != 0 ? 1 : 0) + ((_lcr & 0x04) != 0 ? 2 : 1);
            return bits * 1000.0 / BitsPerSecond;
        }
    }

    public byte In8(ushort port)
    {
        switch (port - BasePort)
        {
            case 0:
                if (Dlab) return (byte)_divisor;
                return ReadRbr();
            case 1:
                return Dlab ? (byte)(_divisor >> 8) : _ier;
            case 2:
            {
                byte iir = Iir();
                if ((iir & 0x0F) == 0x02) _thrInterrupt = false; // leer el IIR con THRE como causa la borra
                UpdateIrq();
                return iir;
            }
            case 3: return _lcr;
            case 4: return _mcr;
            case 5:
            {
                byte lsr = Lsr();
                _overrun = false;
                UpdateIrq();
                return lsr;
            }
            case 6:
            {
                byte msr = _msr;
                _msr &= 0xF0; // leer borra los bits de cambio
                UpdateIrq();
                return msr;
            }
            default: return _scr;
        }
    }

    public void Out8(ushort port, byte value)
    {
        switch (port - BasePort)
        {
            case 0:
                if (Dlab) _divisor = (ushort)((_divisor & 0xFF00) | value);
                else WriteThr(value);
                break;
            case 1:
                if (Dlab) _divisor = (ushort)((_divisor & 0x00FF) | value << 8);
                else
                {
                    bool enablingThre = (value & 0x02) != 0 && (_ier & 0x02) == 0;
                    _ier = (byte)(value & 0x0F);
                    // Activar la interrupción con el transmisor vacío la provoca enseguida
                    if (enablingThre && _tx.Count == 0) _thrInterrupt = true;
                    UpdateIrq();
                }
                break;
            case 2:
                if ((value & 0x01) != (_fcr & 0x01)) { _rx.Clear(); _tx.Clear(); }
                if ((value & 0x02) != 0) { _rx.Clear(); _rxTimeout = false; }
                if ((value & 0x04) != 0) _tx.Clear();
                _fcr = (byte)(value & 0xC9);
                UpdateIrq();
                break;
            case 3:
                _lcr = value;
                break;
            case 4:
            {
                bool dtr = Dtr, rts = Rts;
                _mcr = (byte)(value & 0x1F);
                if ((dtr != Dtr || rts != Rts) && !Loopback) _peer?.SetModemControl(Dtr, Rts);
                UpdateModemStatus();
                UpdateIrq();
                SchedulePoll();
                break;
            }
            case 7:
                _scr = value;
                break;
        }
    }

    byte ReadRbr()
    {
        byte value = _rx.Count > 0 ? _rx.Dequeue() : (byte)0;
        _rxTimeout = false;
        UpdateIrq();
        return value;
    }

    void WriteThr(byte value)
    {
        _thrInterrupt = false;
        if (_tx.Count < TxCapacity) _tx.Enqueue(value);
        StartShift();
        UpdateIrq();
    }

    void StartShift()
    {
        if (_shifting || _tx.Count == 0) return;
        _shifting = true;
        byte value = _tx.Dequeue();
        if (_tx.Count == 0) _thrInterrupt = true; // el registro de retención queda libre
        _txDone = _scheduler.Schedule(Math.Max(1, _scheduler.MsToTicks(CharMs)), () => FinishShift(value));
    }

    void FinishShift(byte value)
    {
        _shifting = false;
        if (Loopback) Receive(value);
        else _peer?.Transmit(value);
        StartShift();
        UpdateIrq();
    }

    void Receive(byte value)
    {
        if (_rx.Count >= RxCapacity)
        {
            _overrun = true;
            return;
        }
        _rx.Enqueue(value);
        _lastRxMs = _scheduler.NowMs;
        _rxTimeout = false;
    }

    byte Lsr()
    {
        int lsr = 0;
        if (_rx.Count > 0) lsr |= 0x01;
        if (_overrun) lsr |= 0x02;
        if (_tx.Count == 0) lsr |= 0x20;               // THRE
        if (_tx.Count == 0 && !_shifting) lsr |= 0x40; // TEMT
        return (byte)lsr;
    }

    byte Iir()
    {
        byte fifo = FifoEnabled ? (byte)0xC0 : (byte)0;
        if ((_ier & 0x04) != 0 && _overrun) return (byte)(fifo | 0x06);
        if ((_ier & 0x01) != 0 && _rx.Count >= RxTrigger) return (byte)(fifo | 0x04);
        if ((_ier & 0x01) != 0 && _rxTimeout && _rx.Count > 0) return (byte)(fifo | 0x0C);
        if ((_ier & 0x02) != 0 && _thrInterrupt) return (byte)(fifo | 0x02);
        if ((_ier & 0x08) != 0 && (_msr & 0x0F) != 0) return (byte)(fifo | 0x00);
        return (byte)(fifo | 0x01);
    }

    void UpdateIrq()
    {
        bool pending = Out2 && (Iir() & 0x01) == 0;
        if (pending == _irqHigh) return;
        _irqHigh = pending;
        if (pending) _raiseIrq();
        else _lowerIrq();
    }

    void UpdateModemStatus()
    {
        byte lines;
        if (Loopback)
        {
            // Bucle local: RTS → CTS, DTR → DSR, OUT1 → RI, OUT2 → DCD
            lines = (byte)(((_mcr & 0x02) != 0 ? 0x10 : 0) | ((_mcr & 0x01) != 0 ? 0x20 : 0)
                           | ((_mcr & 0x04) != 0 ? 0x40 : 0) | ((_mcr & 0x08) != 0 ? 0x80 : 0));
        }
        else lines = (byte)((_peer?.ModemStatus ?? 0) & 0xF0);

        byte old = _msr;
        int delta = 0;
        if (((old ^ lines) & 0x10) != 0) delta |= 0x01;
        if (((old ^ lines) & 0x20) != 0) delta |= 0x02;
        if ((old & 0x40) != 0 && (lines & 0x40) == 0) delta |= 0x04; // flanco de bajada de RI
        if (((old ^ lines) & 0x80) != 0) delta |= 0x08;
        _msr = (byte)(lines | (old & 0x0F) | delta);
    }

    /// <summary>
    /// Sondeo del dispositivo conectado: un byte por tiempo de carácter mientras llegan datos; si no hay tráfico,
    /// cada milisegundo. Sin nada conectado no hace falta.
    /// </summary>
    void SchedulePoll()
    {
        if (_peer is null || _poll != null) return;
        _poll = _scheduler.Schedule(Math.Max(1, _scheduler.MsToTicks(1)), Poll);
    }

    void Poll()
    {
        _poll = null;
        if (_peer is not { } peer) return;
        double now = _scheduler.NowMs;
        peer.Poll(now);
        bool moved = false;
        if (!Loopback && _rx.Count < RxCapacity && peer.TryReceive(out byte value))
        {
            Receive(value);
            moved = true;
        }
        // Tiempo de espera de la FIFO: hay datos por debajo del nivel de disparo y no llega nada en 4 caracteres
        if (FifoEnabled && _rx.Count > 0 && _rx.Count < RxTrigger && now - _lastRxMs >= 4 * CharMs) _rxTimeout = true;
        UpdateModemStatus();
        UpdateIrq();
        double next = moved ? CharMs : Math.Min(1, CharMs * 4);
        _poll = _scheduler.Schedule(Math.Max(1, _scheduler.MsToTicks(next)), Poll);
    }

    /// <summary>Para el BIOS (INT 14h): enviar un byte esperando a que haya sitio. False si no lo hay.</summary>
    public bool BiosSend(byte value)
    {
        // El BIOS esperaría a que se vacíe el transmisor: aquí el byte se pone a la cola aunque la FIFO esté llena
        if (_tx.Count >= 256) return false;
        _thrInterrupt = false;
        _tx.Enqueue(value);
        StartShift();
        UpdateIrq();
        return true;
    }

    /// <summary>Para el BIOS (INT 14h): byte recibido, si hay.</summary>
    public bool BiosReceive(out byte value)
    {
        if (_rx.Count == 0) { value = 0; return false; }
        value = ReadRbr();
        return true;
    }

    /// <summary>Estado de línea y del módem para INT 14h (AH = LSR, AL = MSR).</summary>
    public ushort BiosStatus => (ushort)(Lsr() << 8 | _msr);

    /// <summary>INT 14h AH=00h: velocidad (bits 7-5 de AL) y formato de la trama (bits 4-0).</summary>
    public void BiosInit(byte parameters)
    {
        int[] rates = [110, 150, 300, 600, 1200, 2400, 4800, 9600];
        _divisor = (ushort)(115200 / rates[parameters >> 5]);
        _lcr = (byte)(parameters & 0x1F);
        _ier = 0;
    }
}
