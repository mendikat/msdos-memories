using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>
/// Motor gráfico de la S3 Trio64, compatible con el del 8514/A: líneas (Bresenham, radiales y de trazo corto),
/// rellenos de rectángulo, copias de bloques (BitBlt) con las 16 operaciones lógicas, rellenos con patrón de 8 × 8 y
/// transferencias de imagen desde y hacia la CPU por PIX_TRANS (E2E8h), en color o monocromas (expansión de un bit
/// por píxel a los colores de primer plano y fondo). Respeta la máscara de escritura y el rectángulo de recorte.
/// Las órdenes se ejecutan al instante: el estado (9AE8h) nunca está ocupado.
/// </summary>
public sealed partial class S3Trio64
{
    // Registros (índice = puerto >> 10: 82E8h → 20h...)
    const int CurY = 0x20, CurX = 0x21, DestYAxialStep = 0x22, DestXDiagonalStep = 0x23, ErrorTerm = 0x24,
        MajorAxisCount = 0x25, Command = 0x26, ShortStroke = 0x27, BackColor = 0x28, ForeColor = 0x29, WriteMask = 0x2A,
        ReadMask = 0x2B, ColorCompare = 0x2C, BackMix = 0x2D, ForeMix = 0x2E, Multifunction = 0x2F, PixelTransfer = 0x38,
        SubsystemControl = 0x10, AdvancedFunction = 0x12;

    static readonly ushort[] AcceleratorPorts =
    [
        0x42E8, 0x4AE8, 0x82E8, 0x86E8, 0x8AE8, 0x8EE8, 0x92E8, 0x96E8, 0x9AE8, 0x9EE8,
        0xA2E8, 0xA6E8, 0xAAE8, 0xAEE8, 0xB2E8, 0xB6E8, 0xBAE8, 0xBEE8, 0xE2E8,
    ];

    int _curX, _curY, _destX, _destY, _errorTerm, _majorCount, _minorCount;
    ushort _command;
    uint _backColor, _foreColor, _writeMask, _readMask, _colorCompare;
    byte _backMix, _foreMix;
    ushort _pixelControl, _multiMisc, _readSelect;
    int _scissorTop, _scissorLeft, _scissorBottom, _scissorRight;
    bool _upperWord; // en 32 bits, la siguiente escritura de 16 bits de un color va a la mitad alta
    readonly byte[] _lowBytes = new byte[64], _highBytes = new byte[64];

    // Transferencia por PIX_TRANS en curso
    bool _transferring, _reading, _monoTransfer;
    int _transferX, _transferY, _transferLeft, _transferRight, _transferRows, _transferDy;
    readonly byte[] _unit = new byte[4];
    int _unitBytes, _unitFill;
    readonly Queue<byte> _readQueue = new();

    public void RegisterPorts(IoBus io)
    {
        foreach (ushort port in AcceleratorPorts) io.Register(port, 4, this);
    }

    void ResetAccelerator()
    {
        _writeMask = _readMask = 0xFFFFFFFF;
        _scissorTop = _scissorLeft = 0;
        _scissorBottom = _scissorRight = 0xFFF;
        _pixelControl = 0;
        _foreMix = 0x27; // primer plano: color de primer plano, operación "fuente"
        _backMix = 0x07;
        _transferring = _reading = false;
        _readQueue.Clear();
        _upperWord = false;
    }

    #region Puertos

    public byte In8(ushort port)
    {
        int register = port >> 10, offset = port & 3;
        if (register == PixelTransfer) return ReadPixelTransfer();
        ushort value = register switch
        {
            Command => (ushort)(0x0400 | (_reading && _readQueue.Count + _transferRows > 0 ? 0x0100 : 0)), // FIFO vacía; datos listos
            SubsystemControl => 0x0000,
            CurY => (ushort)_curY,
            CurX => (ushort)_curX,
            DestYAxialStep => (ushort)_destY,
            DestXDiagonalStep => (ushort)_destX,
            ErrorTerm => (ushort)_errorTerm,
            MajorAxisCount => (ushort)_majorCount,
            ForeColor => (ushort)_foreColor,
            BackColor => (ushort)_backColor,
            WriteMask => (ushort)_writeMask,
            ReadMask => (ushort)_readMask,
            Multifunction => ReadMultifunction(),
            _ => 0xFFFF,
        };
        return offset switch { 0 => (byte)value, 1 => (byte)(value >> 8), _ => 0 };
    }

