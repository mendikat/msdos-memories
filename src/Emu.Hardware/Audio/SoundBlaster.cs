using Emu.Core;
using Emu.Core.Bus;
using Emu.Core.Timing;

namespace Emu.Hardware.Audio;

/// <summary>
/// Sound Blaster 2.0, Pro 2 o 16, por omisión en 220h, IRQ 7, DMA 1 (y DMA alto 5 en la 16).
/// <list type="bullet">
/// <item>2.0 (DSP 2.01): audio de 8 bits mono por DMA (un bloque o autoinicializado, también en alta velocidad) y
/// por escritura directa al DAC.</item>
/// <item>Pro 2 (DSP 3.02): además estéreo de 8 bits (bit 1 del registro 0Eh del mezclador CT1345) y volúmenes.</item>
/// <item>16 (DSP 4.05): órdenes Bxh/Cxh con 8 o 16 bits, con o sin signo, mono o estéreo, frecuencia en Hz (41h),
/// DMA de 16 bits por el canal alto, IRQ de 16 bits (se reconoce en base+0Fh) y mezclador CT1745, que informa
/// de la IRQ y los DMA (80h/81h) y de qué IRQ está pendiente (82h).</item>
/// </list>
/// El chip FM (OPL2 en la 2.0, OPL3 en las demás) responde también en base+0..3 (Pro/16) y base+8/9.
/// Al acabar cada bloque lanza la IRQ. El DMA avanza al ritmo de la frecuencia de muestreo en tiempo emulado.
/// </summary>
public sealed class SoundBlaster : IIoDevice, ISoundSource, IStereoSoundSource
{
    public const ushort DefaultBase = 0x220;
    public const int DefaultIrq = 7;
    public const int DefaultDma = 1;
    public const int DefaultHighDma = 5;

    /// <summary>Valor de la variable BLASTER para esta configuración.</summary>
    public static string BlasterVariable(int basePort, int irq, int dma, SoundBlasterModel model = SoundBlasterModel.Sb2,
        int highDma = DefaultHighDma, bool mpu401 = false) => model switch
    {
        SoundBlasterModel.Sb16 => $"A{basePort:X3} I{irq} D{dma} H{highDma}{(mpu401 ? " P330" : "")} T6",
        SoundBlasterModel.SbPro2 => $"A{basePort:X3} I{irq} D{dma} T4",
        _ => $"A{basePort:X3} I{irq} D{dma} T3",
    };

    const float Amplitude = 0.6f;
    const string Copyright = "COPYRIGHT (C) CREATIVE TECHNOLOGY LTD, 1992.";

    readonly Scheduler _scheduler;
    readonly Dma8237 _dma;
    readonly Opl3? _opl;
    readonly Action _raiseIrq, _lowerIrq, _sync;
    readonly ushort _base;
    readonly int _irq, _dma8, _dma16;
    readonly Queue<byte> _output = new();
    readonly List<byte> _params = [];
    byte _command;
    int _paramsNeeded = -1; // -1: esperando un comando
    bool _resetLatch;
    byte _lastOutput = 0xFF, _testRegister;

    bool _speakerOn;
    double _rate = 22_050; // exacta (1 MHz / (256 - constante)): redondearla desfasa el sonido respecto a las IRQ
    int _blockSize = 0x800;
    float _levelL, _levelR; // nivel actual del DAC (±1)

    // Transferencia DMA en curso
    bool _dmaActive, _autoInit, _paused, _exitAutoInit;
    bool _bits16, _stereo, _signed, _sb16Command;
    int _dmaChannel;
    int _blockLength, _blockRemaining; // en muestras (bytes con ADPCM); en estéreo cuentan las de los dos canales
    int _samplesPerByte = 1; // 2, 3 o 4 con ADPCM
    readonly CreativeAdpcm _adpcm = new();
    bool _adpcmReference; // el próximo byte es la muestra de referencia
    double _fraction;
    ScheduledEvent? _blockEnd;
    readonly byte[] _sample = new byte[2];
    float[] _scratchL = [], _scratchR = [];

    // IRQ pendientes: bit 0 = 8 bits, bit 1 = 16 bits (registro 82h del mezclador de la 16)
    int _irqStatus;

    // Mezclador: volúmenes de 5 bits (0-31) por lado, como el CT1745; el CT1345 usa los 4 de arriba
    readonly byte[] _mixer = new byte[256];
    byte _mixerIndex;
    readonly int[] _master = new int[2], _voice = new int[2], _fm = new int[2];
    float _gainL = 1, _gainR = 1;

