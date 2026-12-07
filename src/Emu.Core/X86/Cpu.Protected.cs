namespace Emu.Core.X86;

/// <summary>Modo protegido: descriptores, cambios de privilegio, interrupciones y excepciones.</summary>
public sealed partial class Cpu
{
    // Registros de sistema
    public uint Cr0, Cr2, Cr3;
    public uint[] Dr { get; } = new uint[8];
    uint _gdtBase, _idtBase;
    ushort _gdtLimit, _idtLimit;
    ushort _ldtr, _tr;
    uint _ldtBase, _ldtLimit, _trBase, _trLimit;
    byte _trType;
    int _exceptionDepth;

    public (uint Base, ushort Limit) Gdtr => (_gdtBase, _gdtLimit);
    public (uint Base, ushort Limit) Idtr => (_idtBase, _idtLimit);

    /// <summary>
    /// Recalcula el CPL tras cambiar CR0 o EFLAGS: 0 en modo real, 3 en V86. En modo protegido el CPL
    /// lo fija cada carga de CS (no se deduce del selector: justo tras activar PE aún es de modo real).
    /// </summary>
    void UpdateCpl()
    {
        if (!ProtectedMode) _cpl = 0;
        else if (Virtual8086) _cpl = 3;
        else if (_cpl == 3 && (_segAccess[RegCS] & 0x60) != 0x60) _cpl = (_segAccess[RegCS] >> 5) & 3;
    }

    #region Descriptores

    readonly struct Descriptor(uint low, uint high)
    {
        public readonly uint Low = low, High = high;
        public uint Base => (Low >> 16) | ((High & 0xFF) << 16) | (High & 0xFF000000);
        public uint Limit
        {
            get
            {
                uint raw = (Low & 0xFFFF) | (High & 0xF0000);
                return (High & 0x800000) != 0 ? (raw << 12) | 0xFFF : raw;
            }
        }
        public byte Access => (byte)(High >> 8);
        public bool Present => (Access & 0x80) != 0;
        public int Dpl => (Access >> 5) & 3;
        public bool IsSegment => (Access & 0x10) != 0;          // S = 1 (código o datos)
        public bool IsCode => (Access & 0x18) == 0x18;
        public bool IsData => (Access & 0x18) == 0x10;
        public bool Conforming => IsCode && (Access & 0x04) != 0;
        public bool Readable => IsData || (Access & 0x02) != 0;
        public bool Writable => IsData && (Access & 0x02) != 0;
        public int SystemType => Access & 0x0F;
        public bool Big => (High & 0x400000) != 0;
        // Puertas
        public ushort GateSelector => (ushort)(Low >> 16);
        public uint GateOffset(bool is386) => is386 ? (Low & 0xFFFF) | (High & 0xFFFF0000) : Low & 0xFFFF;
        public int GateParamCount => (int)(High & 0x1F);
    }

    static bool IsNullSelector(ushort selector) => (selector & 0xFFFC) == 0;

    uint DescriptorAddress(ushort selector, int errorVector)
    {
        uint index = (uint)(selector & 0xFFF8);
        bool local = (selector & 4) != 0;
        uint tableBase = local ? _ldtBase : _gdtBase;
        uint tableLimit = local ? _ldtLimit : _gdtLimit;
        if ((local && IsNullSelector(_ldtr)) || index + 7 > tableLimit)
            throw new CpuFault((byte)errorVector, selector & 0xFFFC);
        return tableBase + index;
    }

    Descriptor ReadDescriptor(ushort selector, int errorVector = 13)
    {
        uint addr = DescriptorAddress(selector, errorVector);
        return new Descriptor(ReadSystem(addr, 32), ReadSystem(addr + 4, 32));
    }

    void SetAccessedBit(ushort selector)
    {
        uint addr = DescriptorAddress(selector, 13) + 5;
        uint access = ReadSystem(addr, 8);
        if ((access & 1) == 0) WriteSystem(addr, 8, access | 1);
    }

    void LoadCache(int s, ushort selector, Descriptor d)
    {
        _seg[s] = selector;
        _segBase[s] = d.Base;
        _segLimit[s] = d.Limit;
        SetAccessRights(s, d.Access, d.Big);
        _segValid[s] = true;
    }

    void LoadNull(int s, ushort selector)
    {
        _seg[s] = selector;
        _segBase[s] = 0;
        _segLimit[s] = 0;
        _segValid[s] = false;
        _segReadable[s] = _segWritable[s] = false;
    }

    void LoadSegmentProtected(int s, ushort selector)
    {
        int rpl = selector & 3;
        if (s == RegSS)
        {
            if (IsNullSelector(selector)) throw new CpuFault(13, 0);
            var d = ReadDescriptor(selector);
            if (rpl != _cpl || !d.Writable || d.Dpl != _cpl) throw new CpuFault(13, selector & 0xFFFC);
            if (!d.Present) throw new CpuFault(12, selector & 0xFFFC);
            SetAccessedBit(selector);
            LoadCache(s, selector, d);
            _inhibitInterrupts = true;
            return;
        }

        if (IsNullSelector(selector))
        {
            LoadNull(s, selector);
            return;
        }

        var desc = ReadDescriptor(selector);
        if (!desc.IsSegment || !desc.Readable) throw new CpuFault(13, selector & 0xFFFC);
        if ((desc.IsData || !desc.Conforming) && (rpl > desc.Dpl || _cpl > desc.Dpl))
            throw new CpuFault(13, selector & 0xFFFC);
        if (!desc.Present) throw new CpuFault(11, selector & 0xFFFC);
        SetAccessedBit(selector);
        LoadCache(s, selector, desc);
    }

