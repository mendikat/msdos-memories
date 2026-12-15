using Emu.Machine.Input;

namespace Emu.Machine.Bios;

/// <summary>Estado del cursor del ratón que dibuja el renderizador (encima de la imagen, sin tocar la memoria de vídeo).</summary>
public sealed class MouseState
{
    public static readonly ushort[] DefaultScreenMask =
        [0x3FFF, 0x1FFF, 0x0FFF, 0x07FF, 0x03FF, 0x01FF, 0x00FF, 0x007F, 0x003F, 0x001F, 0x01FF, 0x10FF, 0x30FF, 0xF87F, 0xF87F, 0xFC3F];
    public static readonly ushort[] DefaultCursorMask =
        [0x0000, 0x4000, 0x6000, 0x7000, 0x7800, 0x7C00, 0x7E00, 0x7F00, 0x7F80, 0x7FC0, 0x7C00, 0x4600, 0x0600, 0x0300, 0x0300, 0x0180];

    /// <summary>Algún programa ha inicializado el controlador (INT 33h AX=0).</summary>
    public bool Installed { get; internal set; }

    /// <summary>Contador de visibilidad: el cursor se ve con 0 (AX=1 suma, AX=2 resta).</summary>
    public int ShowCount { get; internal set; } = -1;

    public bool Visible => Installed && ShowCount >= 0;

    /// <summary>Posición en coordenadas virtuales del controlador (640×200 en la mayoría de modos).</summary>
    public int X { get; internal set; }
    public int Y { get; internal set; }

    public int Buttons { get; internal set; }

    public int VirtualWidth { get; internal set; } = 640;
    public int VirtualHeight { get; internal set; } = 200;

    public ushort TextScreenMask { get; internal set; } = 0x77FF;
    public ushort TextCursorMask { get; internal set; } = 0x7700;

    public ushort[] ScreenMask { get; } = (ushort[])DefaultScreenMask.Clone();
    public ushort[] CursorMask { get; } = (ushort[])DefaultCursorMask.Clone();
    public int HotX { get; internal set; }
    public int HotY { get; internal set; }
}

/// <summary>
/// Controlador de ratón Microsoft (INT 33h) integrado en el BIOS, como el MOUSE.COM que MS-DOS 6.22 no trae.
/// El movimiento llega del anfitrión en coordenadas absolutas; los mickeys se calculan a partir del desplazamiento.
/// La rutina de eventos del programa (AX=0Ch/14h) se llama desde la IRQ12 (INT 74h) con una llamada lejana
/// preparada aquí; al volver, un segundo stub restaura los registros y termina la interrupción.
/// </summary>
public sealed partial class PcBios
{
    const double MousePollMs = 5;

    public MouseState Mouse { get; } = new();

    int _minX, _maxX = 639, _minY, _maxY = 199;
    int _mickeysPer8X = 8, _mickeysPer8Y = 16;
    double _mickeyX, _mickeyY;       // acumulados para AX=0Bh
    double _rawMickeyX, _rawMickeyY; // posición en mickeys que recibe la rutina de eventos (SI, DI)
    readonly int[] _pressCount = new int[3], _releaseCount = new int[3];
    readonly (int X, int Y)[] _lastPress = new (int, int)[3], _lastRelease = new (int, int)[3];
    ushort _handlerMask, _handlerSeg, _handlerOff;
    int _pendingCondition;
    bool _handlerBusy;
    ushort[]? _savedRegs;
    ushort _mouseReturnStub;
    int _mousePage;

    void BuildMouse()
    {
        _vectors[0x33] = Stub(Register(Int33));
        // IRQ12: si el 8042 tiene un byte del ratón (bit 5 del estado) se lee con IN y se acumula en el paquete; luego
        // EOI y el servicio. Todo con IN/OUT reales: en Windows 386 el teclado y el PIC están virtualizados, y es el
        // controlador de teclado virtual quien pasa a la máquina virtual el byte que leyó del ratón.
        _vectors[0x74] = Emit([
            0x50,                         // push ax
            0xE4, 0x64,                   // in al,64h
            0xA8, 0x20,                   // test al,20h
            0x74, 0x06,                   // jz sin_byte
            0xE4, 0x60,                   // in al,60h
            .. Trap(Register(MouseByte)),
            // sin_byte:
            0xB0, 0x20, 0xE6, 0xA0, 0xE6, 0x20, // mov al,20h; out A0h,al; out 20h,al
            0x58,                         // pop ax
            .. Trap(Register(MouseIrq)),
            0xCF]);
        _mouseReturnStub = Emit([.. Trap(Register(MouseHandlerReturned)), 0xCF]);
        // Vuelta de la rutina PS/2 (INT 15h C207h): quita las cuatro palabras del paquete y termina la interrupción
        _ps2ReturnStub = Emit([0x83, 0xC4, 0x08, .. Trap(Register(MouseHandlerReturned)), 0xCF]); // add sp,8
    }