    /// <param name="opl">Chip FM accesible en la tarjeta; null para una tarjeta sin música FM.</param>
    /// <param name="irq">IRQ configurada (la que informa el mezclador de la 16).</param>
    public SoundBlaster(Scheduler scheduler, Dma8237 dma, Opl3? opl, Action raiseIrq, Action lowerIrq, Action sync,
        ushort basePort = DefaultBase, int dmaChannel = DefaultDma, SoundBlasterModel model = SoundBlasterModel.Sb2,
        int highDma = DefaultHighDma, int irq = DefaultIrq)
    {
        _scheduler = scheduler;
        _dma = dma;
        _opl = opl;
        _raiseIrq = raiseIrq;
        _lowerIrq = lowerIrq;
        _sync = sync;
        _base = basePort;
        _dma8 = dmaChannel;
        _dma16 = model == SoundBlasterModel.Sb16 ? highDma : dmaChannel;
        _irq = irq;
        Model = model;
        ResetMixer();
    }

    public SoundBlasterModel Model { get; }

    bool IsSb16 => Model == SoundBlasterModel.Sb16;
    bool HasMixer => Model != SoundBlasterModel.Sb2;

    public void RegisterPorts(IoBus io) => io.Register(_base, 16, this);

    /// <summary>Hay una IRQ pendiente de reconocer (para pruebas).</summary>
    public bool IrqPending => _irqStatus != 0;

    public bool Playing => _dmaActive && !_paused;

    /// <summary>La transferencia en curso es estéreo (para pruebas).</summary>
    public bool Stereo => _stereo;

    public byte In8(ushort port)
    {
        int offset = port - _base;
        switch (offset)
        {
            case 0x0: case 0x1: case 0x2: case 0x3:
                return HasMixer && _opl != null ? _opl.In8((ushort)(0x388 + offset)) : (byte)0xFF;
            case 0x4:
                return HasMixer ? _mixerIndex : (byte)0xFF;
            case 0x5:
                return HasMixer ? ReadMixer(_mixerIndex) : (byte)0xFF;
            case 0x8: case 0x9:
                return _opl?.In8((ushort)(0x388 + (offset & 1))) ?? 0xFF;
            case 0xA: // datos del DSP
                if (_output.Count > 0) _lastOutput = _output.Dequeue();
                return _lastOutput;
            case 0xC: // estado de escritura: bit 7 a cero = listo
                return 0x7F;
            case 0xE: // estado de lectura: bit 7 = hay datos. Leerlo reconoce la IRQ de 8 bits
                AcknowledgeIrq(1);
                return (byte)(_output.Count > 0 ? 0xFF : 0x7F);
            case 0xF: // la 16 reconoce aquí la IRQ de 16 bits
                if (IsSb16) AcknowledgeIrq(2);
                return 0xFF;
            default:
                return 0xFF;
        }
    }

    static readonly bool Trace = Environment.GetEnvironmentVariable("EMU_TRACE_AUDIO") == "1";

    public void Out8(ushort port, byte value)
    {
        int offset = port - _base;
        if (Trace && offset is 0x4 or 0x5 or 0x6 or 0xC) Console.Error.WriteLine($"[SB {_scheduler.NowMs,10:F2} ms] OUT {port:X3},{value:X2}");
        switch (offset)
        {
            case 0x0: case 0x1: case 0x2: case 0x3:
                if (HasMixer) _opl?.Out8((ushort)(0x388 + offset), value);
                break;
            case 0x4:
                if (HasMixer) _mixerIndex = value;
                break;
            case 0x5:
                if (HasMixer) WriteMixer(_mixerIndex, value);
                break;
            case 0x6: // reset: 1 y después 0
                if ((value & 1) != 0) _resetLatch = true;
                else if (_resetLatch)
                {
                    _resetLatch = false;
                    Reset();
                }
                break;
            case 0x8: case 0x9:
                _opl?.Out8((ushort)(0x388 + (offset & 1)), value);
                break;
            case 0xC:
                WriteDsp(value);
                break;
        }
    }

    void Reset()
    {
        _sync();
        StopDma();
        _output.Clear();
        _params.Clear();
        _paramsNeeded = -1;
        _speakerOn = false;
        _levelL = _levelR = 0;
        _blockSize = 0x800;
        if (_irqStatus != 0)
        {
            _irqStatus = 0;
            _lowerIrq();
        }
        _output.Enqueue(0xAA);
    }