    /// <summary>Carga CS desde un descriptor ya validado, con el RPL igual al nuevo CPL.</summary>
    void LoadCodeSegment(ushort selector, Descriptor d, int newCpl)
    {
        selector = (ushort)((selector & 0xFFFC) | newCpl);
        SetAccessedBit(selector);
        LoadCache(RegCS, selector, d);
        _cpl = newCpl;
    }

    /// <summary>Tras volver a un privilegio menor, anula los segmentos de datos que ya no son accesibles.</summary>
    void NullInaccessibleSegments()
    {
        foreach (int s in (ReadOnlySpan<int>)[RegES, RegDS, RegFS, RegGS])
        {
            if (!_segValid[s]) continue;
            int dpl = (_segAccess[s] >> 5) & 3;
            bool conformingCode = (_segAccess[s] & 0x1C) == 0x1C;
            if (!conformingCode && dpl < _cpl) LoadNull(s, 0);
        }
    }

    #endregion

    #region Saltos y llamadas lejanas

    void FarJump(ushort selector, uint offset)
    {
        if (!ProtectedMode || Virtual8086 || _legacy)
        {
            LoadSegmentReal(RegCS, selector);
            _eip = _opSize32 || _legacy ? offset : offset & 0xFFFF;
            if (_legacy) _eip &= 0xFFFF;
            return;
        }

        if (IsNullSelector(selector)) throw new CpuFault(13, 0);
        var d = ReadDescriptor(selector);
        int rpl = selector & 3;

        if (d.IsCode)
        {
            CheckCodeTarget(selector, d, rpl, call: false);
            if (offset > d.Limit) throw new CpuFault(13, 0);
            LoadCodeSegment(selector, d, _cpl);
            _eip = offset;
            return;
        }

        switch (d.SystemType)
        {
            case 0x4:
            case 0xC: // puerta de llamada (sin cambio de privilegio en JMP)
            {
                if (d.Dpl < _cpl || d.Dpl < rpl) throw new CpuFault(13, selector & 0xFFFC);
                if (!d.Present) throw new CpuFault(11, selector & 0xFFFC);
                ushort target = d.GateSelector;
                if (IsNullSelector(target)) throw new CpuFault(13, 0);
                var cd = ReadDescriptor(target);
                if (!cd.IsCode || (cd.Conforming ? cd.Dpl > _cpl : cd.Dpl != _cpl)) throw new CpuFault(13, target & 0xFFFC);
                if (!cd.Present) throw new CpuFault(11, target & 0xFFFC);
                uint newOffset = d.GateOffset(d.SystemType == 0xC);
                if (newOffset > cd.Limit) throw new CpuFault(13, 0);
                LoadCodeSegment(target, cd, _cpl);
                _eip = newOffset;
                return;
            }
            case 0x1: case 0x9: case 0x5:
                TaskSwitch(selector, d, nested: false);
                return;
            default:
                throw new CpuFault(13, selector & 0xFFFC);
        }
    }

    void CheckCodeTarget(ushort selector, Descriptor d, int rpl, bool call)
    {
        if (d.Conforming)
        {
            if (d.Dpl > _cpl) throw new CpuFault(13, selector & 0xFFFC);
        }
        else if (rpl > _cpl || d.Dpl != _cpl)
        {
            throw new CpuFault(13, selector & 0xFFFC);
        }
        if (!d.Present) throw new CpuFault(11, selector & 0xFFFC);
    }

    void FarCall(ushort selector, uint offset)
    {
        int size = OpSize;
        if (!ProtectedMode || Virtual8086 || _legacy)
        {
            ushort oldCs = _seg[RegCS];
            uint oldEip = _eip;
            // Se comprueba la pila antes de cambiar CS para que un fallo deje el estado intacto
            Push(oldCs, size);
            Push(oldEip, size);
            LoadSegmentReal(RegCS, selector);
            _eip = _legacy || !_opSize32 ? offset & 0xFFFF : offset;
            return;
        }

        if (IsNullSelector(selector)) throw new CpuFault(13, 0);
        var d = ReadDescriptor(selector);
        int rpl = selector & 3;

        if (d.IsCode)
        {
            CheckCodeTarget(selector, d, rpl, call: true);
            if (offset > d.Limit) throw new CpuFault(13, 0);
            ushort oldCs = _seg[RegCS];
            uint oldEip = _eip;
            Push(oldCs, size);
            Push(oldEip, size);
            LoadCodeSegment(selector, d, _cpl);
            _eip = offset;
            return;
        }

        switch (d.SystemType)
        {
            case 0x4:
            case 0xC:
                CallGate(selector, d, rpl);
                return;
            case 0x1: case 0x9: case 0x5:
                TaskSwitch(selector, d, nested: true);
                return;
            default:
                throw new CpuFault(13, selector & 0xFFFC);
        }
    }