    #region Ratón PS/2 del BIOS (INT 15h C2h)

    // Windows 3.x (MOUSE.DRV) y otros controladores no usan INT 33h: hablan con el ratón PS/2 a través del BIOS.
    // Registran una rutina con C207h y el BIOS la llama desde la IRQ12 con cada paquete de 3 bytes.
    ushort _ps2ReturnStub;
    bool _ps2Enabled;
    ushort _ps2HandlerSeg, _ps2HandlerOff;
    byte _ps2Rate = 100, _ps2Resolution = 2, _ps2Scaling;
    int _ps2Buttons;
    double _ps2RestX, _ps2RestY;   // fracciones de cuenta aún no enviadas
    readonly Queue<(byte Status, byte X, byte Y)> _ps2Packets = new(); // paquetes completos por entregar
    readonly byte[] _ps2Bytes = new byte[3];                           // paquete que se está recibiendo
    int _ps2ByteCount;
    long _ps2HomeAt;                  // momento de alinear el puntero del programa con el del anfitrión (0 = no)
    int _ps2HomeX, _ps2HomeY;         // cuentas grandes pendientes hacia un borde (el programa recorta en él)

    /// <summary>¿Hay un controlador PS/2 (como el de Windows) recibiendo paquetes del ratón?</summary>
    public bool Ps2MouseActive => _ps2Enabled && (_ps2HandlerSeg | _ps2HandlerOff) != 0;

    void Int15Mouse()
    {
        if (TraceMouse) Console.Error.WriteLine($"[INT 15h C2] AX={Cpu.AX:X4} BX={Cpu.BX:X4} ES={Cpu.ES:X4} V86={Cpu.Virtual8086}");
        byte status = 0;
        switch (Cpu.AL)
        {
            case 0x00: // activar (BH=1) o desactivar (BH=0)
                if (Cpu.BH > 1) { status = 0x01; break; }
                if (Cpu.BH == 1 && (_ps2HandlerSeg | _ps2HandlerOff) == 0) { status = 0x05; break; } // sin rutina
                _ps2Enabled = Cpu.BH == 1;
                _ps2Packets.Clear();
                _ps2ByteCount = 0;
                _m.Keyboard.EnableAuxFromBios(_ps2Enabled);
                _ps2RestX = _ps2RestY = 0;
                // El programa coloca su puntero donde quiere (Windows, en el centro); al cabo de un momento se lleva
                // a la esquina y desde allí a donde está el del anfitrión
                _ps2HomeAt = _ps2Enabled ? _m.Scheduler.Now + _m.Scheduler.MsToTicks(1000) : 0;
                break;
            case 0x01: // reinicio: identificador 00h, desactivado, valores por defecto
            case 0x05: // inicialización (BH = tamaño del paquete: solo 3)
                if (Cpu.AL == 0x05 && Cpu.BH != 3) { status = 0x02; break; }
                _ps2Enabled = false;
                _m.Keyboard.EnableAuxFromBios(false);
                _ps2ByteCount = 0;
                _ps2Rate = 100; _ps2Resolution = 2; _ps2Scaling = 0;
                _ps2Packets.Clear();
                if (Cpu.AL == 0x01) { Cpu.BH = 0x00; Cpu.BL = 0xAA; }
                break;
            case 0x02: // frecuencia de muestreo (BH = 0..6)
                if (Cpu.BH > 6) { status = 0x02; break; }
                _ps2Rate = (byte)(new[] { 10, 20, 40, 60, 80, 100, 200 })[Cpu.BH];
                break;
            case 0x03: // resolución (BH = 0..3)
                if (Cpu.BH > 3) { status = 0x02; break; }
                _ps2Resolution = Cpu.BH;
                break;
            case 0x04: // tipo de dispositivo: ratón estándar
                Cpu.BH = 0x00;
                break;
            case 0x06: // estado (BH=0) o escala 1:1 / 2:1 (BH=1/2)
                switch (Cpu.BH)
                {
                    case 0:
                    {
                        int b = _ps2Buttons; // en el estado: bit 2 izquierdo, bit 1 central, bit 0 derecho
                        Cpu.BL = (byte)((_ps2Scaling != 0 ? 0x10 : 0) | (_ps2Enabled ? 0x20 : 0)
                                        | ((b & 1) != 0 ? 0x04 : 0) | ((b & 4) != 0 ? 0x02 : 0) | ((b & 2) != 0 ? 0x01 : 0));
                        Cpu.CL = _ps2Resolution;
                        Cpu.DL = _ps2Rate;
                        break;
                    }
                    case 1: _ps2Scaling = 0; break;
                    case 2: _ps2Scaling = 1; break;
                    default: status = 0x01; break;
                }
                break;
            case 0x07: // rutina del controlador en ES:BX
                _ps2HandlerSeg = Cpu.ES;
                _ps2HandlerOff = Cpu.BX;
                if ((_ps2HandlerSeg | _ps2HandlerOff) == 0) _ps2Enabled = false;
                break;
            default:
                status = 0x01; // función no válida
                break;
        }
        Cpu.AH = status;
        SetCallerFlag(Emu.Core.X86.Cpu.CF, status != 0);
    }

