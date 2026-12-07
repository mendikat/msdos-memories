using System.Runtime.CompilerServices;
using Emu.Core.Bus;

namespace Emu.Core.X86;

/// <summary>Excepción de la CPU (fallo): se entrega como interrupción tras restaurar EIP/ESP.</summary>
public sealed class CpuFault(byte vector, int errorCode = -1) : Exception($"Excepción #{vector}")
{
    public byte Vector { get; } = vector;

    /// <summary>Código de error a apilar en modo protegido, o -1 si la excepción no lleva.</summary>
    public int ErrorCode { get; } = errorCode;
}

/// <summary>
/// CPU x86: 8086/80186 (camino "legacy", con vuelta a 0 dentro del segmento y sin comprobaciones),
/// 80286 y 80386 (límites de segmento, modo protegido, V86 y paginación en el 386).
/// </summary>
public sealed partial class Cpu
{
    // Bits de EFLAGS
    public const uint CF = 0x0001, PF = 0x0004, AF = 0x0010, ZF = 0x0040, SF = 0x0080,
                      TF = 0x0100, IF = 0x0200, DF = 0x0400, OF = 0x0800,
                      IOPL = 0x3000, NT = 0x4000, RF = 0x10000, VM = 0x20000;

    const int RegAX = 0, RegCX = 1, RegDX = 2, RegBX = 3, RegSP = 4, RegBP = 5, RegSI = 6, RegDI = 7;
    const int RegES = 0, RegCS = 1, RegSS = 2, RegDS = 3, RegFS = 4, RegGS = 5;

    readonly uint[] _regs = new uint[8];
    uint _flags;
    uint _eip;
    int _cpl;

    // Decodificación de la instrucción actual
    uint _instrEip;
    uint _instrEsp;
    int _segOverride;
    byte _repPrefix;
    bool _lock;
    bool _opSize32, _addrSize32;
    bool _inhibitInterrupts;
    int _mod, _reg, _rm;
    bool _eaIsReg;
    int _eaSeg;
    uint _eaOff;
    readonly bool _legacy;
    readonly bool _is386;
    readonly bool _is486;

    /// <summary>Bits de EFLAGS que el programa puede cambiar: el 486 añade AC (bit 18), que es como se le distingue de un 386.</summary>
    uint EFlagsWritable => _is486 ? 0x00077FD5u : 0x00037FD5u;

    public Cpu(CpuModel model, MemoryBus memory, IoBus io)
    {
        Model = model;
        Memory = memory;
        Io = io;
        _legacy = model <= CpuModel.I80186;
        _is386 = model >= CpuModel.I80386;
        _is486 = model >= CpuModel.I80486;
        Reset();
    }

    public CpuModel Model { get; }
    public MemoryBus Memory { get; }
    public IoBus Io { get; }
    IInterruptSource? _interruptSource;
    InterruptLine? _interruptLine;

    public IInterruptSource? InterruptSource
    {
        get => _interruptSource;
        set
        {
            _interruptSource = value;
            _interruptLine = value?.Line;
        }
    }

    bool InterruptPending => _interruptLine != null ? _interruptLine.Pending : _interruptSource is { HasPendingInterrupt: true };

    /// <summary>
    /// Manejador de la trampa <c>FE 38 lo hi</c> (FE /7, indefinida): la usa el BIOS emulado.
    /// Solo se reconoce en modo real y V86.
    /// </summary>
    public Action<ushort>? CallbackHandler { get; set; }

    /// <summary>Se activa con un triple fallo: la placa debe reiniciar la CPU.</summary>
    public bool ShutdownPending { get; set; }

    public bool Halted { get; set; }
    public bool RepeatPending { get; private set; }
    public long InstructionCount { get; private set; }

    public bool InterruptsEnabled => (_flags & IF) != 0;
    public bool ProtectedMode => (Cr0 & 1) != 0;
    public bool Virtual8086 => (_flags & VM) != 0;
    public bool PagingEnabled => (Cr0 & 0x80000000) != 0;
    public int Cpl => _cpl;

    public void SetFlag(uint flag, bool value) => SetF(flag, value);

    public void Reset()
    {
        Array.Clear(_regs);
        Cr0 = Cr2 = Cr3 = 0;
        if (_is486) Cr0 = 0x10; // ET: coprocesador 387 integrado
        FpuReset();
        Array.Clear(Dr);
        _cpl = 0;
        _gdtBase = _idtBase = 0;
        _gdtLimit = 0xFFFF;
        _idtLimit = 0x3FF;
        _ldtr = _tr = 0;
        _ldtBase = _ldtLimit = _trBase = _trLimit = 0;
        _flags = 0;
        Flags = 0;
        FlushTlb();

        for (int i = 0; i < 6; i++) ResetSegment(i, 0);
        if (_legacy)
        {
            LoadSegment(RegCS, 0xFFFF);
            _eip = 0;
        }
        else
        {
            // 286/386: CS:IP = F000:FFF0 con base F0000 (la ROM está mapeada bajo el primer MB)
            ResetSegment(RegCS, 0xF000);
            _eip = 0xFFF0;
            if (_is386) _regs[RegDX] = _is486 ? 0x0402u : 0x0303u; // firma de un 486DX / 386DX
        }

        Halted = false;
        RepeatPending = false;
        ShutdownPending = false;
        _inhibitInterrupts = false;
        _exceptionDepth = 0;
        InstructionCount = 0;
    }

