using System.Runtime.CompilerServices;

namespace Emu.Core.X86;

public sealed partial class Cpu
{
    // Caché de descriptores de los seis registros de segmento
    readonly ushort[] _seg = new ushort[6];
    readonly uint[] _segBase = new uint[6];
    readonly uint[] _segLimit = new uint[6];
    readonly byte[] _segAccess = new byte[6];   // P | DPL | S | tipo
    readonly bool[] _segBig = new bool[6];      // bit D/B
    readonly bool[] _segValid = new bool[6];    // false = selector nulo cargado en modo protegido
    readonly bool[] _segReadable = new bool[6];
    readonly bool[] _segWritable = new bool[6];
    readonly bool[] _segExpandDown = new bool[6];

    // Acceso de supervisor forzado (lecturas de tablas del sistema aunque CPL = 3)
    bool _supervisorAccess;

    // TLB: una entrada por página lineal de 4 KB
    const uint TlbValid = 1, TlbWritable = 2, TlbUser = 4, TlbDirty = 8;
    readonly uint[] _tlb = new uint[1 << 20];
    readonly List<int> _tlbUsed = [];

    /// <summary>Segmento "de datos" estándar: el estado tras RESET o una carga en modo real/V86.</summary>
    void ResetSegment(int s, ushort selector)
    {
        _seg[s] = selector;
        _segBase[s] = (uint)selector << 4;
        _segLimit[s] = 0xFFFF;
        _segAccess[s] = (byte)(s == RegCS ? 0x9B : 0x93);
        _segBig[s] = false;
        _segValid[s] = true;
        _segReadable[s] = true;
        _segWritable[s] = true;
        _segExpandDown[s] = false;
    }

    /// <summary>Carga en modo real o V86: base = selector × 16. En modo real se conservan límite y atributos ("unreal mode").</summary>
    void LoadSegmentReal(int s, ushort selector)
    {
        if (Virtual8086)
        {
            ResetSegment(s, selector);
            _segAccess[s] = 0xF3; // DPL 3
        }
        else
        {
            _seg[s] = selector;
            _segBase[s] = (uint)selector << 4;
            _segValid[s] = true;
            if (_legacy || !_is386) _segLimit[s] = 0xFFFF;
        }
        if (s == RegSS) _inhibitInterrupts = true;
    }

    public void LoadSegment(SegmentRegister reg, ushort value) => LoadSegmentReal((int)reg, value);

    /// <summary>Carga de un registro de segmento de datos (MOV/POP/LDS...): real, V86 o protegido.</summary>
    void LoadSegment(int s, ushort selector)
    {
        if (!ProtectedMode || Virtual8086 || _legacy) LoadSegmentReal(s, selector);
        else LoadSegmentProtected(s, selector);
    }

    /// <summary>Descriptor de segmento en la caché (para depuración y pruebas).</summary>
    public (ushort Selector, uint Base, uint Limit, byte Access, bool Big) GetSegment(SegmentRegister reg)
    {
        int s = (int)reg;
        return (_seg[s], _segBase[s], _segLimit[s], _segAccess[s], _segBig[s]);
    }

    public void SetSegmentCache(SegmentRegister reg, ushort selector, uint baseAddress, uint limit, byte access, bool big)
    {
        int s = (int)reg;
        _seg[s] = selector;
        _segBase[s] = baseAddress;
        _segLimit[s] = limit;
        SetAccessRights(s, access, big);
        _segValid[s] = true;
        if (s == RegCS) UpdateCpl();
    }

    void SetAccessRights(int s, byte access, bool big)
    {
        _segAccess[s] = access;
        _segBig[s] = big;
        bool code = (access & 0x18) == 0x18;
        bool data = (access & 0x18) == 0x10;
        _segReadable[s] = data || (code && (access & 0x02) != 0);
        _segWritable[s] = data && (access & 0x02) != 0;
        _segExpandDown[s] = data && (access & 0x04) != 0;
    }