    /// <summary>
    /// Convierte el movimiento del anfitrión (fracción de la pantalla) en un paquete PS/2: una cuenta por píxel de la
    /// pantalla del modo actual, Y hacia arriba positiva, y los botones en los bits 0-2.
    /// </summary>
    void QueuePs2Packet(double fx, double fy, double dx, double dy, bool buttonsChanged)
    {
        var (w, h) = VirtualScreen();
        // Los paquetes son relativos: el puntero del programa se separa del del anfitrión si empezó en otro sitio.
        // Se realinea llevándolo contra un borde, donde el programa lo recorta: al activarse (esquina superior
        // izquierda y luego la posición del anfitrión) y cada vez que el anfitrión empuja contra un borde.
        if (_ps2HomeAt != 0 && _m.Scheduler.Now >= _ps2HomeAt)
        {
            _ps2HomeAt = 0;
            _ps2HomeX = -2 * w;
            _ps2HomeY = -2 * h;
            _ps2RestX = fx * w;
            _ps2RestY = fy * h;
        }
        else
        {
            _ps2RestX += dx * w;
            _ps2RestY += dy * h;
            if (dx < 0 && fx * w < 1) _ps2HomeX = -w;
            if (dx > 0 && fx * w > w - 2) _ps2HomeX = w;
            if (dy < 0 && fy * h < 1) _ps2HomeY = -h;
            if (dy > 0 && fy * h > h - 2) _ps2HomeY = h;
        }
        // Paquetes de 2 cuentas como mucho: Windows dobla los desplazamientos mayores (MouseThreshold1 = 2) y el
        // puntero del invitado se separaría del del anfitrión. Lo que no cabe en la cola del 8042 espera al siguiente
        // sondeo, sin perderse.
        const int MaxStep = 2;
        bool first = true;
        while (_m.Keyboard.AuxRoom >= 3)
        {
            int mx, my;
            if (_ps2HomeX != 0 || _ps2HomeY != 0)
            {
                // Hacia el borde no importa la aceleración: el programa recorta allí
                mx = Math.Clamp(_ps2HomeX, -100, 100);
                my = Math.Clamp(_ps2HomeY, -100, 100);
                _ps2HomeX -= mx;
                _ps2HomeY -= my;
            }
            else
            {
                mx = Math.Clamp((int)Math.Truncate(_ps2RestX), -MaxStep, MaxStep);
                my = Math.Clamp((int)Math.Truncate(_ps2RestY), -MaxStep, MaxStep);
                if (mx == 0 && my == 0 && !(first && buttonsChanged)) return;
                _ps2RestX -= mx;
                _ps2RestY -= my;
            }
            first = false;
            my = -my;
            int b = _ps2Buttons;
            byte status = (byte)(0x08 | ((b & 1) != 0 ? 0x01 : 0) | ((b & 2) != 0 ? 0x02 : 0) | ((b & 4) != 0 ? 0x04 : 0)
                                 | (mx < 0 ? 0x10 : 0) | (my < 0 ? 0x20 : 0));
            if (TraceMouse) Console.Error.WriteLine($"[PS/2] paquete {status:X2} {mx} {my}");
            _m.Keyboard.EnqueueAuxPacket(status, (byte)mx, (byte)my);
        }
        // Con la cola llena no se acumula sin límite: más de una pantalla de retraso no tiene sentido
        _ps2RestX = Math.Clamp(_ps2RestX, -w, w);
        _ps2RestY = Math.Clamp(_ps2RestY, -h, h);
    }

