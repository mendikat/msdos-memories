using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>Modo SVGA empaquetado (VESA): 8 bits por píxel con paleta, o color directo de 15, 16 o 32 bits.</summary>
public sealed record SvgaMode(int Number, int Width, int Height, int BytesPerLine, int BitsPerPixel = 8)
{
    public int BytesPerPixel => (BitsPerPixel + 7) / 8;
}

/// <summary>
/// VGA: registros (3C0h-3DFh) y memoria planar de 4 × 64 KB mapeada en A0000h-AFFFFh, con los modos de
/// escritura 0-3, latches, función lógica, máscara de bits, set/reset, comparación de color y chain-4.
/// El texto (B8000h) y los modos CGA viven en la RAM normal; las fuentes de texto están en el plano 2,
/// como en la VGA real (el BIOS las carga con INT 10h AX=11xxh).
/// </summary>
public sealed class VgaDevice : IIoDevice, IMemoryDevice
{
    public const int FontBlocks = 8;
    public const int BytesPerGlyph = 32;
    public const int PlaneSize = 0x10000;

    readonly Func<double> _nowMs;
    int _crtcIndex, _seqIndex, _gfxIndex, _attrIndex;
    bool _attrFlipFlop;
    int _dacReadIndex, _dacWriteIndex, _dacComponent;
    readonly byte[] _dacLatch = new byte[3];
    readonly byte[] _latch = new byte[4];

    public VgaDevice(Func<double> nowMs)
    {
        _nowMs = nowMs;
        Planes = [new byte[PlaneSize], new byte[PlaneSize], new byte[PlaneSize], new byte[PlaneSize]];
        ResetPalette();
    }

    /// <summary>Los cuatro planos de memoria de vídeo.</summary>
    public byte[][] Planes { get; }

    /// <summary>Desplazamiento de un bloque de fuente dentro del plano 2 (orden de la VGA: 0, 16K, 32K, 48K, 8K...).</summary>
    public static int FontBlockOffset(int block) => (block & 3) * 0x4000 + (block >> 2) * 0x2000;

    public void ClearPlanes()
    {
        foreach (var plane in Planes) Array.Clear(plane);
    }

    /// <summary>Carga los registros de un modo de la tabla del BIOS.</summary>
    public void Program(byte misc, ReadOnlySpan<byte> sequencer, ReadOnlySpan<byte> crtc, ReadOnlySpan<byte> graphics, ReadOnlySpan<byte> attribute)
    {
        MiscOutput = misc;
        Sequencer[0] = 0x03;
        sequencer.CopyTo(Sequencer.AsSpan(1));
        crtc.CopyTo(Crtc);
        graphics.CopyTo(Graphics);
        attribute.CopyTo(Attribute);
        Version++;
    }

    #region SVGA (VESA)

    /// <summary>Memoria de vídeo de la SVGA: 2 MB empaquetados (un byte por píxel en los modos de 256 colores).</summary>
    public const int SvgaMemorySize = 2 * 1024 * 1024;

    public byte[] SvgaMemory { get; } = new byte[SvgaMemorySize];

    /// <summary>Modo SVGA activo (null en los modos VGA estándar). Lo fija el BIOS VESA.</summary>
    public SvgaMode? Svga { get; set; }

    /// <summary>Posición de la ventana A0000h dentro de la memoria SVGA, en unidades de 64 KB.</summary>
    public int SvgaBank { get; set; }

    /// <summary>Primer byte visible (VBE 4F07h: desplazamiento de la imagen y doble búfer).</summary>
    public int SvgaDisplayStart { get; set; }

    /// <summary>Extensiones de la S3 Trio64 (registros extendidos, acelerador), si la tarjeta lo es.</summary>
    public S3Trio64? S3 { get; set; }

    /// <summary>Número de registros estándar del CRTC y del secuenciador de la VGA.</summary>
    const int StandardCrtc = 0x19, StandardSequencer = 5;

    #endregion

    #region Memoria planar (A0000h)

    int ReadMap => Graphics[4] & 3;
    bool Chain4 => (Sequencer[4] & 0x08) != 0;