    public void Out8(ushort port, byte value)
    {
        int register = port >> 10, offset = port & 3;
        if (register == PixelTransfer)
        {
            PixelTransferByte(value);
            return;
        }
        switch (offset)
        {
            case 0: _lowBytes[register] = value; break;
            case 1: WriteRegister(register, (ushort)(value << 8 | _lowBytes[register]), upper: false); break;
            case 2: _highBytes[register] = value; break;
            case 3: WriteRegister(register, (ushort)(value << 8 | _highBytes[register]), upper: true); break;
        }
    }

    ushort ReadMultifunction() => (_readSelect & 7) switch
    {
        0 => (ushort)_minorCount,
        1 => (ushort)_scissorTop,
        2 => (ushort)_scissorLeft,
        3 => (ushort)_scissorBottom,
        4 => (ushort)_scissorRight,
        5 => _pixelControl,
        6 => _multiMisc,
        _ => 0,
    };

    void WriteRegister(int register, ushort value, bool upper)
    {
        switch (register)
        {
            case CurY: _curY = value & 0x0FFF; break;
            case CurX: _curX = value & 0x0FFF; break;
            case DestYAxialStep: _destY = value & 0x3FFF; break;
            case DestXDiagonalStep: _destX = value & 0x3FFF; break;
            case ErrorTerm: _errorTerm = value & 0x3FFF; break;
            case MajorAxisCount: _majorCount = value & 0x0FFF; break;
            case Command: _command = value; Execute(); break;
            case ShortStroke:
                DrawShortStroke((byte)value);
                DrawShortStroke((byte)(value >> 8));
                break;
            case BackColor: SetColor(ref _backColor, value, upper); break;
            case ForeColor: SetColor(ref _foreColor, value, upper); break;
            case WriteMask: SetColor(ref _writeMask, value, upper); break;
            case ReadMask: SetColor(ref _readMask, value, upper); break;
            case ColorCompare: SetColor(ref _colorCompare, value, upper); break;
            case BackMix: _backMix = (byte)value; break;
            case ForeMix: _foreMix = (byte)value; break;
            case Multifunction:
            {
                int data = value & 0x0FFF;
                switch (value >> 12)
                {
                    case 0x0: _minorCount = data; break;
                    case 0x1: _scissorTop = data; break;
                    case 0x2: _scissorLeft = data; break;
                    case 0x3: _scissorBottom = data; break;
                    case 0x4: _scissorRight = data; break;
                    case 0xA: _pixelControl = (ushort)data; break;
                    case 0xE: _multiMisc = (ushort)data; break;
                    case 0xF: _readSelect = (ushort)data; break;
                }
                break;
            }
        }
    }

    /// <summary>
    /// Los colores y máscaras son de 8, 16 o 32 bits según la profundidad. En 32 bits llegan en dos escrituras de 16:
    /// con 32 bits por E/S (MULT_MISC bit 9) cada una va a su mitad; si no, se alternan baja y alta.
    /// </summary>
    void SetColor(ref uint target, ushort value, bool upper)
    {
        switch (BytesPerPixel)
        {
            case 1: target = (byte)value; break;
            case 2: target = value; break;
            default:
                bool high = (_multiMisc & 0x200) != 0 ? upper : _upperWord;
                target = high ? target & 0x0000FFFF | (uint)value << 16 : target & 0xFFFF0000 | value;
                if ((_multiMisc & 0x200) == 0) _upperWord = !_upperWord;
                break;
        }
    }

    #endregion

    #region Memoria de vídeo vista por el motor

    /// <summary>Bytes por píxel del motor gráfico (CR50 bits 4-5).</summary>
    int BytesPerPixel => (Crtc[0x50] & 0x30) switch { 0x10 => 2, 0x30 => 4, _ => 1 };

    /// <summary>Ancho en píxeles de la memoria para el motor (CR50 bits 7-6 y 0).</summary>
    int EngineWidth => (Crtc[0x50] & 0xC1) switch
    {
        0x01 => 1152, 0x40 => 640, 0x80 => 800, 0xC0 => 1280, 0x81 => 1600, 0xC1 => 2048, _ => 1024,
    };

    uint ColorMask => BytesPerPixel switch { 1 => 0xFF, 2 => 0xFFFF, _ => 0xFFFFFFFF };