    /// <summary>INT 74h: AL es un byte leído del ratón. El primero de cada paquete lleva siempre el bit 3.</summary>
    void MouseByte()
    {
        byte b = Cpu.AL;
        if (_ps2ByteCount == 0 && (b & 0x08) == 0) return; // desincronizado: se espera al inicio de un paquete
        _ps2Bytes[_ps2ByteCount++] = b;
        if (_ps2ByteCount < 3) return;
        _ps2ByteCount = 0;
        if (!Ps2MouseActive) return;
        if (_ps2Packets.Count >= 16) _ps2Packets.Dequeue(); // si el programa no los recoge, mejor perder los viejos
        _ps2Packets.Enqueue((_ps2Bytes[0], _ps2Bytes[1], _ps2Bytes[2]));
    }

    /// <summary>INT 74h con un paquete PS/2: apila estado, X, Y y 0 y llama a la rutina registrada con C207h.</summary>
    bool DeliverPs2Packet()
    {
        if (!Ps2MouseActive || _handlerBusy || !_ps2Packets.TryDequeue(out var p)) return false;
        _savedRegs = [Cpu.AX, Cpu.BX, Cpu.CX, Cpu.DX, Cpu.SI, Cpu.DI, Cpu.BP, Cpu.DS, Cpu.ES];
        _handlerBusy = true;
        ushort sp = Cpu.SP;
        void Push(ushort v) { sp -= 2; Mem.Write16(Linear(Cpu.SS, sp), v); }
        Push(p.Status);
        Push(p.X);
        Push(p.Y);
        Push(0);
        Push(RomSeg);          // CALL FAR: vuelve al stub que quita el paquete y hace IRET
        Push(_ps2ReturnStub);
        Cpu.SP = sp;
        Cpu.CS = _ps2HandlerSeg;
        Cpu.IP = _ps2HandlerOff;
        if (TraceMouse) Console.Error.WriteLine($"[PS/2] entregado a {_ps2HandlerSeg:X4}:{_ps2HandlerOff:X4} V86={Cpu.Virtual8086}");
        if (_ps2Packets.Count > 0) _m.Pic.RaiseIrq(12); // el siguiente, en otra IRQ
        return true;
    }

    #endregion

    /// <summary>
    /// MS-DOS apunta INT 33h a un IRET al arrancar (los programas lo interpretan como "sin ratón" sin llamarlo).
    /// Se llama en cada tic: si el vector es nulo o es un IRET, vuelve al controlador del BIOS. Un MOUSE.COM
    /// cargado por el usuario no se toca.
    /// </summary>
    void EnsureMouseVector()
    {
        ushort off = Mem.Read16(0x33 * 4), seg = Mem.Read16(0x33 * 4 + 2);
        // Tres formas de perder el vector: a cero, apuntando a un IRET (DOS pone así los vectores 32h-3Fh al
        // arrancar) o con nuestro desplazamiento y otro segmento. Esta última la provoca SYSINIT de DOS 6.22: tras
        // reubicar su código vuelve a escribir solo el segmento de los vectores 20h-3Fh, y si el tic ya había
        // restaurado el nuestro queda 0019:309B, que es código de DOS. INT 33h AX=0024h de WIN.COM se colgaba ahí.
        bool lost = (seg | off) == 0 || Mem.Read8(Linear(seg, off)) == 0xCF || (off == _vectors[0x33] && seg != RomSeg);
        if (lost) SetVector(0x33, RomSeg, _vectors[0x33]);
    }

    /// <summary>Empieza a recoger el ratón del anfitrión (lo llama la máquina una vez).</summary>
    public void StartMousePolling() => ScheduleMousePoll();

    void ScheduleMousePoll() => _m.Scheduler.Schedule(_m.Scheduler.MsToTicks(MousePollMs), () =>
    {
        PollMouse();
        ScheduleMousePoll();
    });

