using System.Collections.Concurrent;
using Emu.Core.Bus;
using Emu.Core.Timing;

namespace Emu.Hardware;

/// <summary>
/// Controlador de teclado 8042 (puertos 60h/64h) con un teclado PS/2 que envía scancodes del set 1
/// (el controlador ya los entrega traducidos, como en un AT). La interfaz de usuario encola scancodes
/// desde su hilo con <see cref="EnqueueFromHost"/>; se entregan a la máquina de uno en uno por la IRQ1.
/// </summary>
public sealed class Keyboard8042 : IIoDevice
{
    readonly Scheduler _scheduler;
    readonly Action _irq1;
    readonly ConcurrentQueue<byte> _host = new();
    readonly Queue<byte> _replies = new();  // respuestas del controlador/teclado, prioritarias
    byte _output;
    bool _outputFull;
    byte _commandByte = 0x45;               // IRQ1 activa, flag de sistema, traducción
    byte? _pendingCommand;                  // comando del controlador que espera un byte en 60h
    byte? _pendingKeyboardCommand;          // comando del teclado que espera un byte
    byte _outputPort = 0x01;                // bit 0 = reset (inactivo), bit 1 = A20 (desactivada al arrancar)
    bool _keyboardEnabled = true;

    // Puerto auxiliar: ratón PS/2. Sus bytes salen por el mismo búfer con el bit 5 del estado y la IRQ12.
    readonly Queue<byte> _aux = new();      // bytes del ratón (respuestas y paquetes de movimiento)
    bool _outputAux;                        // el byte del búfer de salida viene del ratón
    bool _auxReporting;                     // el ratón envía movimiento (F4h)
    byte? _pendingAuxCommand;               // comando del ratón que espera un byte (F3h, E8h)
    byte _auxRate = 100, _auxResolution = 2;
    bool _auxScaling21;

    public Keyboard8042(Scheduler scheduler, Action irq1)
    {
        _scheduler = scheduler;
        _irq1 = irq1;
    }

    /// <summary>Se invoca al cambiar la línea A20 desde el 8042 (comando D1).</summary>
    public Action<bool>? A20Changed { get; set; }

    /// <summary>Se invoca cuando el software pide un reset por el 8042 (comando FEh).</summary>
    public Action? ResetRequested { get; set; }

    /// <summary>Línea de la IRQ12 (ratón PS/2 en el puerto auxiliar).</summary>
    public Action? AuxIrq { get; set; }

    /// <summary>¿El ratón está enviando movimiento? Lo activa el programa (F4h por D4h) o el BIOS.</summary>
    public bool AuxReporting
    {
        get => _auxReporting;
        set
        {
            _auxReporting = value;
            if (!value) _aux.Clear();
        }
    }

    /// <summary>
    /// Lo que hace el BIOS al activar el ratón con INT 15h C200h: habilita el puerto auxiliar y su IRQ12 en el byte
    /// de comando y le pide al ratón que envíe movimiento.
    /// </summary>
    public void EnableAuxFromBios(bool on)
    {
        if (on) _commandByte = (byte)((_commandByte & ~0x20) | 0x02);
        AuxReporting = on;
    }

    const int AuxCapacity = 48;

    /// <summary>Bytes que caben aún en la cola del ratón (0 si no está enviando movimiento).</summary>
    public int AuxRoom => _auxReporting ? AuxCapacity - _aux.Count : 0;

    /// <summary>Paquete de movimiento de 3 bytes (estado, X, Y) del ratón. Se descarta si la cola está llena.</summary>
    public void EnqueueAuxPacket(byte status, byte x, byte y)
    {
        if (!_auxReporting || _aux.Count > AuxCapacity - 3) return;
        _aux.Enqueue(status);
        _aux.Enqueue(x);
        _aux.Enqueue(y);
        Pump();
    }

    public void RegisterPorts(IoBus io)
    {
        io.Register(0x60, 1, this);
        io.Register(0x64, 1, this);
    }