    void RaiseIrq(int kind)
    {
        _irqStatus |= kind;
        _raiseIrq();
    }

    void AcknowledgeIrq(int kind)
    {
        if ((_irqStatus & kind) == 0) return;
        _irqStatus &= ~kind;
        if (_irqStatus == 0) _lowerIrq();
    }

    #region DSP

    int ParameterCount(byte command)
    {
        if (IsSb16)
        {
            if (command is >= 0xB0 and <= 0xCF) return 3; // modo + longitud
            if (command is 0x41 or 0x42 or 0x0E) return 2;
            if (command is 0x0F) return 1;
        }
        return command switch
        {
            0x10 or 0x38 or 0x40 or 0xE0 or 0xE4 => 1,
            0x14 or 0x16 or 0x17 or 0x24 or 0x48 or 0x74 or 0x75 or 0x76 or 0x77 or 0x80 => 2,
            _ => 0,
        };
    }

    void WriteDsp(byte value)
    {
        if (_paramsNeeded < 0)
        {
            _command = value;
            _paramsNeeded = ParameterCount(value);
            _params.Clear();
        }
        else
        {
            _params.Add(value);
        }
        if (_params.Count < _paramsNeeded) return;
        _paramsNeeded = -1;
        Execute(_command);
    }

    int Word => _params[0] | _params[1] << 8;

    /// <summary>Estéreo de las órdenes clásicas: el de la Pro, con el bit 1 del registro 0Eh del mezclador.</summary>
    bool ProStereo => Model == SoundBlasterModel.SbPro2 && (_mixer[0x0E] & 0x02) != 0;

    void Execute(byte command)
    {
        if (IsSb16 && command is >= 0xB0 and <= 0xCF)
        {
            StartSb16Dma(command);
            return;
        }
        switch (command)
        {
            case 0x10: // DAC directo
                _sync();
                _levelL = _levelR = (_params[0] - 128) / 128f;
                break;
            case 0x14: StartClassicDma(Word + 1, autoInit: false, 1); break;
            // ADPCM de 2, 4 y 2,6 bits; las órdenes impares empiezan por un byte de referencia
            case 0x16: case 0x17: StartClassicDma(Word + 1, false, 4, reference: command == 0x17); break;
            case 0x74: case 0x75: StartClassicDma(Word + 1, false, 2, reference: command == 0x75); break;
            case 0x76: case 0x77: StartClassicDma(Word + 1, false, 3, reference: command == 0x77); break;
            case 0x1C: case 0x90: StartClassicDma(_blockSize, autoInit: true, 1); break;
            case 0x91: StartClassicDma(_blockSize, autoInit: false, 1); break;
            case 0x1F: StartClassicDma(_blockSize, true, 4, reference: true); break;
            case 0x7D: StartClassicDma(_blockSize, true, 2, reference: true); break;
            case 0x7F: StartClassicDma(_blockSize, true, 3, reference: true); break;
            case 0x40: // constante de tiempo
                _sync();
                _rate = Math.Max(4000, 1_000_000.0 / (256 - _params[0]));
                break;
            case 0x41: case 0x42: // 16: frecuencia de salida (o entrada) en Hz, byte alto primero
                _sync();
                _rate = Math.Clamp(_params[0] << 8 | _params[1], 4000, 48_000);
                break;
            case 0x48: _blockSize = Word + 1; break;
            case 0x80: // silencio de N muestras: solo la IRQ al final
                _scheduler.ScheduleAtMs(_scheduler.NowMs + (Word + 1) * 1000.0 / _rate, () => RaiseIrq(1));
                break;
            case 0xD0: if (!_bits16) PauseDma(); break;
            case 0xD4: if (!_bits16) ContinueDma(); break;
            case 0xD5: if (_bits16) PauseDma(); break;
            case 0xD6: if (_bits16) ContinueDma(); break;
            case 0x45: if (!_bits16) _exitAutoInit = false; break; // 16: seguir con la autoinicialización
            case 0x47: if (_bits16) _exitAutoInit = false; break;
            case 0xD1: _sync(); _speakerOn = true; break;
            case 0xD3: _sync(); _speakerOn = false; break;
            case 0xD8: _output.Enqueue(_speakerOn ? (byte)0xFF : (byte)0x00); break;
            case 0xD9: if (_bits16) _exitAutoInit = true; break;
            case 0xDA: if (!_bits16) _exitAutoInit = true; break;
            case 0xE0: _output.Enqueue((byte)~_params[0]); break; // identificación
            case 0xE1: // versión del DSP
            {
                var (major, minor) = Model switch { SoundBlasterModel.Sb16 => (4, 5), SoundBlasterModel.SbPro2 => (3, 2), _ => (2, 1) };
                _output.Enqueue((byte)major);
                _output.Enqueue((byte)minor);
                break;
            }
            case 0xE3: // 16: texto de copyright
                if (!IsSb16) break;
                foreach (char c in Copyright) _output.Enqueue((byte)c);
                _output.Enqueue(0);
                break;
            case 0xE4: _testRegister = _params[0]; break;
            case 0xE8: _output.Enqueue(_testRegister); break;
            case 0xF2: RaiseIrq(1); break;
            case 0xF3: if (IsSb16) RaiseIrq(2); break;
            case 0x20: _output.Enqueue(0x80); break; // entrada ADC: silencio
            case 0x0F: _output.Enqueue(0); break;    // 16: registro del ASP
            case 0xF8: _output.Enqueue(0); break;
        }
    }