    void PollMouse()
    {
        var (fx, fy, dx, dy, change) = _m.HostMouse.Take();
        if (change >= 0) _ps2Buttons = change; // aparte de Mouse.Buttons, que INT 33h compara para contar pulsaciones
        if (_m.Keyboard.AuxReporting) QueuePs2Packet(fx, fy, dx, dy, change >= 0);
        if (!Mouse.Installed) return;

        int condition = 0;
        int x = Math.Clamp((int)(fx * Mouse.VirtualWidth), _minX, _maxX);
        int y = Math.Clamp((int)(fy * Mouse.VirtualHeight), _minY, _maxY);
        if (dx != 0 || dy != 0)
        {
            double mx = dx * Mouse.VirtualWidth * _mickeysPer8X / 8, my = dy * Mouse.VirtualHeight * _mickeysPer8Y / 8;
            _mickeyX += mx;
            _mickeyY += my;
            _rawMickeyX += mx;
            _rawMickeyY += my;
            if (x != Mouse.X || y != Mouse.Y || Math.Abs(mx) >= 1 || Math.Abs(my) >= 1) condition |= 0x01;
            Mouse.X = x;
            Mouse.Y = y;
        }

        if (change >= 0)
        {
            int old = Mouse.Buttons;
            Mouse.Buttons = change;
            for (int b = 0; b < 3; b++)
            {
                int bit = 1 << b;
                if ((change & bit) != 0 && (old & bit) == 0)
                {
                    _pressCount[b]++;
                    _lastPress[b] = (Mouse.X, Mouse.Y);
                    condition |= 0x02 << (b * 2);
                }
                else if ((change & bit) == 0 && (old & bit) != 0)
                {
                    _releaseCount[b]++;
                    _lastRelease[b] = (Mouse.X, Mouse.Y);
                    condition |= 0x04 << (b * 2);
                }
            }
        }

        if ((condition & _handlerMask) != 0 && (_handlerSeg | _handlerOff) != 0)
        {
            _pendingCondition |= condition & _handlerMask;
            _m.Pic.RaiseIrq(12);
        }
    }

    /// <summary>Tamaño de la pantalla virtual del controlador según el modo de vídeo.</summary>
    (int Width, int Height) VirtualScreen() => _m.Vga.Svga is { } svga ? (svga.Width, svga.Height) : VideoMode switch
    {
        // Con la Hercules en gráficos el programa pone en 40:49 el modo 6 (página 0) o 5 (página 1) antes de iniciar el ratón
        _ when Adapter == Emu.Core.VideoAdapter.Hercules && _m.IsGraphicsMode => (720, 348),
        0x04 or 0x05 or 0x06 or 0x0D or 0x0E or 0x13 => (640, 200),
        0x0F or 0x10 => (640, 350),
        0x11 or 0x12 => (640, 480),
        _ when IsTextMode(VideoMode) => (Columns * 8, (Bda8(0x84) + 1) * 8),
        _ => (640, 200),
    };

    void ResetMouse()
    {
        var (w, h) = VirtualScreen();
        Mouse.VirtualWidth = w;
        Mouse.VirtualHeight = h;
        _minX = _minY = 0;
        _maxX = w - 1;
        _maxY = h - 1;
        Mouse.X = w / 2;
        Mouse.Y = h / 2;
        Mouse.ShowCount = -1;
        Mouse.TextScreenMask = 0x77FF;
        Mouse.TextCursorMask = 0x7700;
        MouseState.DefaultScreenMask.CopyTo(Mouse.ScreenMask, 0);
        MouseState.DefaultCursorMask.CopyTo(Mouse.CursorMask, 0);
        Mouse.HotX = Mouse.HotY = 0;
        _mickeysPer8X = 8;
        _mickeysPer8Y = 16;
        _mickeyX = _mickeyY = 0;
        Array.Clear(_pressCount);
        Array.Clear(_releaseCount);
        _handlerMask = _handlerSeg = _handlerOff = 0;
        _pendingCondition = 0;
        _mousePage = 0;
        Mouse.Installed = true;

        // IRQ12 (y la cascada IRQ2) habilitadas en los PIC
        var io = _m.Io;
        io.Out8(0xA1, (byte)(io.In8(0xA1) & ~0x10));
        io.Out8(0x21, (byte)(io.In8(0x21) & ~0x04));
    }