    /// <summary>Hilo de la interfaz: añade scancodes (set 1) pulsados por el usuario.</summary>
    public void EnqueueFromHost(params byte[] scancodes)
    {
        foreach (byte b in scancodes) _host.Enqueue(b);
    }

    /// <summary>Arranca el bombeo periódico de bytes hacia la CPU.</summary>
    public void Start() => SchedulePump();

    void SchedulePump() => _scheduler.Schedule(_scheduler.MsToTicks(0.5), () =>
    {
        Pump();
        SchedulePump();
    });

    /// <summary>Si el búfer de salida está libre, carga el siguiente byte y lanza la IRQ1.</summary>
    void Pump()
    {
        if (_outputFull) return;
        if (_replies.Count > 0) Deliver(_replies.Dequeue());
        else if (_aux.Count > 0 && (_commandByte & 0x20) == 0) Deliver(_aux.Dequeue(), aux: true);
        else if (_keyboardEnabled && (_commandByte & 0x10) == 0 && _host.TryDequeue(out byte b)) Deliver(b);
    }

    void Deliver(byte value, bool aux = false)
    {
        _output = value;
        _outputFull = true;
        _outputAux = aux;
        if (aux)
        {
            if ((_commandByte & 0x02) != 0) AuxIrq?.Invoke();
        }
        else if ((_commandByte & 0x01) != 0) _irq1();
    }

    static readonly bool Trace = Environment.GetEnvironmentVariable("EMU_TRACE_KBC") == "1";

    public byte In8(ushort port)
    {
        byte value = InCore(port);
        if (Trace) Console.Error.WriteLine($"[8042] IN  {port:X2} = {value:X2}");
        return value;
    }

    byte InCore(ushort port)
    {
        if (port == 0x60)
        {
            _outputFull = false;
            return _output; // una segunda lectura devuelve el mismo byte, como el hardware
        }
        // Estado: bit0 = salida llena, bit2 = flag de sistema, bit4 = teclado no bloqueado, bit5 = el byte es del ratón
        return (byte)((_outputFull ? 0x01 : 0) | 0x04 | 0x10 | (_outputFull && _outputAux ? 0x20 : 0));
    }

    public void Out8(ushort port, byte value)
    {
        if (Trace) Console.Error.WriteLine($"[8042] OUT {port:X2} , {value:X2}");
        if (port == 0x64)
        {
            ControllerCommand(value);
            return;
        }

        if (_pendingCommand is { } cmd)
        {
            _pendingCommand = null;
            switch (cmd)
            {
                case 0x60: _commandByte = value; break;
                case 0xD1: SetOutputPort(value); break;
                case 0xD2: QueueReply(value); break; // eco como si viniera del teclado
                case 0xD3: QueueAux(value); break;   // eco como si viniera del ratón
                case 0xD4: AuxCommand(value); break; // byte para el ratón
            }
            return;
        }

        KeyboardCommand(value);
    }

    void ControllerCommand(byte cmd)
    {
        switch (cmd)
        {
            case 0x20: QueueReply(_commandByte); break;
            case 0x60: case 0xD1: case 0xD2: case 0xD3: case 0xD4: _pendingCommand = cmd; break;
            case 0xA7: _commandByte |= 0x20; break;      // deshabilitar el puerto auxiliar (ratón)
            case 0xA8: _commandByte &= 0xDF; Pump(); break; // habilitarlo
            case 0xA9: QueueReply(0x00); break;          // test del puerto auxiliar
            case 0xAA: QueueReply(0x55); break;          // autotest
            case 0xAB: QueueReply(0x00); break;          // test de interfaz
            case 0xAD: _commandByte |= 0x10; break;      // deshabilitar teclado
            case 0xAE: _commandByte &= 0xEF; break;      // habilitar teclado
            case 0xC0: QueueReply(0x80); break;          // puerto de entrada
            case 0xD0: QueueReply(_outputPort); break;
            case 0xDD: SetOutputPort((byte)(_outputPort & ~0x02)); break; // A20 off
            case 0xDF: SetOutputPort((byte)(_outputPort | 0x02)); break;  // A20 on
            default:
                if ((cmd & 0xF0) == 0xF0 && (cmd & 0x01) == 0) ResetRequested?.Invoke(); // pulso en la línea de reset
                break;
        }
    }