    #region Registros públicos

    public uint EAX { get => _regs[RegAX]; set => _regs[RegAX] = value; }
    public uint ECX { get => _regs[RegCX]; set => _regs[RegCX] = value; }
    public uint EDX { get => _regs[RegDX]; set => _regs[RegDX] = value; }
    public uint EBX { get => _regs[RegBX]; set => _regs[RegBX] = value; }
    public uint ESP { get => _regs[RegSP]; set => _regs[RegSP] = value; }
    public uint EBP { get => _regs[RegBP]; set => _regs[RegBP] = value; }
    public uint ESI { get => _regs[RegSI]; set => _regs[RegSI] = value; }
    public uint EDI { get => _regs[RegDI]; set => _regs[RegDI] = value; }

    public ushort AX { get => (ushort)_regs[RegAX]; set => SetReg16(RegAX, value); }
    public ushort CX { get => (ushort)_regs[RegCX]; set => SetReg16(RegCX, value); }
    public ushort DX { get => (ushort)_regs[RegDX]; set => SetReg16(RegDX, value); }
    public ushort BX { get => (ushort)_regs[RegBX]; set => SetReg16(RegBX, value); }
    public ushort SP { get => (ushort)_regs[RegSP]; set => SetReg16(RegSP, value); }
    public ushort BP { get => (ushort)_regs[RegBP]; set => SetReg16(RegBP, value); }
    public ushort SI { get => (ushort)_regs[RegSI]; set => SetReg16(RegSI, value); }
    public ushort DI { get => (ushort)_regs[RegDI]; set => SetReg16(RegDI, value); }

    public byte AL { get => (byte)GetReg(0, 8); set => SetReg(0, 8, value); }
    public byte CL { get => (byte)GetReg(1, 8); set => SetReg(1, 8, value); }
    public byte DL { get => (byte)GetReg(2, 8); set => SetReg(2, 8, value); }
    public byte BL { get => (byte)GetReg(3, 8); set => SetReg(3, 8, value); }
    public byte AH { get => (byte)GetReg(4, 8); set => SetReg(4, 8, value); }
    public byte CH { get => (byte)GetReg(5, 8); set => SetReg(5, 8, value); }
    public byte DH { get => (byte)GetReg(6, 8); set => SetReg(6, 8, value); }
    public byte BH { get => (byte)GetReg(7, 8); set => SetReg(7, 8, value); }

    /// <summary>Registros de segmento. La asignación carga el segmento como en modo real/V86 (base = selector × 16).</summary>
    public ushort ES { get => _seg[RegES]; set => LoadSegmentReal(RegES, value); }
    public ushort CS { get => _seg[RegCS]; set => LoadSegmentReal(RegCS, value); }
    public ushort SS { get => _seg[RegSS]; set => LoadSegmentReal(RegSS, value); }
    public ushort DS { get => _seg[RegDS]; set => LoadSegmentReal(RegDS, value); }
    public ushort FS { get => _seg[RegFS]; set => LoadSegmentReal(RegFS, value); }
    public ushort GS { get => _seg[RegGS]; set => LoadSegmentReal(RegGS, value); }

    public ushort IP { get => (ushort)_eip; set => _eip = value; }
    public uint EIP { get => _eip; set => _eip = value; }

    /// <summary>FLAGS (16 bits) con los bits fijos de cada modelo.</summary>
    public ushort Flags
    {
        get => (ushort)_flags;
        set => _flags = Model switch
        {
            <= CpuModel.I80186 => (uint)(value & 0x0FD5) | 0xF002,
            CpuModel.I80286 => ProtectedMode ? (uint)(value & 0x7FD5) | 2 : (uint)(value & 0x0FD5) | 2,
            _ => (_flags & 0xFFFF0000) | (uint)(value & 0x7FD5) | 2,
        };
    }

    /// <summary>EFLAGS completo (386). Solo se conservan los bits implementados.</summary>
    public uint EFlags
    {
        get => _flags;
        set
        {
            if (!_is386) { Flags = (ushort)value; return; }
            _flags = (value & EFlagsWritable) | 2;
            UpdateCpl();
        }
    }

    public bool GetFlag(uint flag) => (_flags & flag) != 0;

    int Iopl => (int)(_flags >> 12) & 3;

    #endregion

    #region Ejecución