    uint GetPixel(int x, int y)
    {
        int bpp = BytesPerPixel;
        int address = ((y & 0xFFF) * EngineWidth + (x & 0xFFF)) * bpp;
        var memory = _vga.SvgaMemory;
        const int mask = VgaDevice.SvgaMemorySize - 1;
        uint value = memory[address & mask];
        if (bpp >= 2) value |= (uint)memory[(address + 1) & mask] << 8;
        if (bpp == 4) value |= (uint)memory[(address + 2) & mask] << 16 | (uint)memory[(address + 3) & mask] << 24;
        return value;
    }

    void PutPixel(int x, int y, uint value)
    {
        x &= 0xFFF;
        y &= 0xFFF;
        if (x < _scissorLeft || x > _scissorRight || y < _scissorTop || y > _scissorBottom) return;
        int bpp = BytesPerPixel;
        int address = (y * EngineWidth + x) * bpp;
        var memory = _vga.SvgaMemory;
        const int mask = VgaDevice.SvgaMemorySize - 1;
        for (int i = 0; i < bpp; i++)
        {
            byte keep = (byte)~(_writeMask >> (i * 8));
            ref byte b = ref memory[(address + i) & mask];
            b = (byte)(b & keep | (byte)(value >> (i * 8)) & ~keep);
        }
    }

    /// <summary>Las 16 operaciones lógicas del 8514/A entre la fuente y el destino (bits 0-3 del registro de mezcla).</summary>
    static uint Mix(int function, uint source, uint destination) => (function & 0x0F) switch
    {
        0x0 => ~destination,
        0x1 => 0,
        0x2 => 0xFFFFFFFF,
        0x3 => destination,
        0x4 => ~source,
        0x5 => source ^ destination,
        0x6 => ~(source ^ destination),
        0x7 => source,
        0x8 => ~(source & destination),
        0x9 => ~source | destination,
        0xA => source | ~destination,
        0xB => source | destination,
        0xC => source & destination,
        0xD => source & ~destination,
        0xE => ~source & destination,
        _ => ~(source | destination),
    };

    /// <summary>Dibuja un píxel con una mezcla: los bits 5-6 eligen la fuente (fondo, primer plano, CPU o memoria).</summary>
    void Plot(int x, int y, byte mix, uint cpuOrMemory)
    {
        uint source = ((mix >> 5) & 3) switch { 0 => _backColor, 1 => _foreColor, _ => cpuOrMemory };
        uint destination = GetPixel(x, y);
        PutPixel(x, y, Mix(mix, source, destination) & ColorMask);
    }

    /// <summary>
    /// Mezcla según PIX_CNTL (bits 6-7): siempre la de primer plano, o la que elija un bit (de la CPU o de la memoria
    /// de vídeo a través de la máscara de lectura).
    /// </summary>
    int MixSelect => (_pixelControl >> 6) & 3;

    #endregion

    #region Órdenes

    void Execute()
    {
        _transferring = _reading = false;
        _readQueue.Clear();
        int command = _command >> 13;
        switch (command)
        {
            case 1: // línea
            case 5: // línea de polígono (se dibuja igual)
                if ((_command & 0x08) != 0) DrawRadialLine();
                else DrawLine();
                break;
            case 2: // rectángulo
            case 3: // relleno de polígono: se trata como rectángulo
                if ((_command & 0x100) != 0) StartTransfer();
                else FillRectangle();
                break;
            case 6: BitBlt(); break;
            case 7: PatternFill(); break;
        }
    }

    bool Draws => (_command & 0x10) != 0;

    static int Signed14(int value) => (value & 0x2000) != 0 ? value - 0x4000 : value;

    /// <summary>Línea de Bresenham con los términos que calcula el controlador (error, paso axial y diagonal).</summary>
    void DrawLine()
    {
        int x = _curX, y = _curY;
        int sx = (_command & 0x20) != 0 ? 1 : -1, sy = (_command & 0x80) != 0 ? 1 : -1;
        bool yMajor = (_command & 0x40) != 0;
        int error = Signed14(_errorTerm), axial = Signed14(_destY), diagonal = Signed14(_destX);
        bool lastPixelOff = (_command & 0x04) != 0;
        for (int i = 0; i <= _majorCount; i++)
        {
            if (Draws && !(lastPixelOff && i == _majorCount)) Plot(x, y, _foreMix, _foreColor);
            if (yMajor) y += sy; else x += sx;
            if (error >= 0)
            {
                if (yMajor) x += sx; else y += sy;
                error += diagonal;
            }
            else error += axial;
        }
        _curX = x & 0xFFF;
        _curY = y & 0xFFF;
        _errorTerm = error & 0x3FFF;
    }