    void CallGate(ushort gateSelector, Descriptor gate, int rpl)
    {
        if (gate.Dpl < _cpl || gate.Dpl < rpl) throw new CpuFault(13, gateSelector & 0xFFFC);
        if (!gate.Present) throw new CpuFault(11, gateSelector & 0xFFFC);

        bool gate32 = gate.SystemType == 0xC;
        int size = gate32 ? 32 : 16;
        ushort target = gate.GateSelector;
        if (IsNullSelector(target)) throw new CpuFault(13, 0);
        var cd = ReadDescriptor(target);
        if (!cd.IsCode || cd.Dpl > _cpl) throw new CpuFault(13, target & 0xFFFC);
        if (!cd.Present) throw new CpuFault(11, target & 0xFFFC);
        uint newEip = gate.GateOffset(gate32);
        if (newEip > cd.Limit) throw new CpuFault(13, 0);

        ushort oldCs = _seg[RegCS];
        uint oldEip = _eip;

        if (!cd.Conforming && cd.Dpl < _cpl)
        {
            // Más privilegio: pila interior desde la TSS y copia de parámetros
            int newCpl = cd.Dpl;
            var (newSs, newEsp) = StackFromTss(newCpl);
            var ssDesc = ValidateInnerStack(newSs, newCpl);

            ushort oldSs = _seg[RegSS];
            uint oldEsp = _regs[RegSP];
            int count = gate.GateParamCount;
            var parameters = new uint[count];
            for (int i = 0; i < count; i++) parameters[i] = PeekStack((uint)(i * (size >> 3)), size);

            LoadCache(RegSS, (ushort)((newSs & 0xFFFC) | newCpl), ssDesc);
            _cpl = newCpl;
            _regs[RegSP] = ssDesc.Big ? newEsp : (_regs[RegSP] & 0xFFFF0000) | (newEsp & 0xFFFF);
            Push(oldSs, size);
            Push(oldEsp, size);
            for (int i = count - 1; i >= 0; i--) Push(parameters[i], size);
            Push(oldCs, size);
            Push(oldEip, size);
            LoadCodeSegment(target, cd, newCpl);
        }
        else
        {
            Push(oldCs, size);
            Push(oldEip, size);
            LoadCodeSegment(target, cd, _cpl);
        }
        _eip = newEip;
    }

    (ushort Ss, uint Esp) StackFromTss(int level)
    {
        if (IsNullSelector(_tr)) throw new CpuFault(10, 0);
        if ((_trType & 0x8) != 0)
        {
            uint off = (uint)(4 + level * 8);
            if (off + 5 > _trLimit) throw new CpuFault(10, _tr & 0xFFFC);
            return ((ushort)ReadSystem(_trBase + off + 4, 16), ReadSystem(_trBase + off, 32));
        }
        uint off16 = (uint)(2 + level * 4);
        if (off16 + 3 > _trLimit) throw new CpuFault(10, _tr & 0xFFFC);
        return ((ushort)ReadSystem(_trBase + off16 + 2, 16), ReadSystem(_trBase + off16, 16));
    }

    Descriptor ValidateInnerStack(ushort ss, int level)
    {
        if (IsNullSelector(ss)) throw new CpuFault(10, 0);
        var d = ReadDescriptor(ss, errorVector: 10);
        if ((ss & 3) != level || d.Dpl != level || !d.Writable) throw new CpuFault(10, ss & 0xFFFC);
        if (!d.Present) throw new CpuFault(12, ss & 0xFFFC);
        return d;
    }

    void FarReturn(ushort extra)
    {
        int size = OpSize;
        if (!ProtectedMode || Virtual8086 || _legacy)
        {
            uint eip = PeekStack(0, size);
            if (!_legacy && size == 16) eip &= 0xFFFF;
            if (!_legacy && eip > _segLimit[RegCS]) throw new CpuFault(13, 0);
            Pop(size);
            ushort cs = (ushort)Pop(size);
            LoadSegmentReal(RegCS, cs);
            _eip = _legacy || !_opSize32 ? eip & 0xFFFF : eip;
            SetStackPointer(StackPointer + extra);
            return;
        }

        uint newEip = PeekStack(0, size);
        ushort selector = (ushort)PeekStack((uint)(size >> 3), size);
        int rpl = selector & 3;
        if (IsNullSelector(selector)) throw new CpuFault(13, 0);
        var d = ReadDescriptor(selector);
        if (rpl < _cpl || !d.IsCode || (d.Conforming ? d.Dpl > rpl : d.Dpl != rpl)) throw new CpuFault(13, selector & 0xFFFC);
        if (!d.Present) throw new CpuFault(11, selector & 0xFFFC);

        if (rpl == _cpl)
        {
            if (newEip > d.Limit) throw new CpuFault(13, 0);
            Pop(size);
            Pop(size);
            LoadCodeSegment(selector, d, _cpl);
            _eip = newEip;
            SetStackPointer(StackPointer + extra);
            return;
        }

        // Vuelta a un privilegio menor: también se recuperan SS:ESP
        uint skip = (uint)(2 * (size >> 3)) + extra;
        uint newEsp = PeekStack(skip, size);
        ushort newSs = (ushort)PeekStack(skip + (uint)(size >> 3), size);
        if (IsNullSelector(newSs)) throw new CpuFault(13, 0);
        var ssDesc = ReadDescriptor(newSs);
        if ((newSs & 3) != rpl || ssDesc.Dpl != rpl || !ssDesc.Writable) throw new CpuFault(13, newSs & 0xFFFC);
        if (!ssDesc.Present) throw new CpuFault(12, newSs & 0xFFFC);
        if (newEip > d.Limit) throw new CpuFault(13, 0);

        LoadCodeSegment(selector, d, rpl);
        _eip = newEip;
        LoadCache(RegSS, newSs, ssDesc);
        _regs[RegSP] = ssDesc.Big ? newEsp + extra : (_regs[RegSP] & 0xFFFF0000) | ((newEsp + extra) & 0xFFFF);
        NullInaccessibleSegments();
    }

    #endregion

    #region IRET