    public void Step()
    {
        if (_inhibitInterrupts)
        {
            _inhibitInterrupts = false;
        }
        else if ((_flags & IF) != 0 && InterruptPending)
        {
            Halted = false;
            DeliverExternal(_interruptSource!.AcknowledgeInterrupt());
            return;
        }

        if (Halted) return;

        bool trap = (_flags & TF) != 0;
        if (_legacy)
        {
            ExecuteInstruction();
        }
        else
        {
            try
            {
                ExecuteInstruction();
            }
            catch (CpuFault fault)
            {
                RaiseFault(fault);
                InstructionCount++;
                return;
            }
        }
        InstructionCount++;
        if (trap)
        {
            if (_is386) Dr[6] |= 0x4000;
            DeliverException(1, -1);
        }
    }

    /// <summary>
    /// Ejecuta instrucciones (como <see cref="Step"/>) hasta que el reloj llegue a <paramref name="target"/> ticks
    /// (un tick por instrucción), o antes si la CPU queda detenida en HLT sin interrupciones que atender o hay un
    /// apagado pendiente. Es el bucle principal de la máquina: hacerlo aquí evita una llamada y un bloque
    /// try/catch por instrucción.
    /// </summary>
    public void Run(ref long clock, long target)
    {
        while (clock < target)
        {
            try
            {
                while (clock < target)
                {
                    if (_inhibitInterrupts)
                    {
                        _inhibitInterrupts = false;
                    }
                    else if ((_flags & IF) != 0 && InterruptPending)
                    {
                        Halted = false;
                        DeliverExternal(_interruptSource!.AcknowledgeInterrupt());
                        clock++;
                        continue;
                    }
                    if (Halted || ShutdownPending) return;

                    bool trap = (_flags & TF) != 0;
                    ExecuteInstruction();
                    InstructionCount++;
                    clock++;
                    if (trap)
                    {
                        if (_is386) Dr[6] |= 0x4000;
                        DeliverException(1, -1);
                    }
                }
            }
            catch (CpuFault fault) when (!_legacy)
            {
                RaiseFault(fault);
                InstructionCount++;
                clock++;
            }
        }
    }

    // Cadena con REP en curso: se reanuda sin volver a leer la instrucción (como la cola de prefetch real,
    // que no ve las modificaciones que la propia cadena haga sobre su código).
    byte _repOpcode;
    uint _repEndEip;

    void ExecuteInstruction()
    {
        if (RepeatPending && _eip == _instrEip)
        {
            RepeatPending = false;
            _instrEsp = _regs[RegSP];
            _eip = _repEndEip;
            StringInstruction(_repOpcode);
            return;
        }

        _instrEip = _eip;
        _instrEsp = _regs[RegSP];
        if (TraceRing != null) RecordTrace();
        _segOverride = -1;
        _repPrefix = 0;
        _lock = false;
        bool defaultBig = !_legacy && _segBig[RegCS];
        _opSize32 = defaultBig;
        _addrSize32 = defaultBig;
        RepeatPending = false;
        if (!_legacy) PrepareFastFetch();
        int prefixes = 0;

        while (true)
        {
            byte op = Fetch8();
            // Con más de 4 prefijos la instrucción podría pasar de 15 bytes: se vuelve a la búsqueda comprobada
            if (++prefixes > 4) _fastFetch = false;
            switch (op)
            {
                case 0x26: _segOverride = RegES; continue;
                case 0x2E: _segOverride = RegCS; continue;
                case 0x36: _segOverride = RegSS; continue;
                case 0x3E: _segOverride = RegDS; continue;
                case 0x64 when _is386: _segOverride = RegFS; continue;
                case 0x65 when _is386: _segOverride = RegGS; continue;
                case 0x66 when _is386: _opSize32 = !defaultBig; continue;
                case 0x67 when _is386: _addrSize32 = !defaultBig; continue;
                case 0xF0: _lock = true; continue;
                case 0xF1 when _legacy: continue; // alias de LOCK en el 8086/186
                case 0xF2:
                case 0xF3: _repPrefix = op; continue;
            }
            if (_lock && _is386) CheckLock(op);
            Execute(op);
            return;
        }
    }

    #endregion

    #region Registros internos

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    uint GetReg(int r, int size) => size switch
    {
        8 => r < 4 ? _regs[r] & 0xFF : (_regs[r - 4] >> 8) & 0xFF,
        16 => _regs[r] & 0xFFFF,
        _ => _regs[r],
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void SetReg(int r, int size, uint value)
    {
        switch (size)
        {
            case 8:
                if (r < 4) _regs[r] = (_regs[r] & 0xFFFFFF00) | (value & 0xFF);
                else _regs[r - 4] = (_regs[r - 4] & 0xFFFF00FF) | ((value & 0xFF) << 8);
                break;
            case 16:
                _regs[r] = (_regs[r] & 0xFFFF0000) | (value & 0xFFFF);
                break;
            default:
                _regs[r] = value;
                break;
        }
    }

    void SetReg16(int r, ushort value) => _regs[r] = (_regs[r] & 0xFFFF0000) | value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool GetF(uint flag) => (_flags & flag) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void SetF(uint flag, bool value)
    {
        if (value) _flags |= flag;
        else _flags &= ~flag;
    }

    int OpSize => _opSize32 ? 32 : 16;

    #endregion
}