    /// <summary>Al cambiar de modo de vídeo el controlador adapta la pantalla virtual y oculta el cursor, como MOUSE.COM.</summary>
    void MouseModeChanged()
    {
        if (!Mouse.Installed) return;
        var (w, h) = VirtualScreen();
        Mouse.VirtualWidth = w;
        Mouse.VirtualHeight = h;
        _minX = _minY = 0;
        _maxX = w - 1;
        _maxY = h - 1;
        Mouse.X = Math.Min(Mouse.X, _maxX);
        Mouse.Y = Math.Min(Mouse.Y, _maxY);
        Mouse.ShowCount = -1;
    }

    static readonly bool TraceMouse = Environment.GetEnvironmentVariable("EMU_TRACE_MOUSE") == "1";

    void Int33()
    {
        if (TraceMouse) Console.Error.WriteLine($"[INT 33h] AX={Cpu.AX:X4} BX={Cpu.BX:X4} CX={Cpu.CX:X4} DX={Cpu.DX:X4} desde {Mem.Read16(Linear(Cpu.SS, (ushort)(Cpu.SP + 2))):X4}:{Mem.Read16(Linear(Cpu.SS, Cpu.SP)):X4}");
        switch (Cpu.AX)
        {
            case 0x00: // reset e instalación
                ResetMouse();
                Cpu.AX = 0xFFFF;
                Cpu.BX = 3;
                break;
            case 0x01: if (Mouse.ShowCount < 0) Mouse.ShowCount++; break;
            case 0x02: Mouse.ShowCount--; break;
            case 0x03:
                Cpu.BX = (ushort)Mouse.Buttons;
                Cpu.CX = (ushort)Mouse.X;
                Cpu.DX = (ushort)Mouse.Y;
                break;
            case 0x04:
                Mouse.X = Math.Clamp((short)Cpu.CX, _minX, _maxX);
                Mouse.Y = Math.Clamp((short)Cpu.DX, _minY, _maxY);
                break;
            case 0x05: ButtonInfo(_pressCount, _lastPress); break;
            case 0x06: ButtonInfo(_releaseCount, _lastRelease); break;
            case 0x07:
                (_minX, _maxX) = MinMax((short)Cpu.CX, (short)Cpu.DX);
                Mouse.X = Math.Clamp(Mouse.X, _minX, _maxX);
                break;
            case 0x08:
                (_minY, _maxY) = MinMax((short)Cpu.CX, (short)Cpu.DX);
                Mouse.Y = Math.Clamp(Mouse.Y, _minY, _maxY);
                break;
            case 0x09: // cursor gráfico: punto caliente en BX, CX; máscaras en ES:DX
            {
                Mouse.HotX = (short)Cpu.BX;
                Mouse.HotY = (short)Cpu.CX;
                uint table = Linear(Cpu.ES, Cpu.DX);
                for (int i = 0; i < 16; i++)
                {
                    Mouse.ScreenMask[i] = Mem.Read16(table + (uint)i * 2);
                    Mouse.CursorMask[i] = Mem.Read16(table + 32 + (uint)i * 2);
                }
                break;
            }
            case 0x0A: // cursor de texto (BX=0 software con máscaras; 1 hardware: se dibuja como el de software)
                if (Cpu.BX == 0)
                {
                    Mouse.TextScreenMask = Cpu.CX;
                    Mouse.TextCursorMask = Cpu.DX;
                }
                else
                {
                    Mouse.TextScreenMask = 0x77FF;
                    Mouse.TextCursorMask = 0x7700;
                }
                break;
            case 0x0B: // mickeys desde la última llamada
                Cpu.CX = (ushort)(short)Math.Truncate(_mickeyX);
                Cpu.DX = (ushort)(short)Math.Truncate(_mickeyY);
                _mickeyX -= Math.Truncate(_mickeyX);
                _mickeyY -= Math.Truncate(_mickeyY);
                break;
            case 0x0C: // rutina de eventos
                _handlerMask = Cpu.CX;
                _handlerSeg = Cpu.ES;
                _handlerOff = Cpu.DX;
                break;
            case 0x0F:
                _mickeysPer8X = Math.Max(1, (int)Cpu.CX);
                _mickeysPer8Y = Math.Max(1, (int)Cpu.DX);
                break;
            case 0x14: // intercambiar la rutina de eventos
            {
                ushort mask = _handlerMask, seg = _handlerSeg, off = _handlerOff;
                _handlerMask = Cpu.CX;
                _handlerSeg = Cpu.ES;
                _handlerOff = Cpu.DX;
                Cpu.CX = mask;
                Cpu.ES = seg;
                Cpu.DX = off;
                break;
            }
            case 0x15: Cpu.BX = 0x40; break; // tamaño del estado guardado (16h/17h no guardan nada)
            case 0x1B: Cpu.BX = Cpu.CX = Cpu.DX = 50; break;
            case 0x1D: _mousePage = Cpu.BX; break;
            case 0x1E: Cpu.BX = (ushort)_mousePage; break;
            case 0x1F: // desactivar el controlador: devuelve el vector anterior (el propio)
                Cpu.ES = RomSeg;
                Cpu.BX = _vectors[0x33];
                Mouse.ShowCount = -1;
                break;
            case 0x20: Cpu.AX = 0xFFFF; break;
            case 0x21: // reset por software
                ResetMouse();
                Cpu.AX = 0xFFFF;
                Cpu.BX = 3;
                break;
            case 0x24: // versión 8.05, ratón PS/2
                Cpu.BX = 0x0805;
                Cpu.CX = 0x0400;
                break;
            case 0x26:
                Cpu.BX = 0;
                Cpu.CX = (ushort)_maxX;
                Cpu.DX = (ushort)_maxY;
                break;
            case 0x2A:
                Cpu.AX = (ushort)(short)Mouse.ShowCount;
                Cpu.BX = (ushort)Mouse.HotX;
                Cpu.CX = (ushort)Mouse.HotY;
                Cpu.DX = 4;
                break;
        }
    }