    void InterruptReturn()
    {
        int size = OpSize;

        if (!ProtectedMode || _legacy || Virtual8086)
        {
            if (Virtual8086 && Iopl < 3) { RaiseFault(13, 0); return; }
            uint eip = PeekStack(0, size);
            if (!_legacy && size == 16) eip &= 0xFFFF;
            if (!_legacy && eip > _segLimit[RegCS]) throw new CpuFault(13, 0);
            Pop(size);
            ushort cs = (ushort)Pop(size);
            uint flags = Pop(size);
            LoadSegmentReal(RegCS, cs);
            _eip = _legacy ? eip & 0xFFFF : eip;
            SetFlagsFromPop(flags, size, iret: true);
            return;
        }

        if ((_flags & NT) != 0)
        {
            TaskReturn();
            return;
        }

        uint newEip = PeekStack(0, size);
        ushort selector = (ushort)PeekStack((uint)(size >> 3), size);
        uint newFlags = PeekStack((uint)(2 * (size >> 3)), size);

        if (size == 32 && (newFlags & VM) != 0 && _cpl == 0)
        {
            ReturnToVirtual8086();
            return;
        }

        int rpl = selector & 3;
        if (IsNullSelector(selector)) throw new CpuFault(13, 0);
        var d = ReadDescriptor(selector);
        if (rpl < _cpl || !d.IsCode || (d.Conforming ? d.Dpl > rpl : d.Dpl != rpl)) throw new CpuFault(13, selector & 0xFFFC);
        if (!d.Present) throw new CpuFault(11, selector & 0xFFFC);
        if (newEip > d.Limit) throw new CpuFault(13, 0);

        int oldCpl = _cpl;
        if (rpl == _cpl)
        {
            Pop(size); Pop(size); Pop(size);
            LoadCodeSegment(selector, d, _cpl);
            _eip = newEip;
            SetFlagsProtected(newFlags, size, oldCpl, iret: true);
            return;
        }

        uint frame = (uint)(3 * (size >> 3));
        uint newEsp = PeekStack(frame, size);
        ushort newSs = (ushort)PeekStack(frame + (uint)(size >> 3), size);
        if (IsNullSelector(newSs)) throw new CpuFault(13, 0);
        var ssDesc = ReadDescriptor(newSs);
        if ((newSs & 3) != rpl || ssDesc.Dpl != rpl || !ssDesc.Writable) throw new CpuFault(13, newSs & 0xFFFC);
        if (!ssDesc.Present) throw new CpuFault(12, newSs & 0xFFFC);

        LoadCodeSegment(selector, d, rpl);
        _eip = newEip;
        SetFlagsProtected(newFlags, size, oldCpl, iret: true);
        LoadCache(RegSS, newSs, ssDesc);
        _regs[RegSP] = ssDesc.Big ? newEsp : (_regs[RegSP] & 0xFFFF0000) | (newEsp & 0xFFFF);
        NullInaccessibleSegments();
    }

    void ReturnToVirtual8086()
    {
        uint eip = Pop(32);
        ushort cs = (ushort)Pop(32);
        uint flags = Pop(32);
        uint esp = Pop(32);
        ushort ss = (ushort)Pop(32);
        ushort es = (ushort)Pop(32);
        ushort ds = (ushort)Pop(32);
        ushort fs = (ushort)Pop(32);
        ushort gs = (ushort)Pop(32);

        _flags = (flags & EFlagsWritable) | 2;
        _cpl = 3;
        LoadSegmentReal(RegCS, cs);
        LoadSegmentReal(RegSS, ss);
        LoadSegmentReal(RegES, es);
        LoadSegmentReal(RegDS, ds);
        LoadSegmentReal(RegFS, fs);
        LoadSegmentReal(RegGS, gs);
        _regs[RegSP] = esp;
        _eip = eip & 0xFFFF;
        _inhibitInterrupts = false;
    }

    /// <summary>
    /// Aplica los flags desapilados por POPF/IRET: IOPL solo cambia con CPL 0, IF solo si CPL ≤ IOPL,
    /// VM nunca (salvo la vuelta a V86 de IRET) y RF solo con IRET.
    /// </summary>
    void SetFlagsProtected(uint value, int size, int cpl, bool iret)
    {
        uint changeable = 0x00004DD5; // CF PF AF ZF SF TF DF OF NT
        if (_is386 && iret) changeable |= RF;
        if (cpl == 0) changeable |= IOPL;
        if (cpl <= Iopl) changeable |= IF;
        if (size == 16) changeable &= 0xFFFF;
        _flags = (_flags & ~changeable) | (value & changeable) | 2;
    }

    void SetFlagsFromPop(uint value, int size, bool iret)
    {
        if (_legacy || Model == CpuModel.I80286 && !ProtectedMode)
        {
            Flags = (ushort)value;
            return;
        }
        SetFlagsProtected(value, size, _cpl, iret);
    }

    #endregion

    #region Tareas

    enum TaskSource { Jump, Call, Interrupt, Iret }

    /// <summary>JMP/CALL lejano a una TSS o a una puerta de tarea.</summary>
    void TaskSwitch(ushort selector, Descriptor d, bool nested) =>
        TaskSwitch(selector, d, nested ? TaskSource.Call : TaskSource.Jump, -1);

    /// <summary>IRET con NT: vuelve a la tarea del enlace de la TSS actual.</summary>
    void TaskReturn()
    {
        ushort link = (ushort)ReadSystem(_trBase, 16);
        if ((link & 4) != 0 || IsNullSelector(link)) throw new CpuFault(10, link & 0xFFFC);
        TaskSwitch(link, ReadDescriptor(link, 10), TaskSource.Iret, -1);
    }