    #region Acceso a memoria segmentada

    /// <summary>Comprueba límite y derechos y devuelve la dirección lineal.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    uint Linear(int seg, uint offset, int size, bool write)
    {
        if (ProtectedMode && !Virtual8086)
        {
            if (!_segValid[seg] || (write ? !_segWritable[seg] : !_segReadable[seg]))
                throw SegmentFault(seg);
        }

        uint last = offset + (uint)(size >> 3) - 1;
        if (_segExpandDown[seg] && ProtectedMode)
        {
            uint upper = _segBig[seg] ? 0xFFFFFFFF : 0xFFFF;
            if (offset <= _segLimit[seg] || last > upper || last < offset) throw SegmentFault(seg);
        }
        else if (last > _segLimit[seg] || last < offset)
        {
            throw SegmentFault(seg);
        }
        return _segBase[seg] + offset;
    }

    static CpuFault SegmentFault(int seg) => new(seg == RegSS ? (byte)12 : (byte)13, 0);

    uint ReadMem(int seg, uint offset, int size)
    {
        if (_legacy)
        {
            ushort o = (ushort)offset;
            uint b0 = Memory.Read8(_segBase[seg] + o);
            return size == 8 ? b0 : b0 | (uint)Memory.Read8(_segBase[seg] + (ushort)(o + 1)) << 8;
        }
        return ReadLinear(Linear(seg, offset, size, write: false), size);
    }

    void WriteMem(int seg, uint offset, int size, uint value)
    {
        if (_legacy)
        {
            ushort o = (ushort)offset;
            Memory.Write8(_segBase[seg] + o, (byte)value);
            if (size != 8) Memory.Write8(_segBase[seg] + (ushort)(o + 1), (byte)(value >> 8));
            return;
        }
        WriteLinear(Linear(seg, offset, size, write: true), size, value);
    }

    byte Read8(int seg, uint offset) => (byte)ReadMem(seg, offset, 8);
    ushort Read16(int seg, uint offset) => (ushort)ReadMem(seg, offset, 16);
    void Write8(int seg, uint offset, byte value) => WriteMem(seg, offset, 8, value);
    void Write16(int seg, uint offset, ushort value) => WriteMem(seg, offset, 16, value);

    #endregion

    #region Memoria lineal y paginación