    #endregion

    #region DMA

    /// <summary>Órdenes de la 2.0/Pro: 8 bits sin signo por el DMA bajo; en la Pro, estéreo según el mezclador.</summary>
    void StartClassicDma(int length, bool autoInit, int samplesPerByte, bool reference = false)
    {
        _bits16 = false;
        _signed = false;
        _sb16Command = false;
        _stereo = samplesPerByte == 1 && ProStereo;
        _dmaChannel = _dma8;
        StartDma(length, autoInit, samplesPerByte, reference);
    }

    /// <summary>
    /// Órdenes Bxh (16 bits) y Cxh (8 bits) de la 16: bit 3 = grabación (no se emula), bit 2 = autoinicialización.
    /// Modo: bit 4 = con signo, bit 5 = estéreo. Longitud: muestras - 1 (en estéreo, las de los dos canales).
    /// </summary>
    void StartSb16Dma(byte command)
    {
        if ((command & 0x08) != 0) return; // grabación
        byte mode = _params[0];
        _bits16 = command < 0xC0;
        _signed = (mode & 0x10) != 0;
        _stereo = (mode & 0x20) != 0;
        _sb16Command = true;
        _dmaChannel = _bits16 ? _dma16 : _dma8;
        int length = (_params[1] | _params[2] << 8) + 1;
        StartDma(length, (command & 0x04) != 0, 1);
    }

    /// <summary>Tramas (una muestra por canal) por segundo: en la Pro la constante de tiempo cuenta los dos canales.</summary>
    double FrameRate => _stereo && !_sb16Command ? _rate / 2 : _rate;

    bool IsAdpcm => _samplesPerByte > 1;

    /// <summary>Tramas que faltan para acabar el bloque. El byte de referencia del ADPCM no ocupa tiempo.</summary>
    double RemainingFrames => IsAdpcm
        ? (_blockRemaining - (_adpcmReference ? 1 : 0)) * _samplesPerByte + _adpcm.Pending
        : _stereo ? _blockRemaining * 0.5 : _blockRemaining;

    void StartDma(int length, bool autoInit, int samplesPerByte, bool reference = false)
    {
        _sync();
        _blockEnd?.Cancel();
        _dmaActive = true;
        _paused = false;
        _autoInit = autoInit;
        _exitAutoInit = false;
        _blockLength = _blockRemaining = length;
        _samplesPerByte = samplesPerByte;
        _adpcmReference = reference;
        _adpcm.Start(samplesPerByte);
        _fraction = 0;
        ScheduleBlockEnd();
    }

    void ScheduleBlockEnd()
    {
        double ms = RemainingFrames * 1000.0 / FrameRate;
        _blockEnd = _scheduler.ScheduleAtMs(_scheduler.NowMs + ms, BlockFinished);
    }

    void BlockFinished()
    {
        _sync();
        // Las muestras que el redondeo haya dejado sin consumir se leen ahora (el contador del DMA debe cuadrar)
        if (IsAdpcm) while (ReadAdpcm(out _)) { } // se decodifican: el bloque siguiente parte de la última
        else while (_blockRemaining > 0 && ReadSample(out _)) _blockRemaining--;
        RaiseIrq(_bits16 ? 2 : 1);
        if (_autoInit && !_exitAutoInit)
        {
            _blockRemaining = _blockLength;
            ScheduleBlockEnd();
        }
        else
        {
            StopDma();
        }
    }

    void PauseDma()
    {
        if (!_dmaActive || _paused) return;
        _sync();
        _paused = true;
        _blockEnd?.Cancel();
    }