    static readonly (int Dx, int Dy)[] Directions = [(1, 0), (1, -1), (0, -1), (-1, -1), (-1, 0), (-1, 1), (0, 1), (1, 1)];

    /// <summary>Línea radial: dirección en múltiplos de 45° (bits 5-7) y longitud en MAJ_AXIS_PCNT.</summary>
    void DrawRadialLine()
    {
        var (dx, dy) = Directions[(_command >> 5) & 7];
        bool lastPixelOff = (_command & 0x04) != 0;
        int x = _curX, y = _curY;
        for (int i = 0; i <= _majorCount; i++)
        {
            if (Draws && !(lastPixelOff && i == _majorCount)) Plot(x, y, _foreMix, _foreColor);
            x += dx;
            y += dy;
        }
        _curX = x & 0xFFF;
        _curY = y & 0xFFF;
    }

    /// <summary>Vector corto: bits 5-7 dirección, bit 4 dibujar, bits 0-3 longitud.</summary>
    void DrawShortStroke(byte vector)
    {
        var (dx, dy) = Directions[(vector >> 5) & 7];
        int length = vector & 0x0F;
        for (int i = 0; i < length; i++)
        {
            if ((vector & 0x10) != 0 && !((_command & 0x04) != 0 && i == length - 1)) Plot(_curX, _curY, _foreMix, _foreColor);
            _curX = (_curX + dx) & 0xFFF;
            _curY = (_curY + dy) & 0xFFF;
        }
    }

    void FillRectangle()
    {
        int dx = (_command & 0x20) != 0 ? 1 : -1, dy = (_command & 0x80) != 0 ? 1 : -1;
        int y = _curY, x = _curX;
        for (int row = 0; row <= _minorCount; row++)
        {
            x = _curX;
            for (int col = 0; col <= _majorCount; col++)
            {
                if (Draws) Plot(x, y, _foreMix, _foreColor);
                x += dx;
            }
            y += dy;
        }
        _curX = x & 0xFFF;
        _curY = y & 0xFFF;
    }

    /// <summary>
    /// Copia de CUR_X/CUR_Y a DESTX/DESTY. Con la mezcla elegida por la memoria (PIX_CNTL = C0h) la fuente es un mapa
    /// de bits: cada píxel, a través de la máscara de lectura, elige el primer plano o el fondo (expansión de color).
    /// </summary>
    void BitBlt()
    {
        int dx = (_command & 0x20) != 0 ? 1 : -1, dy = (_command & 0x80) != 0 ? 1 : -1;
        int sy = _curY, ty = _destY & 0xFFF;
        for (int row = 0; row <= _minorCount; row++)
        {
            int sx = _curX, tx = _destX & 0xFFF;
            for (int col = 0; col <= _majorCount; col++)
            {
                uint source = GetPixel(sx, sy);
                byte mix = MixSelect == 3 ? (source & _readMask) != 0 ? _foreMix : _backMix : _foreMix;
                Plot(tx, ty, mix, source);
                sx += dx;
                tx += dx;
            }
            sy += dy;
            ty += dy;
        }
        _curY = sy & 0xFFF;
        _destY = ty & 0xFFF;
    }

    /// <summary>Relleno con el patrón de 8 × 8 que hay en la memoria en CUR_X/CUR_Y, alineado con el destino.</summary>
    void PatternFill()
    {
        int dx = (_command & 0x20) != 0 ? 1 : -1, dy = (_command & 0x80) != 0 ? 1 : -1;
        int ty = _destY & 0xFFF;
        for (int row = 0; row <= _minorCount; row++)
        {
            int tx = _destX & 0xFFF;
            for (int col = 0; col <= _majorCount; col++)
            {
                uint source = GetPixel(_curX + (tx & 7), _curY + (ty & 7));
                byte mix = MixSelect == 3 ? (source & _readMask) != 0 ? _foreMix : _backMix : _foreMix;
                Plot(tx, ty, mix, source);
                tx += dx;
            }
            ty += dy;
        }
        _destY = ty & 0xFFF;
    }