    static (int, int) MinMax(int a, int b) => a <= b ? (a, b) : (b, a);

    void ButtonInfo(int[] counts, (int X, int Y)[] positions)
    {
        int b = Math.Min((int)Cpu.BX, 2);
        Cpu.AX = (ushort)Mouse.Buttons;
        Cpu.BX = (ushort)counts[b];
        Cpu.CX = (ushort)positions[b].X;
        Cpu.DX = (ushort)positions[b].Y;
        counts[b] = 0;
    }

    /// <summary>INT 74h: EOI y, si hay evento, llamada lejana a la rutina del programa con AX=condición, BX=botones, CX/DX=posición, SI/DI=mickeys.</summary>
    void MouseIrq()
    {
        if (DeliverPs2Packet())
        {
            if (_pendingCondition != 0) _m.Pic.RaiseIrq(12); // el evento de INT 33h, en la siguiente
            return;
        }
        int condition = _pendingCondition;
        _pendingCondition = 0;
        if (condition == 0 || _handlerBusy || (_handlerSeg | _handlerOff) == 0) return;

        _savedRegs = [Cpu.AX, Cpu.BX, Cpu.CX, Cpu.DX, Cpu.SI, Cpu.DI, Cpu.BP, Cpu.DS, Cpu.ES];
        _handlerBusy = true;
        Cpu.AX = (ushort)condition;
        Cpu.BX = (ushort)Mouse.Buttons;
        Cpu.CX = (ushort)Mouse.X;
        Cpu.DX = (ushort)Mouse.Y;
        Cpu.SI = (ushort)(short)Math.Truncate(_rawMickeyX);
        Cpu.DI = (ushort)(short)Math.Truncate(_rawMickeyY);

        // CALL FAR simulado: vuelve al stub que restaura los registros y hace IRET
        ushort sp = (ushort)(Cpu.SP - 4);
        Mem.Write16(Linear(Cpu.SS, sp), _mouseReturnStub);
        Mem.Write16(Linear(Cpu.SS, (ushort)(sp + 2)), RomSeg);
        Cpu.SP = sp;
        Cpu.CS = _handlerSeg;
        Cpu.IP = _handlerOff;
    }

    void MouseHandlerReturned()
    {
        if (_savedRegs is { } r)
        {
            Cpu.AX = r[0]; Cpu.BX = r[1]; Cpu.CX = r[2]; Cpu.DX = r[3];
            Cpu.SI = r[4]; Cpu.DI = r[5]; Cpu.BP = r[6]; Cpu.DS = r[7]; Cpu.ES = r[8];
        }
        _savedRegs = null;
        _handlerBusy = false;
    }
}