    /// <summary>
    /// Conmutación de tareas por hardware del 386 (JMP/CALL a TSS o puerta de tarea, interrupción o excepción por
    /// puerta de tarea en la IDT, IRET con NT). Guarda el estado en la TSS actual, carga el de la nueva (CR3, LDT,
    /// registros y segmentos) y, si la excepción lleva código de error, lo apila en la pila de la nueva tarea.
    /// Los DOS extenders la usan, por ejemplo, para atender fallos de página en una tarea aparte.
    /// </summary>
    void TaskSwitch(ushort selector, Descriptor d, TaskSource source, int errorCode)
    {
        // Puerta de tarea: lleva al descriptor de la TSS (en la GDT)
        if (!d.IsSegment && d.SystemType == 0x5)
        {
            if (source is TaskSource.Jump or TaskSource.Call && (d.Dpl < _cpl || d.Dpl < (selector & 3)))
                throw new CpuFault(13, selector & 0xFFFC);
            if (!d.Present) throw new CpuFault(11, selector & 0xFFFC);
            selector = d.GateSelector;
            if ((selector & 4) != 0 || IsNullSelector(selector)) throw new CpuFault(10, selector & 0xFFFC);
            d = ReadDescriptor(selector, 10);
        }
        else if (source is TaskSource.Jump or TaskSource.Call && (d.Dpl < _cpl || d.Dpl < (selector & 3)))
        {
            throw new CpuFault(13, selector & 0xFFFC);
        }

        int type = d.SystemType;
        bool wantBusy = source == TaskSource.Iret;
        if (d.IsSegment || (type & ~0x8) is not (0x1 or 0x3) || ((type & 0x2) != 0) != wantBusy)
            throw new CpuFault((byte)(source == TaskSource.Iret ? 10 : 13), selector & 0xFFFC);
        if (!d.Present) throw new CpuFault(11, selector & 0xFFFC);
        bool new32 = (type & 0x8) != 0;
        if (d.Limit < (new32 ? 0x67u : 0x2Bu)) throw new CpuFault(10, selector & 0xFFFC);

        // Estado de la nueva tarea (se lee antes de tocar nada)
        uint nb = d.Base;
        uint newCr3 = 0, newEip, newFlags, newLdt;
        var newRegs = new uint[8];
        var newSegs = new ushort[6]; // ES CS SS DS FS GS, como los índices Reg*
        if (new32)
        {
            newCr3 = ReadSystem(nb + 0x1C, 32);
            newEip = ReadSystem(nb + 0x20, 32);
            newFlags = ReadSystem(nb + 0x24, 32);
            for (int i = 0; i < 8; i++) newRegs[i] = ReadSystem(nb + 0x28 + (uint)i * 4, 32);
            for (int i = 0; i < 6; i++) newSegs[i] = (ushort)ReadSystem(nb + 0x48 + (uint)i * 4, 16);
            newLdt = ReadSystem(nb + 0x60, 16);
        }
        else
        {
            newEip = ReadSystem(nb + 0x0E, 16);
            newFlags = ReadSystem(nb + 0x10, 16);
            for (int i = 0; i < 8; i++) newRegs[i] = (_regs[i] & 0xFFFF0000) | ReadSystem(nb + 0x12 + (uint)i * 2, 16);
            for (int i = 0; i < 4; i++) newSegs[i] = (ushort)ReadSystem(nb + 0x22 + (uint)i * 2, 16);
            newLdt = ReadSystem(nb + 0x2A, 16);
        }

        // Guarda la tarea actual en su TSS
        uint ob = _trBase;
        uint oldFlags = _flags;
        if (source == TaskSource.Iret) oldFlags &= ~NT;
        if ((_trType & 0x8) != 0)
        {
            WriteSystem(ob + 0x20, 32, _eip);
            WriteSystem(ob + 0x24, 32, oldFlags);
            for (int i = 0; i < 8; i++) WriteSystem(ob + 0x28 + (uint)i * 4, 32, _regs[i]);
            for (int i = 0; i < 6; i++) WriteSystem(ob + 0x48 + (uint)i * 4, 16, _seg[i]);
        }
        else
        {
            WriteSystem(ob + 0x0E, 16, _eip & 0xFFFF);
            WriteSystem(ob + 0x10, 16, oldFlags & 0xFFFF);
            for (int i = 0; i < 8; i++) WriteSystem(ob + 0x12 + (uint)i * 2, 16, _regs[i] & 0xFFFF);
            for (int i = 0; i < 4; i++) WriteSystem(ob + 0x22 + (uint)i * 2, 16, _seg[i]);
        }

        // Bit de ocupada: JMP e IRET liberan la tarea que se deja; la nueva queda ocupada
        if (source is TaskSource.Jump or TaskSource.Iret && !IsNullSelector(_tr))
        {
            uint oldAccess = DescriptorAddress(_tr, 10) + 5;
            WriteSystem(oldAccess, 8, ReadSystem(oldAccess, 8) & ~0x02u);
        }
        if (source != TaskSource.Iret)
        {
            uint newAccess = DescriptorAddress(selector, 10) + 5;
            WriteSystem(newAccess, 8, ReadSystem(newAccess, 8) | 0x02);
        }
        // CALL e interrupciones anidan: enlace a la tarea anterior y NT para volver con IRET
        if (source is TaskSource.Call or TaskSource.Interrupt)
        {
            WriteSystem(nb, 16, _tr);
            newFlags |= NT;
        }

        _tr = selector;
        _trBase = nb;
        _trLimit = d.Limit;
        _trType = (byte)(type | 0x2);
        Cr0 |= 0x8; // TS

        // A partir de aquí, los fallos ocurren ya en la nueva tarea
        if (new32 && PagingEnabled)
        {
            Cr3 = newCr3;
            FlushTlb();
        }
        _eip = new32 ? newEip : newEip & 0xFFFF;
        _flags = new32 ? (newFlags & EFlagsWritable) | 2 : (newFlags & 0xFFFF & EFlagsWritable) | 2;
        Array.Copy(newRegs, _regs, 8);
        RepeatPending = false;

        try { LoadLdt((ushort)newLdt); }
        catch (CpuFault) { throw new CpuFault(10, (int)(newLdt & 0xFFFC)); }

        if (Virtual8086)
        {
            _cpl = 3;
            foreach (int s in (ReadOnlySpan<int>)[RegCS, RegSS, RegES, RegDS, RegFS, RegGS]) LoadSegmentReal(s, newSegs[s]);
        }
        else
        {
            ushort cs = newSegs[RegCS];
            int cpl = cs & 3;
            if (IsNullSelector(cs)) throw new CpuFault(10, 0);
            var cd = ReadDescriptor(cs, 10);
            if (!cd.IsCode || (cd.Conforming ? cd.Dpl > cpl : cd.Dpl != cpl)) throw new CpuFault(10, cs & 0xFFFC);
            if (!cd.Present) throw new CpuFault(11, cs & 0xFFFC);
            LoadCodeSegment(cs, cd, cpl);

            ushort ss = newSegs[RegSS];
            if (IsNullSelector(ss)) throw new CpuFault(10, 0);
            var sd = ReadDescriptor(ss, 10);
            if (!sd.Writable || sd.Dpl != cpl || (ss & 3) != cpl) throw new CpuFault(10, ss & 0xFFFC);
            if (!sd.Present) throw new CpuFault(12, ss & 0xFFFC);
            SetAccessedBit(ss);
            LoadCache(RegSS, ss, sd);

            foreach (int s in (ReadOnlySpan<int>)[RegES, RegDS, RegFS, RegGS])
            {
                ushort sel = newSegs[s];
                if (IsNullSelector(sel))
                {
                    LoadNull(s, sel);
                    continue;
                }
                var sdesc = ReadDescriptor(sel, 10);
                if (!sdesc.IsSegment || !sdesc.Readable) throw new CpuFault(10, sel & 0xFFFC);
                if ((sdesc.IsData || !sdesc.Conforming) && (cpl > sdesc.Dpl || (sel & 3) > sdesc.Dpl)) throw new CpuFault(10, sel & 0xFFFC);
                if (!sdesc.Present) throw new CpuFault(11, sel & 0xFFFC);
                SetAccessedBit(sel);
                LoadCache(s, sel, sdesc);
            }
        }

        if (source == TaskSource.Interrupt && errorCode >= 0) Push((uint)errorCode, new32 ? 32 : 16);
    }