    uint ReadLinear(uint linear, int size)
    {
        if (!PagingEnabled) return ReadPhysical(linear, size);

        if ((linear & 0xFFF) + (uint)(size >> 3) <= 0x1000) return ReadPhysical(Translate(linear, write: false), size);

        // Cruza una frontera de página: se traducen ambas antes de leer
        int bytes = size >> 3;
        uint result = 0;
        for (int i = 0; i < bytes; i++) result |= (uint)Memory.Read8(Translate(linear + (uint)i, write: false)) << (8 * i);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    uint ReadPhysical(uint address, int size) => size switch
    {
        8 => Memory.Read8(address),
        16 => Memory.Read16(address),
        _ => Memory.Read32(address),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void WritePhysical(uint address, int size, uint value)
    {
        switch (size)
        {
            case 8: Memory.Write8(address, (byte)value); break;
            case 16: Memory.Write16(address, (ushort)value); break;
            default: Memory.Write32(address, value); break;
        }
    }

    void WriteLinear(uint linear, int size, uint value)
    {
        if (!PagingEnabled)
        {
            WritePhysical(linear, size, value);
            return;
        }

        int bytes = size >> 3;
        if ((linear & 0xFFF) + bytes <= 0x1000)
        {
            WritePhysical(Translate(linear, write: true), size, value);
            return;
        }

        // Cruza página: se traducen todas antes de escribir para que un fallo no deje la escritura a medias
        Span<uint> phys2 = stackalloc uint[4];
        for (int i = 0; i < bytes; i++) phys2[i] = Translate(linear + (uint)i, write: true);
        for (int i = 0; i < bytes; i++) Memory.Write8(phys2[i], (byte)(value >> (8 * i)));
    }

    /// <summary>Traduce una dirección lineal a física con las comprobaciones de la paginación del 386.</summary>
    uint Translate(uint linear, bool write)
    {
        int page = (int)(linear >> 12);
        uint e = _tlb[page];
        bool user = _cpl == 3 && !_supervisorAccess;
        if ((e & TlbValid) != 0
            && (!user || (e & TlbUser) != 0)
            && (!write || ((e & TlbDirty) != 0 && (!user || (e & TlbWritable) != 0))))
        {
            return (e & 0xFFFFF000) | (linear & 0xFFF);
        }
        return Walk(linear, write, user);
    }

    uint Walk(uint linear, bool write, bool user)
    {
        uint pdeAddr = (Cr3 & 0xFFFFF000) + ((linear >> 22) << 2);
        uint pde = Memory.Read32(pdeAddr);
        if ((pde & 1) == 0) throw PageFault(linear, write, user, present: false);

        uint pteAddr = (pde & 0xFFFFF000) + (((linear >> 12) & 0x3FF) << 2);
        uint pte = Memory.Read32(pteAddr);
        if ((pte & 1) == 0) throw PageFault(linear, write, user, present: false);

        bool userOk = (pde & pte & 4) != 0;
        bool writeOk = (pde & pte & 2) != 0;
        if (user && (!userOk || (write && !writeOk))) throw PageFault(linear, write, user, present: true);

        if ((pde & 0x20) == 0) Memory.Write32(pdeAddr, pde | 0x20);
        uint newPte = pte | 0x20 | (write ? 0x40u : 0);
        if (newPte != pte) Memory.Write32(pteAddr, newPte);

        int page = (int)(linear >> 12);
        if (_tlb[page] == 0) _tlbUsed.Add(page);
        _tlb[page] = (pte & 0xFFFFF000) | TlbValid | (writeOk ? TlbWritable : 0) | (userOk ? TlbUser : 0)
                     | ((newPte & 0x40) != 0 ? TlbDirty : 0);
        return (pte & 0xFFFFF000) | (linear & 0xFFF);
    }

    CpuFault PageFault(uint linear, bool write, bool user, bool present)
    {
        Cr2 = linear;
        return new CpuFault(14, (present ? 1 : 0) | (write ? 2 : 0) | (user ? 4 : 0));
    }

    void FlushTlb()
    {
        foreach (int page in _tlbUsed) _tlb[page] = 0;
        _tlbUsed.Clear();
        _fetchPage = uint.MaxValue;
        _fastFetch = false;
    }

    void InvalidatePage(uint linear)
    {
        _tlb[linear >> 12] = 0;
        _fetchPage = uint.MaxValue;
        _fastFetch = false;
    }

    /// <summary>Lectura de memoria del sistema (tablas de descriptores, TSS, IDT) como supervisor.</summary>
    uint ReadSystem(uint linear, int size)
    {
        bool saved = _supervisorAccess;
        _supervisorAccess = true;
        try { return ReadLinear(linear, size); }
        finally { _supervisorAccess = saved; }
    }

    void WriteSystem(uint linear, int size, uint value)
    {
        bool saved = _supervisorAccess;
        _supervisorAccess = true;
        try { WriteLinear(linear, size, value); }
        finally { _supervisorAccess = saved; }
    }

    /// <summary>
    /// Lectura lineal para el BIOS emulado: aplica la paginación (si está activa) sin generar fallos.
    /// Una página no presente lee 0xFF.
    /// </summary>
    public byte PeekLinear(uint linear)
    {
        if (!PagingEnabled) return Memory.Read8(linear);
        return TryTranslate(linear, write: false) is { } phys ? Memory.Read8(phys) : (byte)0xFF;
    }

    /// <summary>Escritura lineal para el BIOS emulado (sin fallos; se ignora si la página no está presente).</summary>
    public void PokeLinear(uint linear, byte value)
    {
        if (!PagingEnabled) { Memory.Write8(linear, value); return; }
        if (TryTranslate(linear, write: true) is { } phys) Memory.Write8(phys, value);
    }

    uint? TryTranslate(uint linear, bool write)
    {
        bool saved = _supervisorAccess;
        _supervisorAccess = true;
        try { return Translate(linear, write); }
        catch (CpuFault) { return null; }
        finally { _supervisorAccess = saved; }
    }

    #endregion

    #region Búsqueda de instrucciones

    // Ventana de búsqueda rápida: si al empezar la instrucción sus 15 bytes posibles caen dentro del límite de CS y
    // de la página de código ya traducida, se leen de la RAM sin más comprobaciones (índice = _fastFetchDelta + EIP).
    bool _fastFetch;
    int _fastFetchDelta;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void PrepareFastFetch()
    {
        uint offset = _eip;
        uint linear = _segBase[RegCS] + offset;
        _fastFetch = (linear >> 12) == _fetchPage && (linear & 0xFFF) <= 0x1000 - 15
            && _segLimit[RegCS] >= 14 && offset <= _segLimit[RegCS] - 14
            && _cpl == _fetchCpl && Memory.Generation == _fetchGeneration;
        _fastFetchDelta = _fetchRamStart + (int)(linear & 0xFFF) - (int)offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    byte Fetch8()
    {
        if (_fastFetch)
        {
            uint o = _eip;
            _eip = o + 1;
            return _fetchRam[_fastFetchDelta + (int)o];
        }
        return Fetch8Checked();
    }

    byte Fetch8Checked()
    {
        if (_legacy)
        {
            byte b = Memory.Read8(_segBase[RegCS] + (ushort)_eip);
            _eip = (ushort)(_eip + 1);
            return b;
        }

        uint offset = _eip;
        if (offset > _segLimit[RegCS]) throw new CpuFault(13, 0);
        if (offset - _instrEip >= 15) throw new CpuFault(13, 0); // instrucción de más de 15 bytes
        _eip = offset + 1;
        uint linear = _segBase[RegCS] + offset;

        // Caché de la página de código actual (lineal → RAM): evita la paginación y el bus en cada byte de instrucción
        if ((linear >> 12) == _fetchPage && _cpl == _fetchCpl && Memory.Generation == _fetchGeneration)
            return _fetchRam[_fetchRamStart + (int)(linear & 0xFFF)];
        return FetchSlow(linear);
    }

    byte FetchSlow(uint linear)
    {
        uint phys = PagingEnabled ? Translate(linear, write: false) : linear;
        if (Memory.TryGetRamPage(phys, out int start))
        {
            _fetchPage = linear >> 12;
            _fetchCpl = _cpl;
            _fetchGeneration = Memory.Generation;
            _fetchRamStart = start;
            _fetchRam = Memory.Ram;
        }
        else
        {
            _fetchPage = uint.MaxValue; // ROM con lógica o memoria de vídeo: siempre por el bus
        }
        return Memory.Read8(phys);
    }

    uint _fetchPage = uint.MaxValue;
    byte[] _fetchRam = [];
    int _fetchRamStart, _fetchGeneration, _fetchCpl = -1;

    ushort Fetch16()
    {
        byte lo = Fetch8();
        return (ushort)(lo | (Fetch8() << 8));
    }

    uint Fetch32()
    {
        uint lo = Fetch16();
        return lo | (uint)Fetch16() << 16;
    }

    /// <summary>Inmediato del tamaño de operando actual (16 o 32 bits).</summary>
    uint FetchImm(int size) => size switch { 8 => Fetch8(), 16 => Fetch16(), _ => Fetch32() };

    #endregion

    #region Pila

    bool StackBig => !_legacy && _segBig[RegSS];

    uint StackPointer => StackBig ? _regs[RegSP] : _regs[RegSP] & 0xFFFF;

    void SetStackPointer(uint sp)
    {
        if (StackBig) _regs[RegSP] = sp;
        else _regs[RegSP] = (_regs[RegSP] & 0xFFFF0000) | (sp & 0xFFFF);
    }

    void Push(uint value, int size)
    {
        uint sp = StackPointer - (uint)(size >> 3);
        if (!StackBig) sp &= 0xFFFF;
        WriteMem(RegSS, sp, size, value);
        SetStackPointer(sp);
    }

    uint Pop(int size)
    {
        uint sp = StackPointer;
        uint value = ReadMem(RegSS, sp, size);
        SetStackPointer(sp + (uint)(size >> 3));
        return value;
    }

    /// <summary>Lee de la pila sin desapilar (desplazamiento en bytes desde SP).</summary>
    uint PeekStack(uint byteOffset, int size)
    {
        uint sp = StackPointer + byteOffset;
        if (!StackBig) sp &= 0xFFFF;
        return ReadMem(RegSS, sp, size);
    }

    void Push16(ushort value) => Push(value, 16);
    ushort Pop16() => (ushort)Pop(16);

    #endregion

    #region ModR/M

    void DecodeModRm()
    {
        byte m = Fetch8();
        _mod = m >> 6;
        _reg = (m >> 3) & 7;
        _rm = m & 7;

        if (_mod == 3)
        {
            _eaIsReg = true;
            return;
        }
        _eaIsReg = false;

        int seg = RegDS;
        if (!_addrSize32)
        {
            uint off;
            switch (_rm)
            {
                case 0: off = (uint)(BX + SI); break;
                case 1: off = (uint)(BX + DI); break;
                case 2: off = (uint)(BP + SI); seg = RegSS; break;
                case 3: off = (uint)(BP + DI); seg = RegSS; break;
                case 4: off = SI; break;
                case 5: off = DI; break;
                case 6:
                    if (_mod == 0) off = Fetch16();
                    else { off = BP; seg = RegSS; }
                    break;
                default: off = BX; break;
            }
            if (_mod == 1) off += (uint)(sbyte)Fetch8();
            else if (_mod == 2) off += Fetch16();
            _eaOff = off & 0xFFFF;
        }
        else
        {
            uint off;
            if (_rm == 4)
            {
                byte sib = Fetch8();
                int scale = sib >> 6, index = (sib >> 3) & 7, baseReg = sib & 7;
                uint baseValue;
                if (baseReg == 5 && _mod == 0) baseValue = Fetch32();
                else
                {
                    baseValue = _regs[baseReg];
                    if (baseReg is 4 or 5) seg = RegSS;
                }
                // SIB sin índice pero con escala (no documentado): la escala se aplica a la base si es un registro
                bool registerBase = !(baseReg == 5 && _mod == 0);
                off = index == 4 ? (registerBase ? baseValue << scale : baseValue) : baseValue + (_regs[index] << scale);
            }
            else if (_rm == 5 && _mod == 0)
            {
                off = Fetch32();
            }
            else
            {
                off = _regs[_rm];
                if (_rm == 5) seg = RegSS;
            }
            if (_mod == 1) off += (uint)(sbyte)Fetch8();
            else if (_mod == 2) off += Fetch32();
            _eaOff = off;
        }

        _eaSeg = _segOverride >= 0 ? _segOverride : seg;
    }

    uint ReadRm(int size) => _eaIsReg ? GetReg(_rm, size) : ReadMem(_eaSeg, _eaOff, size);

    void WriteRm(int size, uint value)
    {
        if (_eaIsReg) SetReg(_rm, size, value);
        else WriteMem(_eaSeg, _eaOff, size, value);
    }

    int DataSegment => _segOverride >= 0 ? _segOverride : RegDS;

    /// <summary>Desplazamiento de memoria con el tamaño de dirección actual (para moffs, XLAT, cadenas).</summary>
    uint AddressMask => _addrSize32 ? 0xFFFFFFFF : 0xFFFF;

    #endregion
}