    void ContinueDma()
    {
        if (!_dmaActive || !_paused) return;
        _sync();
        _paused = false;
        ScheduleBlockEnd();
    }

    void StopDma()
    {
        _blockEnd?.Cancel();
        _blockEnd = null;
        _dmaActive = _paused = _exitAutoInit = false;
        _blockRemaining = 0;
        _levelL = _levelR = _previousL = _previousR = 0; // sin una muestra mantenida (evita un escalón de continua al acabar)
    }

    /// <summary>Lee una muestra (1 o 2 bytes) del DMA y la convierte a ±1. false si el canal no da datos.</summary>
    bool ReadSample(out float value)
    {
        value = 0;
        var buffer = _sample.AsSpan(0, _bits16 ? 2 : 1);
        if (_dma.Read(_dmaChannel, buffer) < buffer.Length) return false;
        if (_bits16)
        {
            int raw = _sample[0] | _sample[1] << 8;
            value = (_signed ? (short)raw : raw - 32768) / 32768f;
        }
        else
        {
            value = _signed ? (sbyte)_sample[0] / 128f : (_sample[0] - 128) / 128f;
        }
        return true;
    }

    /// <summary>
    /// Siguiente muestra ADPCM; lee del DMA (y descuenta del bloque) solo cuando se acaba el byte anterior. false si
    /// el bloque ha terminado o el canal no da datos.
    /// </summary>
    bool ReadAdpcm(out float value)
    {
        value = 0;
        while (_adpcm.Pending == 0)
        {
            if (_blockRemaining == 0 || _dma.Read(_dmaChannel, _sample.AsSpan(0, 1)) < 1) return false;
            _blockRemaining--;
            if (_adpcmReference) _adpcm.SetReference(_sample[0]);
            else _adpcm.Load(_sample[0]);
            _adpcmReference = false;
        }
        value = (_adpcm.Next() - 128) / 128f;
        return true;
    }

    float _previousL, _previousR, _filteredL, _filteredR; // muestra anterior (interpolación) y salida del paso bajo

    /// <summary>Salida mono: la media de los dos canales.</summary>
    public void Render(Span<float> buffer, double startMs)
    {
        if (_scratchL.Length < buffer.Length)
        {
            _scratchL = new float[buffer.Length];
            _scratchR = new float[buffer.Length];
        }
        var left = _scratchL.AsSpan(0, buffer.Length);
        var right = _scratchR.AsSpan(0, buffer.Length);
        left.Clear();
        right.Clear();
        RenderStereo(left, right, startMs);
        for (int i = 0; i < buffer.Length; i++) buffer[i] += (left[i] + right[i]) * 0.5f;
    }

    /// <summary>
    /// Remuestrea a 44,1 kHz interpolando linealmente entre muestras del DAC y pasa un paso bajo suave (como el
    /// filtro de salida de la tarjeta): sin él, las muestras de 8-22 kHz mantenidas sonarían ásperas y metálicas.
    /// </summary>
    public void RenderStereo(Span<float> left, Span<float> right, double startMs)
    {
        double frameRate = FrameRate;
        float lowPass = (float)(1 - Math.Exp(-2 * Math.PI * Math.Min(frameRate * 0.45, IsSb16 ? 20_000 : 12_000) / AudioMixer.SampleRate));
        if (Playing)
        {
            // Muestras del DAC que avanza cada muestra de salida; en estéreo se leen de dos en dos
            int perFrame = _stereo ? 2 : 1;
            double step = frameRate * perFrame / AudioMixer.SampleRate;
            for (int i = 0; i < left.Length; i++)
            {
                _fraction += step;
                while (_fraction >= perFrame && (_blockRemaining > 0 || _adpcm.Pending > 0))
                {
                    if (!(IsAdpcm ? ReadAdpcm(out float l) : ReadSample(out l))) break; // canal enmascarado: el DSP espera
                    float r = l;
                    if (!IsAdpcm) _blockRemaining--;
                    if (perFrame == 2 && _blockRemaining > 0 && ReadSample(out r)) _blockRemaining--;
                    _fraction -= perFrame;
                    _previousL = _levelL;
                    _previousR = _levelR;
                    _levelL = l;
                    _levelR = r;
                }
                if (_blockRemaining == 0 && _adpcm.Pending == 0) _fraction = 0;
                float t = (float)Math.Min(_fraction / perFrame, 1);
                Output(left, right, i, _previousL + (_levelL - _previousL) * t, _previousR + (_levelR - _previousR) * t, lowPass);
            }
        }
        else if (_levelL != 0 || _levelR != 0 || Math.Abs(_filteredL) > 1e-5f || Math.Abs(_filteredR) > 1e-5f)
        {
            _previousL = _levelL;
            _previousR = _levelR;
            for (int i = 0; i < left.Length; i++) Output(left, right, i, _levelL, _levelR, lowPass);
        }
    }