    void LoadTaskRegister(ushort selector)
    {
        if (IsNullSelector(selector) || (selector & 4) != 0) throw new CpuFault(13, selector & 0xFFFC);
        var d = ReadDescriptor(selector);
        if (d.IsSegment || (d.SystemType != 0x1 && d.SystemType != 0x9)) throw new CpuFault(13, selector & 0xFFFC);
        if (!d.Present) throw new CpuFault(11, selector & 0xFFFC);
        uint addr = DescriptorAddress(selector, 13) + 5;
        WriteSystem(addr, 8, ReadSystem(addr, 8) | 0x02); // ocupada
        _tr = selector;
        _trBase = d.Base;
        _trLimit = d.Limit;
        _trType = (byte)(d.SystemType | 0x2);
    }

    void LoadLdt(ushort selector)
    {
        if (IsNullSelector(selector))
        {
            _ldtr = selector;
            _ldtBase = _ldtLimit = 0;
            return;
        }
        if ((selector & 4) != 0) throw new CpuFault(13, selector & 0xFFFC);
        var d = ReadDescriptor(selector);
        if (d.IsSegment || d.SystemType != 0x2) throw new CpuFault(13, selector & 0xFFFC);
        if (!d.Present) throw new CpuFault(11, selector & 0xFFFC);
        _ldtr = selector;
        _ldtBase = d.Base;
        _ldtLimit = d.Limit;
    }

    #endregion

    #region Permisos de E/S

    /// <summary>En modo protegido con CPL &gt; IOPL, o en V86, consulta el mapa de bits de E/S de la TSS de 32 bits.</summary>
    void CheckIoPermission(ushort port, int size)
    {
        if (_legacy || !ProtectedMode) return;
        if (!Virtual8086 && _cpl <= Iopl) return;
        if (IsNullSelector(_tr) || (_trType & 0x8) == 0 || _trLimit < 0x67) throw new CpuFault(13, 0);
        uint mapBase = ReadSystem(_trBase + 0x66, 16);
        uint byteOffset = mapBase + (uint)(port >> 3);
        if (byteOffset + 1 > _trLimit) throw new CpuFault(13, 0);
        uint bits = ReadSystem(_trBase + byteOffset, 16);
        uint mask = ((1u << (size >> 3)) - 1) << (port & 7);
        if ((bits & mask) != 0) throw new CpuFault(13, 0);
    }

    #endregion

    #region Interrupciones y excepciones

    /// <summary>
    /// INT n / INT3 / INTO, o una interrupción pedida por el BIOS emulado. Se ejecuta dentro de una
    /// instrucción, así que un fallo durante la entrega se trata como fallo de esa instrucción.
    /// </summary>
    public void Interrupt(byte vector)
    {
        if (_legacy) DeliverReal(vector);
        else Deliver(vector, -1, software: true);
    }

    /// <summary>
    /// INT n, INT3 e INTO ejecutados por el programa. Igual que <see cref="Interrupt"/>, pero la puerta con DPL &lt; CPL
    /// se resuelve con un #GP sin excepción de .NET: es el caso normal en V86 bajo EMM386, que deja las puertas con
    /// DPL 0 para recibir cada INT del programa (cientos de miles por segundo, y lanzar cada uno costaba más que
    /// el resto de la emulación junta).
    /// </summary>
    void SoftwareInterrupt(byte vector)
    {
        if (_legacy)
        {
            DeliverReal(vector);
            return;
        }
        if (ProtectedMode)
        {
            // Las mismas comprobaciones de la puerta, y en el mismo orden, que DeliverProtected
            int idtError = vector * 8 + 2;
            if (vector * 8 + 7 > _idtLimit)
            {
                RaiseFault(13, idtError);
                return;
            }
            var gate = new Descriptor(ReadSystem(_idtBase + (uint)vector * 8, 32), ReadSystem(_idtBase + (uint)vector * 8 + 4, 32));
            if (gate.IsSegment || gate.SystemType is not (0x5 or 0x6 or 0x7 or 0xE or 0xF) || gate.Dpl < _cpl)
            {
                RaiseFault(13, idtError);
                return;
            }
            if (!gate.Present)
            {
                RaiseFault(11, idtError);
                return;
            }
        }
        Deliver(vector, -1, software: true);
    }