    void SetOutputPort(byte value)
    {
        _outputPort = value;
        // Se notifica siempre: la línea A20 también la mueven el puerto 92h e INT 15h, y el estado
        // guardado aquí puede no coincidir con el real
        A20Changed?.Invoke((value & 0x02) != 0);
        if ((value & 0x01) == 0) ResetRequested?.Invoke();
    }

    /// <summary>Reinicio de la placa: A20 vuelve a estar desactivada.</summary>
    public void ResetA20() => _outputPort = 0x01;

    void KeyboardCommand(byte value)
    {
        if (_pendingKeyboardCommand is not null)
        {
            // ED (LEDs) y F3 (repetición) reciben aquí su parámetro
            _pendingKeyboardCommand = null;
            QueueReply(0xFA);
            return;
        }

        switch (value)
        {
            case 0xED:
            case 0xF3:
                _pendingKeyboardCommand = value;
                QueueReply(0xFA);
                break;
            case 0xEE: QueueReply(0xEE); break;                       // eco
            case 0xF2: QueueReply(0xFA); QueueReply(0xAB); QueueReply(0x83); break; // identificación MF2
            case 0xF4: _keyboardEnabled = true; QueueReply(0xFA); break;
            case 0xF5: _keyboardEnabled = false; QueueReply(0xFA); break;
            case 0xF6: _keyboardEnabled = true; QueueReply(0xFA); break;
            case 0xFF: QueueReply(0xFA); QueueReply(0xAA); break;    // reset + autotest correcto
            default: QueueReply(0xFA); break;
        }
    }

    /// <summary>Comandos del ratón PS/2 (enviados con D4h): responde FAh y lo que toque, por el canal auxiliar.</summary>
    void AuxCommand(byte value)
    {
        if (_pendingAuxCommand is { } pending)
        {
            _pendingAuxCommand = null;
            if (pending == 0xF3) _auxRate = value;
            else if (pending == 0xE8) _auxResolution = (byte)(value & 3);
            QueueAux(0xFA);
            return;
        }

        switch (value)
        {
            case 0xF3: case 0xE8: _pendingAuxCommand = value; QueueAux(0xFA); break;
            case 0xE6: _auxScaling21 = false; QueueAux(0xFA); break;
            case 0xE7: _auxScaling21 = true; QueueAux(0xFA); break;
            case 0xE9: // estado: modo/escala/activo, resolución, frecuencia
                QueueAux(0xFA);
                QueueAux((byte)((_auxReporting ? 0x20 : 0) | (_auxScaling21 ? 0x10 : 0)));
                QueueAux(_auxResolution);
                QueueAux(_auxRate);
                break;
            case 0xF2: QueueAux(0xFA); QueueAux(0x00); break;        // identificación: ratón estándar
            case 0xF4: QueueAux(0xFA); _auxReporting = true; break;
            case 0xF5: AuxReporting = false; QueueAux(0xFA); break;
            case 0xF6: // valores por defecto
                AuxReporting = false;
                _auxRate = 100; _auxResolution = 2; _auxScaling21 = false;
                QueueAux(0xFA);
                break;
            case 0xFF: // reinicio: autotest correcto e identificador
                AuxReporting = false;
                _auxRate = 100; _auxResolution = 2; _auxScaling21 = false;
                QueueAux(0xFA); QueueAux(0xAA); QueueAux(0x00);
                break;
            default: QueueAux(0xFA); break;
        }
    }

    void QueueAux(byte value)
    {
        _aux.Enqueue(value);
        Pump();
    }

    void QueueReply(byte value)
    {
        _replies.Enqueue(value);
        Pump();
    }
}