    public byte Read(uint address)
    {
        uint offset = address & 0xFFFF;
        if (S3 is { MemoryMappedIo: true } s3) return s3.MmioRead(offset);
        if (Svga != null) return SvgaMemory[((SvgaBank << 16) + (int)offset) & (SvgaMemorySize - 1)];
        if (Chain4) return Planes[offset & 3][offset >> 2];

        for (int p = 0; p < 4; p++) _latch[p] = Planes[p][offset];
        if ((Graphics[5] & 0x08) == 0) return _latch[ReadMap];

        // Modo de lectura 1: bits cuyo color coincide con "color compare" en los planos no ignorados
        byte compare = Graphics[2], care = Graphics[7];
        int result = 0xFF;
        for (int p = 0; p < 4; p++)
        {
            if ((care & (1 << p)) == 0) continue;
            byte want = (compare & (1 << p)) != 0 ? (byte)0xFF : (byte)0x00;
            result &= ~(_latch[p] ^ want);
        }
        return (byte)result;
    }

    /// <summary>Bytes escritos por la CPU en la memoria de vídeo (para medir fotogramas por segundo).</summary>
    public long CpuWrites;

    public void Write(uint address, byte value)
    {
        CpuWrites++;
        uint offset = address & 0xFFFF;
        if (S3 is { MemoryMappedIo: true } s3)
        {
            s3.MmioWrite(offset, value);
            return;
        }
        if (Svga != null)
        {
            SvgaMemory[((SvgaBank << 16) + (int)offset) & (SvgaMemorySize - 1)] = value;
            return;
        }
        int mapMask = Sequencer[2] & 0x0F;
        if (Chain4)
        {
            int plane = (int)(offset & 3);
            if ((mapMask & (1 << plane)) != 0) Planes[plane][offset >> 2] = value;
            return;
        }

        int writeMode = Graphics[5] & 3;
        int rotate = Graphics[3] & 7;
        int function = (Graphics[3] >> 3) & 3;
        byte bitMask = Graphics[8];
        byte rotated = (byte)((value >> rotate) | (value << (8 - rotate)));

        for (int p = 0; p < 4; p++)
        {
            if ((mapMask & (1 << p)) == 0) continue;
            byte latch = _latch[p];
            byte data, mask = bitMask;
            switch (writeMode)
            {
                case 1:
                    Planes[p][offset] = latch;
                    continue;
                case 2:
                    data = (value & (1 << p)) != 0 ? (byte)0xFF : (byte)0x00;
                    break;
                case 3:
                    mask &= rotated;
                    data = (Graphics[0] & (1 << p)) != 0 ? (byte)0xFF : (byte)0x00;
                    break;
                default:
                    data = (Graphics[1] & (1 << p)) != 0
                        ? (Graphics[0] & (1 << p)) != 0 ? (byte)0xFF : (byte)0x00
                        : rotated;
                    break;
            }
            data = function switch
            {
                1 => (byte)(data & latch),
                2 => (byte)(data | latch),
                3 => (byte)(data ^ latch),
                _ => data,
            };
            Planes[p][offset] = (byte)((data & mask) | (latch & ~mask));
        }
    }

    #endregion

    /// <summary>Registros del CRTC: 00h-18h en la VGA; hasta 7Fh con los extendidos de la S3.</summary>
    public byte[] Crtc { get; } = new byte[0x80];

    /// <summary>Registros del secuenciador: 00h-04h en la VGA; hasta 1Fh con los extendidos de la S3.</summary>
    public byte[] Sequencer { get; } = new byte[0x20];
    public byte[] Graphics { get; } = new byte[9];
    public byte[] Attribute { get; } = new byte[0x15];

    /// <summary>DAC: 256 entradas × RGB de 6 bits.</summary>
    public byte[] Dac { get; } = new byte[256 * 3];

    public byte PelMask { get; set; } = 0xFF;
    public byte MiscOutput { get; set; } = 0x67;

    /// <summary>Fuentes de texto: el plano 2 (8 bloques de 256 caracteres × 32 bytes).</summary>
    public byte[] FontMemory => Planes[2];

    /// <summary>Se incrementa cada vez que cambian la fuente o la paleta (para invalidar cachés del renderizador).</summary>
    public int Version { get; private set; }

    public void RegisterPorts(IoBus io)
    {
        io.Register(0x3C0, 0x10, this);
        io.Register(0x3D4, 2, this);
        io.Register(0x3DA, 1, this);
        io.Register(0x3B4, 2, this);
        io.Register(0x3BA, 1, this);
    }