    void DeliverExternal(byte vector)
    {
        if (_legacy)
        {
            DeliverReal(vector);
            return;
        }
        _instrEip = _eip;
        _instrEsp = _regs[RegSP];
        try
        {
            Deliver(vector, -1, software: false);
        }
        catch (CpuFault fault)
        {
            RaiseFault(fault);
        }
    }

    /// <summary>Entrega un fallo producido durante una instrucción: restaura EIP/ESP y lanza la excepción.</summary>
    /// <summary>Fallos entregados desde el arranque, por vector (diagnóstico de rendimiento).</summary>
    public long[] FaultCounts { get; } = new long[32];

    static readonly bool TraceInvalidOpcode = Environment.GetEnvironmentVariable("EMU_TRACE_UD") == "1";
    static readonly bool TraceGp = Environment.GetEnvironmentVariable("EMU_TRACE_GP") == "1";

    void RaiseFault(CpuFault fault) => RaiseFault(fault.Vector, fault.ErrorCode);

    /// <summary>
    /// Entrega un fallo sin pasar por una excepción de .NET. Lo usan las comprobaciones que se hacen antes
    /// de que la instrucción tenga efectos (IOPL en V86): EMM386 provoca cientos de miles por segundo y
    /// lanzar/capturar cada uno costaría varios microsegundos. El llamador debe abandonar la instrucción.
    /// </summary>
    void RaiseFault(byte vector, int errorCode)
    {
        if (vector < 32) FaultCounts[vector]++;
        if (TraceGp && vector == 13 && (FaultCounts[13] < 40 || FaultCounts[13] % 50000 == 0))
        {
            var bytes = new System.Text.StringBuilder();
            for (int i = 0; i < 8; i++)
                try { bytes.Append($"{Memory.Read8(_segBase[RegCS] + _instrEip + (uint)i):X2} "); } catch (CpuFault) { }
            Console.Error.WriteLine($"[#GP {errorCode:X}] {(Virtual8086 ? "V86" : "PM")} {_seg[RegCS]:X4}:{_instrEip:X8}  {bytes}");
        }
        if (TraceRing != null && vector == 6 && FaultCounts[6] == TraceRingAt)
        {
            Console.Error.WriteLine($"[ring] #UD número {TraceRingAt}");
            DumpTrace();
        }
        if (TraceInvalidOpcode && vector == 6)
        {
            var bytes = new System.Text.StringBuilder();
            for (int i = 0; i < 8; i++)
                try { bytes.Append($"{Memory.Read8(_segBase[RegCS] + _instrEip + (uint)i):X2} "); } catch (CpuFault) { }
            Console.Error.WriteLine($"[#UD] {_seg[RegCS]:X4}:{_instrEip:X8}  {bytes}");
        }
        _eip = _instrEip;
        _regs[RegSP] = _instrEsp;
        RepeatPending = false;
        DeliverException(vector, ProtectedMode ? errorCode : -1);
    }

    /// <summary>Entrega una excepción. Un fallo durante la entrega produce #DF; uno durante #DF, triple fallo.</summary>
    void DeliverException(byte vector, int errorCode)
    {
        if (_legacy)
        {
            DeliverReal(vector);
            return;
        }
        _exceptionDepth++;
        try
        {
            Deliver(vector, errorCode, software: false);
        }
        catch (CpuFault)
        {
            if (vector == 8 || _exceptionDepth > 1) Shutdown();
            else DeliverException(8, ProtectedMode ? 0 : -1);
        }
        finally
        {
            _exceptionDepth--;
        }
    }

    void Shutdown()
    {
        if (TraceRing != null)
        {
            Console.Error.WriteLine("[ring] triple fallo / apagado");
            DumpTrace();
        }
        ShutdownPending = true;
        Halted = true;
    }

    #region Depuración: últimas instrucciones ejecutadas

    // EMU_TRACE_RING=N guarda las N últimas instrucciones y las vuelca en el #UD número EMU_TRACE_RING_AT
    // (2 por defecto) y en cada triple fallo. Sin la variable no cuesta más que una comparación con null.
    struct TraceEntry
    {
        public uint Eip, CsBase, Eax, Ebx, Ecx, Edx, Esp, Cr0, Flags;
        public ushort Cs, Ss, Ds;
        public byte Cpl;
        public bool Used;
    }

    static readonly int TraceRingSize = int.TryParse(Environment.GetEnvironmentVariable("EMU_TRACE_RING"), out int n) && n > 0 ? n : 0;
    static readonly long TraceRingAt = long.TryParse(Environment.GetEnvironmentVariable("EMU_TRACE_RING_AT"), out long at) ? at : 2;
    readonly TraceEntry[]? TraceRing = TraceRingSize > 0 ? new TraceEntry[TraceRingSize] : null;
    int _traceIndex;

    void RecordTrace()
    {
        ref var e = ref TraceRing![_traceIndex];
        e.Eip = _instrEip; e.CsBase = _segBase[RegCS]; e.Cs = _seg[RegCS]; e.Ss = _seg[RegSS]; e.Ds = _seg[RegDS];
        e.Eax = _regs[0]; e.Ecx = _regs[1]; e.Edx = _regs[2]; e.Ebx = _regs[3]; e.Esp = _regs[RegSP];
        e.Cr0 = Cr0; e.Flags = _flags; e.Cpl = (byte)_cpl; e.Used = true;
        if (++_traceIndex == TraceRing.Length) _traceIndex = 0;
    }