    void Output(Span<float> left, Span<float> right, int i, float l, float r, float lowPass)
    {
        bool on = _speakerOn || IsSb16; // en la 16 la orden del altavoz no corta la salida
        _filteredL += ((on ? l : 0) - _filteredL) * lowPass;
        _filteredR += ((on ? r : 0) - _filteredR) * lowPass;
        left[i] += _filteredL * Amplitude * _gainL;
        right[i] += _filteredR * Amplitude * _gainR;
    }

    #endregion

    #region Mezclador

    void ResetMixer()
    {
        Array.Clear(_mixer);
        // Todo al máximo (como DOSBox): si ningún programa lo ajusta, suena como una tarjeta sin mezclador
        for (int side = 0; side < 2; side++) _master[side] = _voice[side] = _fm[side] = 31;
        ApplyVolumes();
    }

    /// <summary>Volumen de 5 bits → ganancia: 2 dB por paso por debajo del máximo; 0 silencia.</summary>
    static float Gain(int level) => level == 0 ? 0 : (float)Math.Pow(10, (level - 31) * 2 / 20.0);

    void ApplyVolumes()
    {
        _sync();
        _gainL = Gain(_master[0]) * Gain(_voice[0]);
        _gainR = Gain(_master[1]) * Gain(_voice[1]);
        if (_opl != null && HasMixer)
        {
            _opl.GainLeft = Gain(_master[0]) * Gain(_fm[0]);
            _opl.GainRight = Gain(_master[1]) * Gain(_fm[1]);
        }
    }

    /// <summary>Registro del CT1345 (nibble izquierdo arriba, derecho abajo) desde los volúmenes de 5 bits.</summary>
    static byte Nibbles(int[] volume) => (byte)((volume[0] >> 1) << 4 | (volume[1] >> 1));

    static void SetFromNibbles(int[] volume, byte value)
    {
        volume[0] = (value >> 4) << 1 | 1;
        volume[1] = (value & 0x0F) << 1 | 1;
    }

    void WriteMixer(byte index, byte value)
    {
        _mixer[index] = value;
        switch (index)
        {
            case 0x00: ResetMixer(); return;
            case 0x04: SetFromNibbles(_voice, value); ApplyVolumes(); return;
            case 0x22: SetFromNibbles(_master, value); ApplyVolumes(); return;
            case 0x26: SetFromNibbles(_fm, value); ApplyVolumes(); return;
        }
        if (!IsSb16) return;
        switch (index)
        {
            case 0x30: _master[0] = value >> 3; break;
            case 0x31: _master[1] = value >> 3; break;
            case 0x32: _voice[0] = value >> 3; break;
            case 0x33: _voice[1] = value >> 3; break;
            case 0x34: _fm[0] = value >> 3; break;
            case 0x35: _fm[1] = value >> 3; break;
            default: return;
        }
        ApplyVolumes();
    }

    byte ReadMixer(byte index)
    {
        switch (index)
        {
            case 0x04: return Nibbles(_voice);
            case 0x22: return Nibbles(_master);
            case 0x26: return Nibbles(_fm);
            case 0x0A or 0x0C or 0x0E or 0x28 or 0x2E: return _mixer[index];
        }
        if (!IsSb16) return 0xFF;
        return index switch
        {
            0x30 => (byte)(_master[0] << 3), 0x31 => (byte)(_master[1] << 3),
            0x32 => (byte)(_voice[0] << 3), 0x33 => (byte)(_voice[1] << 3),
            0x34 => (byte)(_fm[0] << 3), 0x35 => (byte)(_fm[1] << 3),
            0x80 => _irq switch { 2 or 9 => 0x01, 5 => 0x02, 7 => 0x04, 10 => 0x08, _ => 0x00 }, // IRQ configurada
            0x81 => (byte)(1 << _dma8 | (_dma16 >= 4 ? 1 << _dma16 : 0)),                    // DMA configurados
            0x82 => (byte)_irqStatus,                                                         // IRQ pendientes
            >= 0x36 and <= 0x47 => _mixer[index],
            _ => 0xFF,
        };
    }

    #endregion
}