    /// <summary>Paleta estándar: los registros de atributo apuntan a las 16 entradas EGA dentro de las 64 primeras del DAC.</summary>
    public void ResetPalette()
    {
        byte[] attr = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x14, 0x07, 0x38, 0x39, 0x3A, 0x3B, 0x3C, 0x3D, 0x3E, 0x3F];
        attr.CopyTo(Attribute, 0);
        Attribute[0x10] = 0x0C; // texto, 9 puntos con caracteres gráficos, parpadeo activo
        Attribute[0x12] = 0x0F;
        LoadEgaDac();
    }

    /// <summary>64 primeras entradas del DAC en formato EGA rgbRGB (bits 0-2 = 2/3 de intensidad, 3-5 = 1/3).</summary>
    public void LoadEgaDac()
    {
        for (int i = 0; i < 64; i++)
        {
            SetDac(i, ((i >> 2) & 1) * 42 + ((i >> 5) & 1) * 21,
                      ((i >> 1) & 1) * 42 + ((i >> 4) & 1) * 21,
                      (i & 1) * 42 + ((i >> 3) & 1) * 21);
        }
        Version++;
    }

    /// <summary>
    /// 64 primeras entradas en formato CGA (bits 0-2 = RGB, bit 4 = intensidad), la que usan los modos
    /// 4, 5, 6, 0Dh y 0Eh: sus registros de atributo valen 00-07 y 10-17h.
    /// </summary>
    public void LoadCgaDac()
    {
        for (int i = 0; i < 64; i++)
        {
            var (r, g, b) = Cga16((i & 7) | ((i & 0x10) >> 1));
            SetDac(i, r, g, b);
        }
        Version++;
    }

    /// <summary>Paleta por defecto de 256 colores del modo 13h: 16 colores CGA, 16 grises y 216 tonos.</summary>
    public void LoadDefault256Dac()
    {
        for (int i = 0; i < 16; i++)
        {
            var (r, g, b) = Cga16(i);
            SetDac(i, r, g, b);
        }
        int[] grays = [0, 5, 8, 11, 14, 17, 20, 24, 28, 32, 36, 40, 45, 50, 56, 63];
        for (int i = 0; i < 16; i++) SetDac(16 + i, grays[i], grays[i], grays[i]);

        // 9 bloques de 24 tonos: 3 intensidades × 3 saturaciones, recorriendo el círculo de color
        int index = 32;
        foreach (var (high, low) in new[] { (63, 0), (63, 31), (63, 45), (28, 0), (28, 14), (28, 20), (16, 0), (16, 8), (16, 11) })
        {
            for (int step = 0; step < 24; step++)
            {
                int phase = step / 4, t = step % 4;
                int up = low + (high - low) * t / 4, down = high - (high - low) * t / 4;
                var (r, g, b) = phase switch
                {
                    0 => (up, low, high),                               // azul → magenta
                    1 => (high, low, down),                             // magenta → rojo
                    2 => (high, up, low),                               // rojo → amarillo
                    3 => (down, high, low),                             // amarillo → verde
                    4 => (low, high, up),                               // verde → cian
                    _ => (low, down, high),                             // cian → azul
                };
                SetDac(index++, r, g, b);
            }
        }
        for (; index < 256; index++) SetDac(index, 0, 0, 0);
        Version++;
    }

    static (int R, int G, int B) Cga16(int c)
    {
        if (c == 6) return (42, 21, 0); // marrón
        int i = (c & 8) != 0 ? 21 : 0;
        return (((c >> 2) & 1) * 42 + i, ((c >> 1) & 1) * 42 + i, (c & 1) * 42 + i);
    }

    void SetDac(int index, int r, int g, int b)
    {
        Dac[index * 3] = (byte)r;
        Dac[index * 3 + 1] = (byte)g;
        Dac[index * 3 + 2] = (byte)b;
    }

    /// <summary>Marca la paleta o los registros como modificados desde fuera (BIOS).</summary>
    public void MarkDirty() => Version++;

    /// <summary>Copia una fuente (bytesPerChar filas por carácter) a un bloque de la memoria de fuentes.</summary>
    public void LoadFont(int block, int firstChar, int count, int bytesPerChar, ReadOnlySpan<byte> data)
    {
        for (int c = 0; c < count && firstChar + c < 256; c++)
        {
            int dest = FontBlockOffset(block) + (firstChar + c) * BytesPerGlyph;
            FontMemory.AsSpan(dest, BytesPerGlyph).Clear();
            data.Slice(c * bytesPerChar, bytesPerChar).CopyTo(FontMemory.AsSpan(dest));
        }
        Version++;
    }

    /// <summary>Estado de retrazado en 3DAh, derivado del reloj emulado (70 Hz, 449 líneas).</summary>
    byte InputStatus1()
    {
        const double frameMs = 1000.0 / 70.086;
        const double lineMs = frameMs / 449;
        double t = _nowMs() % frameMs;
        bool vretrace = t >= lineMs * 412 && t < lineMs * 414;
        bool blank = t >= lineMs * 400 || (t % lineMs) >= lineMs * 0.8;
        return (byte)((blank ? 0x01 : 0) | (vretrace ? 0x08 : 0));
    }

    public byte In8(ushort port)
    {
        switch (port)
        {
            case 0x3C0: return (byte)_attrIndex;
            case 0x3C1: return (_attrIndex & 0x1F) < Attribute.Length ? Attribute[_attrIndex & 0x1F] : (byte)0;
            case 0x3C2: return 0x10; // estado de entrada 0 (conmutadores)
            case 0x3CA: return 0x00; // control de rasgos (lectura): las salidas FC0/FC1 a cero
            case 0x3C4: return (byte)_seqIndex;
            case 0x3C5:
                if (_seqIndex < StandardSequencer) return Sequencer[_seqIndex];
                return S3?.ReadSequencer(_seqIndex) ?? 0;
            case 0x3C6: return PelMask;
            case 0x3C7: return 0x03; // DAC en modo lectura
            case 0x3C8: return (byte)_dacWriteIndex;
            case 0x3C9:
            {
                byte v = Dac[_dacReadIndex * 3 + _dacComponent];
                if (++_dacComponent == 3)
                {
                    _dacComponent = 0;
                    _dacReadIndex = (_dacReadIndex + 1) & 0xFF;
                }
                return v;
            }
            case 0x3CC: return MiscOutput;
            case 0x3CE: return (byte)_gfxIndex;
            case 0x3CF: return _gfxIndex < Graphics.Length ? Graphics[_gfxIndex] : (byte)0;
            case 0x3D4: case 0x3B4: return (byte)_crtcIndex;
            case 0x3D5: case 0x3B5:
                if (_crtcIndex < StandardCrtc) return Crtc[_crtcIndex];
                return S3?.ReadCrtc(_crtcIndex) ?? 0;
            case 0x3DA: case 0x3BA:
                _attrFlipFlop = false;
                return InputStatus1();
            default: return 0xFF;
        }
    }

    public void Out8(ushort port, byte value)
    {
        switch (port)
        {
            case 0x3C0:
                if (!_attrFlipFlop) _attrIndex = value & 0x3F;
                else if ((_attrIndex & 0x1F) < Attribute.Length)
                {
                    Attribute[_attrIndex & 0x1F] = value;
                    Version++;
                }
                _attrFlipFlop = !_attrFlipFlop;
                break;
            case 0x3C2: MiscOutput = value; break;
            case 0x3C4: _seqIndex = value & (S3 != null ? 0x1F : 0x07); break;
            case 0x3C5:
                if (_seqIndex < StandardSequencer) Sequencer[_seqIndex] = value;
                else S3?.WriteSequencer(_seqIndex, value);
                break;
            case 0x3C6: PelMask = value; Version++; break;
            case 0x3C7: _dacReadIndex = value; _dacComponent = 0; break;
            case 0x3C8: _dacWriteIndex = value; _dacComponent = 0; break;
            case 0x3C9:
                _dacLatch[_dacComponent] = (byte)(value & 0x3F);
                if (++_dacComponent == 3)
                {
                    _dacLatch.CopyTo(Dac, _dacWriteIndex * 3);
                    _dacComponent = 0;
                    _dacWriteIndex = (_dacWriteIndex + 1) & 0xFF;
                    Version++;
                }
                break;
            case 0x3CE: _gfxIndex = value & 0x0F; break;
            case 0x3CF: if (_gfxIndex < Graphics.Length) Graphics[_gfxIndex] = value; break;
            case 0x3D4: case 0x3B4: _crtcIndex = value & (S3 != null ? 0x7F : 0x1F); break;
            case 0x3D5: case 0x3B5:
                if (_crtcIndex < StandardCrtc) Crtc[_crtcIndex] = value;
                else S3?.WriteCrtc(_crtcIndex, value);
                break;
        }
    }
}