    /// <summary>Vuelca a la salida de error las últimas instrucciones (con EMU_TRACE_RING).</summary>
    public void DumpTrace()
    {
        if (TraceRing is null) return;
        for (int i = 0; i < TraceRing.Length; i++)
        {
            var e = TraceRing[(_traceIndex + i) % TraceRing.Length];
            if (!e.Used) continue;
            var bytes = new System.Text.StringBuilder();
            for (uint b = 0; b < 6; b++) bytes.Append(PeekLinear(e.CsBase + e.Eip + b).ToString("X2")).Append(' ');
            string mode = (e.Flags & VM) != 0 ? "V86" : (e.Cr0 & 1) != 0 ? $"PM{e.Cpl}" : "RM ";
            Console.Error.WriteLine($"[ring] {mode} {e.Cs:X4}:{e.Eip:X8} {bytes} EAX={e.Eax:X8} EBX={e.Ebx:X8} ECX={e.Ecx:X8} EDX={e.Edx:X8} " +
                                    $"ESP={e.Esp:X8} SS={e.Ss:X4} DS={e.Ds:X4} CR0={e.Cr0:X8} FL={e.Flags:X5}");
        }
    }

    #endregion

    void Deliver(byte vector, int errorCode, bool software)
    {
        Halted = false;
        RepeatPending = false; // una interrupción entre iteraciones obliga a redecodificar al volver
        if (!ProtectedMode)
        {
            uint entry = (uint)vector * 4;
            if (entry + 3 > _idtLimit) throw new CpuFault(13, 0);
            DeliverReal(vector);
            return;
        }
        DeliverProtected(vector, errorCode, software);
    }

    void DeliverReal(byte vector)
    {
        Halted = false;
        RepeatPending = false;
        uint entry = _idtBase + (uint)vector * 4;
        ushort ip = 0, cs = 0;
        if (!_legacy)
        {
            // El 286/386 lee el vector antes de apilar (importa si la pila solapa la IVT)
            ip = (ushort)ReadLinear(entry, 16);
            cs = (ushort)ReadLinear(entry + 2, 16);
        }
        ushort flags = (ushort)_flags;
        Push(flags, 16);
        Push(_seg[RegCS], 16);
        Push((ushort)_eip, 16);
        _flags &= ~(IF | TF | (_is386 ? RF : 0));
        if (_legacy)
        {
            ip = (ushort)ReadLinear(entry, 16);
            cs = (ushort)ReadLinear(entry + 2, 16);
        }
        LoadSegmentReal(RegCS, cs);
        _eip = ip;
    }

    void DeliverProtected(byte vector, int errorCode, bool software)
    {
        int idtError = vector * 8 + 2 + (software ? 0 : 1);
        if (vector * 8 + 7 > _idtLimit) throw new CpuFault(13, idtError);
        var gate = new Descriptor(ReadSystem(_idtBase + (uint)vector * 8, 32), ReadSystem(_idtBase + (uint)vector * 8 + 4, 32));

        int type = gate.SystemType;
        if (gate.IsSegment || type is not (0x5 or 0x6 or 0x7 or 0xE or 0xF)) throw new CpuFault(13, idtError);
        if (software && gate.Dpl < _cpl) throw new CpuFault(13, idtError);
        if (!gate.Present) throw new CpuFault(11, idtError);
        if (type == 0x5)
        {
            TaskSwitch(0, gate, TaskSource.Interrupt, errorCode);
            return;
        }

        bool gate32 = type >= 0xE;
        bool trapGate = (type & 1) != 0;
        int size = gate32 ? 32 : 16;

        ushort target = gate.GateSelector;
        if (IsNullSelector(target)) throw new CpuFault(13, 0);
        var cd = ReadDescriptor(target);
        if (!cd.IsCode || cd.Dpl > _cpl) throw new CpuFault(13, target & 0xFFFC);
        if (!cd.Present) throw new CpuFault(11, target & 0xFFFC);
        uint newEip = gate.GateOffset(gate32);

        bool fromV86 = Virtual8086;
        uint oldFlags = _flags;
        ushort oldCs = _seg[RegCS];
        uint oldEip = _eip;

        if (!cd.Conforming && cd.Dpl < _cpl)
        {
            int newCpl = cd.Dpl;
            if (fromV86 && newCpl != 0) throw new CpuFault(13, target & 0xFFFC);
            var (newSs, newEsp) = StackFromTss(newCpl);
            var ssDesc = ValidateInnerStack(newSs, newCpl);
            ushort oldSs = _seg[RegSS];
            uint oldEsp = _regs[RegSP];

            _flags &= ~VM;
            _cpl = newCpl;
            LoadCache(RegSS, (ushort)((newSs & 0xFFFC) | newCpl), ssDesc);
            _regs[RegSP] = ssDesc.Big ? newEsp : (_regs[RegSP] & 0xFFFF0000) | (newEsp & 0xFFFF);

            if (fromV86)
            {
                Push(_seg[RegGS], size);
                Push(_seg[RegFS], size);
                Push(_seg[RegDS], size);
                Push(_seg[RegES], size);
                LoadNull(RegGS, 0);
                LoadNull(RegFS, 0);
                LoadNull(RegDS, 0);
                LoadNull(RegES, 0);
            }
            Push(oldSs, size);
            Push(oldEsp, size);
        }
        else if (fromV86)
        {
            throw new CpuFault(13, target & 0xFFFC);
        }

        Push(oldFlags, size);
        Push(oldCs, size);
        Push(oldEip, size);
        if (errorCode >= 0) Push((uint)errorCode, size);

        LoadCodeSegment(target, cd, cd.Conforming ? _cpl : cd.Dpl);
        _eip = gate32 ? newEip : newEip & 0xFFFF;
        _flags &= ~(TF | NT | VM | RF);
        if (!trapGate) _flags &= ~IF;
    }

    #endregion
}