    #endregion

    #region Transferencias por PIX_TRANS

    /// <summary>
    /// Rectángulo cuyos píxeles (o bits, con PIX_CNTL = 80h) manda o lee la CPU por PIX_TRANS. El ancho de bus
    /// (bits 9-10 de la orden) fija cómo se agrupan los bytes; al final de cada fila se descarta el resto del grupo.
    /// </summary>
    void StartTransfer()
    {
        _transferLeft = _curX;
        _transferRight = _curX + _majorCount;
        _transferX = _curX;
        _transferY = _curY;
        _transferRows = _minorCount + 1;
        _transferDy = (_command & 0x80) != 0 ? 1 : -1;
        _unitBytes = ((_command >> 9) & 3) switch { 0 => 1, 1 => 2, _ => 4 };
        _unitFill = 0;
        _monoTransfer = MixSelect == 2;
        if ((_command & 0x01) == 0) _reading = true;
        else _transferring = true;
    }

    /// <summary>Avanza al siguiente píxel de la transferencia. Devuelve true si se acaba la fila.</summary>
    bool AdvanceTransfer()
    {
        if (++_transferX <= _transferRight) return false;
        _transferX = _transferLeft;
        _transferY = (_transferY + _transferDy) & 0xFFF;
        if (--_transferRows == 0) _transferring = false;
        return true;
    }

    void PixelTransferByte(byte value)
    {
        if (!_transferring) return;
        _unit[_unitFill++] = value;
        int bpp = BytesPerPixel;
        int needed = _monoTransfer ? _unitBytes : Math.Max(_unitBytes, bpp);
        if (_unitFill < needed) return;
        _unitFill = 0;
        if ((_command & 0x1000) != 0) // intercambio de bytes en cada palabra
            for (int i = 0; i + 1 < needed; i += 2) (_unit[i], _unit[i + 1]) = (_unit[i + 1], _unit[i]);

        if (_monoTransfer)
        {
            // Bits de izquierda a derecha, del más significativo de cada byte; los grupos son de 8 o de 16 bits
            int chunkBytes = Math.Min(needed, 2);
            for (int chunk = 0; chunk < needed && _transferring; chunk += chunkBytes)
            {
                for (int bit = 0; bit < chunkBytes * 8; bit++)
                {
                    bool set = (_unit[chunk + bit / 8] & (0x80 >> (bit & 7))) != 0;
                    Plot(_transferX, _transferY, set ? _foreMix : _backMix, 0);
                    if (AdvanceTransfer() || !_transferring) break;
                }
            }
        }
        else
        {
            bool padRows = !(bpp == 1 && needed == 4);
            for (int i = 0; i + bpp <= needed && _transferring; i += bpp)
            {
                uint pixel = _unit[i];
                if (bpp >= 2) pixel |= (uint)_unit[i + 1] << 8;
                if (bpp == 4) pixel |= (uint)_unit[i + 2] << 16 | (uint)_unit[i + 3] << 24;
                Plot(_transferX, _transferY, _foreMix, pixel);
                if (AdvanceTransfer() && padRows) break;
            }
        }
        if (!_transferring)
        {
            _curX = _transferX;
            _curY = _transferY;
        }
    }

    byte ReadPixelTransfer()
    {
        if (_readQueue.Count == 0 && _reading && _transferRows > 0)
        {
            // Un grupo del ancho del bus con los píxeles siguientes (relleno con ceros al final de la fila)
            int bpp = BytesPerPixel;
            int bytes = Math.Max(_unitBytes, bpp);
            for (int i = 0; i < bytes; i += bpp)
            {
                uint pixel = _transferRows > 0 ? GetPixel(_transferX, _transferY) : 0;
                for (int b = 0; b < bpp; b++) _readQueue.Enqueue((byte)(pixel >> (b * 8)));
                if (_transferRows == 0) continue;
                bool newRow = ++_transferX > _transferRight;
                if (!newRow) continue;
                _transferX = _transferLeft;
                _transferY = (_transferY + _transferDy) & 0xFFF;
                if (--_transferRows == 0) _reading = false;
                for (int pad = i + bpp; pad < bytes; pad++) _readQueue.Enqueue(0);
                break;
            }
        }
        return _readQueue.Count > 0 ? _readQueue.Dequeue() : (byte)0xFF;
    }

    #endregion
}
