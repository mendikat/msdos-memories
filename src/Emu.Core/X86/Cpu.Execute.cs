namespace Emu.Core.X86;

public sealed partial class Cpu
{
    bool Is8086 => Model == CpuModel.I8086;

    static CpuFault InvalidOpcodeFault() => new(6);

    /// <summary>Código no válido: INT 6 en 186 (reiniciando la instrucción), fallo #UD en 286+.</summary>
    void InvalidOpcode()
    {
        if (!_legacy) throw InvalidOpcodeFault();
        _eip = _instrEip;
        DeliverReal(6);
    }

    /// <summary>
    /// Instrucción sensible a IOPL (CLI, STI): si no está permitida entrega #GP y devuelve false
    /// (el llamador abandona la instrucción). #GP si CPL &gt; IOPL en modo protegido o IOPL &lt; 3 en V86.
    /// </summary>
    bool IoplAllowed()
    {
        if (_legacy || !ProtectedMode) return true;
        if (Virtual8086 ? Iopl == 3 : _cpl <= Iopl) return true;
        RaiseFault(13, 0);
        return false;
    }

    /// <summary>En V86 con IOPL &lt; 3, INT n/PUSHF/POPF/IRET provocan #GP (sin excepción de .NET).</summary>
    bool V86IoplAllowed()
    {
        if (!Virtual8086 || Iopl == 3) return true;
        RaiseFault(13, 0);
        return false;
    }

    /// <summary>Instrucción privilegiada: requiere CPL 0 (y no V86).</summary>
    void CheckPrivileged()
    {
        if (!_legacy && ProtectedMode && (_cpl != 0 || Virtual8086)) throw new CpuFault(13, 0);
    }

    void Execute(byte op)
    {
        if (op < 0x40 && (op & 7) < 6)
        {
            ExecuteAluForm(op);
            return;
        }

        int v = OpSize;
        switch (op)
        {
            case 0x06: Push(_seg[RegES], v); break;
            case 0x07: PopSegment(RegES); break;
            case 0x0E: Push(_seg[RegCS], v); break;
            case 0x0F:
                if (Is8086) LoadSegmentReal(RegCS, Pop16()); // POP CS
                else if (_legacy) InvalidOpcode();
                else ExecuteTwoByte();
                break;
            case 0x16: Push(_seg[RegSS], v); break;
            case 0x17: PopSegment(RegSS); break;
            case 0x1E: Push(_seg[RegDS], v); break;
            case 0x1F: PopSegment(RegDS); break;
            case 0x27: Daa(); break;
            case 0x2F: Das(); break;
            case 0x37: Aaa(); break;
            case 0x3F: Aas(); break;

            case >= 0x40 and <= 0x47: SetReg(op & 7, v, Inc(GetReg(op & 7, v), v)); break;
            case >= 0x48 and <= 0x4F: SetReg(op & 7, v, Dec(GetReg(op & 7, v), v)); break;
            case >= 0x50 and <= 0x57: PushRegister(op & 7); break;
            case >= 0x58 and <= 0x5F: SetReg(op & 7, v, Pop(v)); break;

            case >= 0x60 and <= 0x6F:
                if (Is8086) JumpShort(Condition(op & 0x0F)); // alias de 70-7F
                else Execute186(op);
                break;

            case >= 0x70 and <= 0x7F: JumpShort(Condition(op & 0x0F)); break;

            case 0x80:
            case 0x82: Group1(8, immSize: 8); break;
            case 0x81: Group1(v, immSize: v); break;
            case 0x83: Group1(v, immSize: 8); break;

            case 0x84:
            case 0x85:
            {
                int size = (op & 1) == 0 ? 8 : v;
                DecodeModRm();
                Logic(ReadRm(size) & GetReg(_reg, size), size);
                break;
            }
            case 0x86:
            case 0x87:
            {
                int size = (op & 1) == 0 ? 8 : v;
                DecodeModRm();
                uint a = ReadRm(size);
                WriteRm(size, GetReg(_reg, size));
                SetReg(_reg, size, a);
                break;
            }
            case 0x88: DecodeModRm(); WriteRm(8, GetReg(_reg, 8)); break;
            case 0x89: DecodeModRm(); WriteRm(v, GetReg(_reg, v)); break;
            case 0x8A: DecodeModRm(); SetReg(_reg, 8, ReadRm(8)); break;
            case 0x8B: DecodeModRm(); SetReg(_reg, v, ReadRm(v)); break;
            case 0x8C:
            {
                DecodeModRm();
                int sreg = _legacy ? _reg & 3 : _reg;
                if (sreg > (_is386 ? 5 : 3)) throw InvalidOpcodeFault();
                // A un registro con operando de 32 bits se escribe extendido con ceros; a memoria, 16 bits
                WriteRm(_eaIsReg ? v : 16, _seg[sreg]);
                break;
            }
            case 0x8D:
                DecodeModRm();
                if (_eaIsReg && !Is8086) { InvalidOpcode(); break; }
                SetReg(_reg, v, _eaOff);
                break;
            case 0x8E:
            {
                DecodeModRm();
                int sreg = _legacy ? _reg & 3 : _reg;
                if (!_legacy && (sreg == RegCS || sreg > (_is386 ? 5 : 3))) throw InvalidOpcodeFault();
                ushort value = (ushort)ReadRm(16);
                if (sreg == RegCS) LoadSegmentReal(RegCS, value); // MOV CS (solo 8086/186)
                else LoadSegment(sreg, value);
                break;
            }
            case 0x8F:
            {
                if (_is386 && ((PeekCode(0) >> 3) & 7) != 0) throw InvalidOpcodeFault();
                // ESP se incrementa antes de calcular la dirección destino
                uint value = Pop(v);
                DecodeModRm();
                WriteRm(v, value);
                break;
            }

            case 0x90: break;
            case >= 0x91 and <= 0x97:
            {
                int r = op & 7;
                uint t = GetReg(r, v);
                SetReg(r, v, GetReg(RegAX, v));
                SetReg(RegAX, v, t);
                break;
            }
            case 0x98:
                if (_opSize32) _regs[RegAX] = (uint)(short)AX;      // CWDE
                else AX = (ushort)(sbyte)AL;                         // CBW
                break;
            case 0x99:
                if (_opSize32) _regs[RegDX] = (_regs[RegAX] & 0x80000000) != 0 ? 0xFFFFFFFF : 0; // CDQ
                else DX = (ushort)((AX & 0x8000) != 0 ? 0xFFFF : 0);                              // CWD
                break;
            case 0x9A:
            {
                uint offset = FetchImm(v);
                ushort selector = Fetch16();
                FarCall(selector, offset);
                break;
            }
            case 0x9B:
                if (!_legacy && (Cr0 & 0x0A) == 0x0A) RaiseFault(7, -1); // MP y TS
                break;
            case 0x9C:
                if (!V86IoplAllowed()) break;
                Push(v == 32 ? _flags & ~(VM | RF) : _flags & 0xFFFF, v);
                break;
            case 0x9D:
            {
                if (!V86IoplAllowed()) break;
                uint value = Pop(v);
                SetFlagsFromPop(value, v, iret: false);
                break;
            }
            case 0x9E: _flags = (_flags & 0xFFFFFF00) | (AH & 0xD5u) | 2; break; // SAHF
            case 0x9F: AH = (byte)_flags; break;                                  // LAHF

            case 0xA0: AL = (byte)ReadMem(DataSegment, FetchOffset(), 8); break;
            case 0xA1: SetReg(RegAX, v, ReadMem(DataSegment, FetchOffset(), v)); break;
            case 0xA2: WriteMem(DataSegment, FetchOffset(), 8, AL); break;
            case 0xA3: WriteMem(DataSegment, FetchOffset(), v, GetReg(RegAX, v)); break;

            case 0xA4: case 0xA5: case 0xA6: case 0xA7:
            case 0xAA: case 0xAB: case 0xAC: case 0xAD: case 0xAE: case 0xAF:
                StringInstruction(op);
                break;

            case 0xA8: Logic(AL & (uint)Fetch8(), 8); break;
            case 0xA9: Logic(GetReg(RegAX, v) & FetchImm(v), v); break;

            case >= 0xB0 and <= 0xB7: SetReg(op & 7, 8, Fetch8()); break;
            case >= 0xB8 and <= 0xBF: SetReg(op & 7, v, FetchImm(v)); break;

            case 0xC0:
            case 0xC1:
                if (Is8086) ReturnNear(op == 0xC0); // alias de C2/C3
                else Group2(op == 0xC0 ? 8 : v, countSource: 2);
                break;
            case 0xC2: ReturnNear(withImmediate: true); break;
            case 0xC3: ReturnNear(withImmediate: false); break;
            case 0xC4: LoadFarPointer(RegES); break;
            case 0xC5: LoadFarPointer(RegDS); break;
            case 0xC6:
                if (_is386 && ((PeekCode(0) >> 3) & 7) != 0) throw InvalidOpcodeFault();
                DecodeModRm();
                WriteRm(8, Fetch8());
                break;
            case 0xC7:
                if (_is386 && ((PeekCode(0) >> 3) & 7) != 0) throw InvalidOpcodeFault();
                DecodeModRm();
                WriteRm(v, FetchImm(v));
                break;
            case 0xC8:
                if (Is8086) FarReturnFromInstruction(withImmediate: true); // alias de CA
                else Enter();
                break;
            case 0xC9:
                if (Is8086) FarReturnFromInstruction(withImmediate: false); // alias de CB
                else Leave();
                break;
            case 0xCA: FarReturnFromInstruction(withImmediate: true); break;
            case 0xCB: FarReturnFromInstruction(withImmediate: false); break;
            case 0xCC: SoftwareInterrupt(3); break;
            case 0xCD:
            {
                byte vector = Fetch8();
                if (!V86IoplAllowed()) break;
                SoftwareInterrupt(vector);
                break;
            }
            case 0xCE: if (GetF(OF)) SoftwareInterrupt(4); break;
            case 0xCF: InterruptReturn(); break;

            case 0xD0: Group2(8, countSource: 0); break;
            case 0xD1: Group2(v, countSource: 0); break;
            case 0xD2: Group2(8, countSource: 1); break;
            case 0xD3: Group2(v, countSource: 1); break;
            case 0xD4: Aam(Fetch8()); break;
            case 0xD5: Aad(Fetch8()); break;
            case 0xD6: AL = (byte)(GetF(CF) ? 0xFF : 0x00); break; // SALC
            case 0xD7:
            {
                uint offset = (_addrSize32 ? _regs[RegBX] : BX) + AL;
                AL = (byte)ReadMem(DataSegment, offset & AddressMask, 8);
                break;
            }
            case >= 0xD8 and <= 0xDF:
                // ESC sin coprocesador: #NM si CR0.EM o CR0.TS; si no, no hace nada. Los emuladores de coma flotante
                // (DOS/4GW, EMU387...) provocan uno por instrucción: se entrega sin lanzar una excepción de .NET.
                if (!_legacy && (Cr0 & 0x0C) != 0) { RaiseFault(7, -1); break; }
                if (HasFpu) ExecuteFpu(op);
                else DecodeModRm();
                break;

            case 0xE0: Loop(!GetF(ZF)); break;
            case 0xE1: Loop(GetF(ZF)); break;
            case 0xE2: Loop(true); break;
            case 0xE3: JumpShort((_addrSize32 ? _regs[RegCX] : CX) == 0); break;
            case 0xE4: AL = (byte)PortIn(Fetch8(), 8); break;
            case 0xE5: SetReg(RegAX, v, PortIn(Fetch8(), v)); break;
            case 0xE6: PortOut(Fetch8(), 8, AL); break;
            case 0xE7: PortOut(Fetch8(), v, GetReg(RegAX, v)); break;
            case 0xE8:
            {
                uint rel = v == 32 ? Fetch32() : (uint)(short)Fetch16();
                uint target = _eip + rel;
                if (v == 16) target &= 0xFFFF;
                CheckBranchTarget(target);
                Push(_eip, v);
                _eip = target;
                break;
            }
            case 0xE9:
            {
                uint rel = v == 32 ? Fetch32() : (uint)(short)Fetch16();
                NearJump(_eip + rel);
                break;
            }
            case 0xEA:
            {
                uint offset = FetchImm(v);
                ushort selector = Fetch16();
                FarJump(selector, offset);
                break;
            }
            case 0xEB: JumpShort(true); break;
            case 0xEC: AL = (byte)PortIn(DX, 8); break;
            case 0xED: SetReg(RegAX, v, PortIn(DX, v)); break;
            case 0xEE: PortOut(DX, 8, AL); break;
            case 0xEF: PortOut(DX, v, GetReg(RegAX, v)); break;

            case 0xF1:
                if (!_is386) throw InvalidOpcodeFault();
                DeliverException(1, -1); // ICEBP
                break;
            case 0xF4:
                if (!_legacy && ProtectedMode && (_cpl != 0 || Virtual8086)) { RaiseFault(13, 0); break; }
                Halted = true;
                break;
            case 0xF5: _flags ^= CF; break;
            case 0xF6: Group3(8); break;
            case 0xF7: Group3(v); break;
            case 0xF8: SetF(CF, false); break;
            case 0xF9: SetF(CF, true); break;
            case 0xFA:
                if (IoplAllowed()) SetF(IF, false);
                break;
            case 0xFB:
                if (!IoplAllowed()) break;
                if (!GetF(IF)) _inhibitInterrupts = true;
                SetF(IF, true);
                break;
            case 0xFC: SetF(DF, false); break;
            case 0xFD: SetF(DF, true); break;
            case 0xFE: Group4(); break;
            case 0xFF: Group5(); break;

            default:
                InvalidOpcode();
                break;
        }
    }

    uint FetchOffset() => _addrSize32 ? Fetch32() : Fetch16();

    /// <summary>Lee un byte del flujo de instrucciones sin avanzar EIP (para validar antes de ejecutar).</summary>
    byte PeekCode(int ahead)
    {
        if (_legacy) return Memory.Read8(_segBase[RegCS] + (ushort)(_eip + ahead));
        uint offset = _eip + (uint)ahead;
        if (offset > _segLimit[RegCS]) throw new CpuFault(13, 0);
        uint linear = _segBase[RegCS] + offset;
        return PagingEnabled ? Memory.Read8(Translate(linear, write: false)) : Memory.Read8(linear);
    }

    /// <summary>LOCK solo es válido en instrucciones de lectura-modificación-escritura con destino en memoria.</summary>
    void CheckLock(byte op)
    {
        bool ok;
        switch (op)
        {
            case 0x00 or 0x01 or 0x08 or 0x09 or 0x10 or 0x11 or 0x18 or 0x19
                or 0x20 or 0x21 or 0x28 or 0x29 or 0x30 or 0x31 or 0x86 or 0x87:
                ok = PeekCode(0) < 0xC0;
                break;
            case >= 0x80 and <= 0x83:
            {
                byte m = PeekCode(0);
                ok = m < 0xC0 && ((m >> 3) & 7) != 7;
                break;
            }
            case 0xF6 or 0xF7:
            {
                byte m = PeekCode(0);
                ok = m < 0xC0 && ((m >> 3) & 7) is 2 or 3;
                break;
            }
            case 0xFE or 0xFF:
            {
                byte m = PeekCode(0);
                ok = m < 0xC0 && ((m >> 3) & 7) is 0 or 1;
                break;
            }
            case 0x0F:
            {
                byte op2 = PeekCode(0), m = PeekCode(1);
                ok = m < 0xC0 && (op2 is 0xAB or 0xB3 or 0xBB || (op2 == 0xBA && ((m >> 3) & 7) >= 5));
                break;
            }
            default:
                ok = false;
                break;
        }
        if (!ok) throw InvalidOpcodeFault();
    }

    void ExecuteAluForm(byte op)
    {
        int aluOp = (op >> 3) & 7;
        int v = OpSize;
        switch (op & 7)
        {
            case 0:
            case 1:
            {
                int size = (op & 1) == 0 ? 8 : v;
                DecodeModRm();
                uint r = Alu(aluOp, ReadRm(size), GetReg(_reg, size), size);
                if (aluOp != 7) WriteRm(size, r);
                break;
            }
            case 2:
            case 3:
            {
                int size = (op & 1) == 0 ? 8 : v;
                DecodeModRm();
                uint r = Alu(aluOp, GetReg(_reg, size), ReadRm(size), size);
                if (aluOp != 7) SetReg(_reg, size, r);
                break;
            }
            case 4:
            {
                uint r = Alu(aluOp, AL, Fetch8(), 8);
                if (aluOp != 7) AL = (byte)r;
                break;
            }
            default:
            {
                uint r = Alu(aluOp, GetReg(RegAX, v), FetchImm(v), v);
                if (aluOp != 7) SetReg(RegAX, v, r);
                break;
            }
        }
    }

    void PopSegment(int s)
    {
        // Solo se leen 16 bits aunque el operando sea de 32 (SP avanza 4). Se lee, se carga y luego se
        // avanza SP: si la carga falla, SP no ha cambiado.
        ushort value = (ushort)PeekStack(0, 16);
        LoadSegment(s, value);
        uint sp = StackPointer + (uint)(OpSize >> 3);
        SetStackPointer(StackBig ? sp : sp & 0xFFFF);
    }

    void PushRegister(int r)
    {
        if (r == RegSP && _legacy)
        {
            // 8086/186: PUSH SP apila el valor ya decrementado
            ushort sp = (ushort)(SP - 2);
            SP = sp;
            Write16(RegSS, sp, sp);
            return;
        }
        Push(GetReg(r, OpSize), OpSize);
    }

    void CheckBranchTarget(uint target)
    {
        if (!_legacy && target > _segLimit[RegCS]) throw new CpuFault(13, 0);
    }

    void NearJump(uint target)
    {
        if (_legacy) { _eip = target & 0xFFFF; return; }
        if (!_opSize32) target &= 0xFFFF;
        CheckBranchTarget(target);
        _eip = target;
    }

    void JumpShort(bool condition)
    {
        sbyte rel = (sbyte)Fetch8();
        if (condition) NearJump(_eip + (uint)rel);
    }

    void Loop(bool condition)
    {
        sbyte rel = (sbyte)Fetch8();
        uint count;
        if (_addrSize32) count = --_regs[RegCX];
        else { count = (ushort)(CX - 1); CX = (ushort)count; }
        if (count != 0 && condition) NearJump(_eip + (uint)rel);
    }

    void ReturnNear(bool withImmediate)
    {
        int v = OpSize;
        ushort extra = withImmediate ? Fetch16() : (ushort)0;
        uint target = PeekStack(0, v);
        if (v == 16 || _legacy) target &= 0xFFFF;
        CheckBranchTarget(target);
        Pop(v);
        _eip = target;
        SetStackPointer(StackPointer + extra);
    }

    void FarReturnFromInstruction(bool withImmediate)
    {
        ushort extra = withImmediate ? Fetch16() : (ushort)0;
        FarReturn(extra);
    }

    void LoadFarPointer(int segment)
    {
        DecodeModRm();
        if (_eaIsReg && !Is8086) { InvalidOpcode(); return; }
        int v = OpSize;
        uint offset = ReadMem(_eaSeg, _eaOff, v);
        ushort selector = (ushort)ReadMem(_eaSeg, (_eaOff + (uint)(v >> 3)) & (_legacy ? 0xFFFF : AddressMaskForEa), 16);
        LoadSegment(segment, selector);
        SetReg(_reg, v, offset);
    }

    /// <summary>Los desplazamientos derivados de una dirección efectiva dan la vuelta según el tamaño de dirección.</summary>
    uint AddressMaskForEa => _addrSize32 ? 0xFFFFFFFF : 0xFFFF;

    void Group1(int size, int immSize)
    {
        DecodeModRm();
        uint imm = immSize == 8
            ? (size == 8 ? Fetch8() : (uint)(int)(sbyte)Fetch8() & MaskOf(size))
            : FetchImm(size);
        uint r = Alu(_reg, ReadRm(size), imm, size);
        if (_reg != 7) WriteRm(size, r);
    }

    /// <param name="countSource">0 = 1, 1 = CL, 2 = inmediato de 8 bits (186+).</param>
    void Group2(int size, int countSource)
    {
        DecodeModRm();
        int count = countSource switch
        {
            0 => 1,
            1 => CL,
            _ => Fetch8(),
        };
        if (Model >= CpuModel.I80186) count &= 0x1F;
        if (_is386 && _reg == 6) _reg = 4; // /6 = SAL en 386
        uint v = ReadRm(size);
        if (count == 0) return;
        WriteRm(size, Shift(_reg, v, count, size));
    }

    void Group3(int size)
    {
        DecodeModRm();
        switch (_reg)
        {
            case 0:
            case 1:
            {
                uint imm = FetchImm(size); // /1 es alias de TEST también en el 386
                Logic(ReadRm(size) & imm, size);
                break;
            }
            case 2: WriteRm(size, ~ReadRm(size) & MaskOf(size)); break;
            case 3: WriteRm(size, Sub(0, ReadRm(size), 0, size)); break;
            case 4: Mul(ReadRm(size), size); break;
            case 5: Imul(ReadRm(size), size); break;
            case 6: Div(ReadRm(size), size); break;
            default: Idiv(ReadRm(size), size); break;
        }
    }

    void Group4()
    {
        DecodeModRm();
        switch (_reg)
        {
            case 0: WriteRm(8, Inc(ReadRm(8), 8)); break;
            case 1: WriteRm(8, Dec(ReadRm(8), 8)); break;
            case 7 when _mod == 0 && _rm == 0 && CallbackHandler is { } callback && (!ProtectedMode || Virtual8086):
                // FE 38 lo hi: trampa hacia el BIOS emulado
                callback(Fetch16());
                break;
            default:
                if (!Is8086) InvalidOpcode();
                break;
        }
    }

    void Group5()
    {
        DecodeModRm();
        int v = OpSize;
        switch (_reg)
        {
            case 0: WriteRm(v, Inc(ReadRm(v), v)); break;
            case 1: WriteRm(v, Dec(ReadRm(v), v)); break;
            case 2:
            {
                uint target = ReadRm(v);
                if (v == 16 || _legacy) target &= 0xFFFF;
                CheckBranchTarget(target);
                Push(_eip, v);
                _eip = target;
                break;
            }
            case 3:
            {
                if (_eaIsReg && !Is8086) { InvalidOpcode(); break; }
                uint offset = ReadMem(_eaSeg, _eaOff, v);
                ushort selector = (ushort)ReadMem(_eaSeg, (_eaOff + (uint)(v >> 3)) & (_legacy ? 0xFFFF : AddressMaskForEa), 16);
                FarCall(selector, offset);
                break;
            }
            case 4: NearJump(ReadRm(v)); break;
            case 5:
            {
                if (_eaIsReg && !Is8086) { InvalidOpcode(); break; }
                uint offset = ReadMem(_eaSeg, _eaOff, v);
                ushort selector = (ushort)ReadMem(_eaSeg, (_eaOff + (uint)(v >> 3)) & (_legacy ? 0xFFFF : AddressMaskForEa), 16);
                FarJump(selector, offset);
                break;
            }
            case 6:
                PushRm();
                break;
            default:
                if (Is8086) PushRm(); // /7 es alias de PUSH en el 8086
                else InvalidOpcode();
                break;
        }
    }

    void PushRm()
    {
        if (_eaIsReg && _rm == RegSP && _legacy)
        {
            PushRegister(RegSP);
            return;
        }
        Push(ReadRm(OpSize), OpSize);
    }

    /// <summary>Instrucciones del rango 60-6F (186+; en el 386 64-67 son prefijos y no llegan aquí).</summary>
    void Execute186(byte op)
    {
        int v = OpSize;
        switch (op)
        {
            case 0x60: // PUSHA / PUSHAD
            {
                uint originalSp = GetReg(RegSP, v);
                if (_legacy || StackBig)
                {
                    for (int r = 0; r < 8; r++) Push(r == RegSP ? originalSp : GetReg(r, v), v);
                    break;
                }
                // 386 con pila de 16 bits: calcula primero la dirección más baja y escribe de abajo arriba
                // (EDI primero), dando la vuelta dentro del segmento; falla en la primera escritura que cruza
                // el límite (observado en la suite)
                int bytes = v >> 3;
                uint bottom = (StackPointer - (uint)(8 * bytes)) & 0xFFFF;
                for (int k = 0; k < 8; k++)
                {
                    int r = 7 - k;
                    uint value = r == RegSP ? originalSp : GetReg(r, v);
                    WriteMem(RegSS, (bottom + (uint)(k * bytes)) & 0xFFFF, v, value);
                }
                SetStackPointer(bottom);
                break;
            }
            case 0x61: // POPA / POPAD: los registros se cargan de uno en uno (un fallo a mitad deja los ya cargados)
            {
                int bytes = v >> 3;
                uint sp = StackPointer;
                uint savedEsp = 0;
                for (int r = 7; r >= 0; r--)
                {
                    uint value = ReadMem(RegSS, sp, v);
                    if (r != RegSP) SetReg(r, v, value);
                    else savedEsp = value;
                    sp += (uint)bytes;
                    if (!StackBig) sp &= 0xFFFF;
                }
                SetStackPointer(sp);
                // 386: POPAD con pila de 16 bits carga la mitad alta de ESP desde la imagen apilada
                if (_is386 && v == 32 && !StackBig) _regs[RegSP] = (savedEsp & 0xFFFF0000) | (_regs[RegSP] & 0xFFFF);
                break;
            }
            case 0x62: // BOUND
            {
                DecodeModRm();
                if (_eaIsReg) { InvalidOpcode(); break; }
                if (v == 16)
                {
                    short index = (short)GetReg(_reg, 16);
                    short lower = (short)Read16(_eaSeg, _eaOff);
                    short upper = (short)Read16(_eaSeg, (_eaOff + 2) & AddressMaskForEa);
                    if (index < lower || index > upper) BoundFault();
                }
                else
                {
                    int index = (int)GetReg(_reg, 32);
                    int lower = (int)ReadMem(_eaSeg, _eaOff, 32);
                    int upper = (int)ReadMem(_eaSeg, (_eaOff + 4) & AddressMaskForEa, 32);
                    if (index < lower || index > upper) BoundFault();
                }
                break;
            }
            case 0x63 when Model >= CpuModel.I80286 && ProtectedMode && !Virtual8086: // ARPL
            {
                DecodeModRm();
                uint dest = ReadRm(16);
                uint src = GetReg(_reg, 16);
                if ((dest & 3) < (src & 3))
                {
                    WriteRm(16, (dest & ~3u) | (src & 3));
                    SetF(ZF, true);
                }
                else SetF(ZF, false);
                break;
            }
            case 0x68: Push(FetchImm(v), v); break;
            case 0x69:
            {
                DecodeModRm();
                uint src = ReadRm(v);
                SetReg(_reg, v, ImulTruncated(src, FetchImm(v), v));
                break;
            }
            case 0x6A: Push((uint)(int)(sbyte)Fetch8() & MaskOf(v), v); break;
            case 0x6B:
            {
                DecodeModRm();
                uint src = ReadRm(v);
                SetReg(_reg, v, ImulTruncated(src, (uint)(int)(sbyte)Fetch8() & MaskOf(v), v));
                break;
            }
            case 0x6C:
            case 0x6D:
            case 0x6E:
            case 0x6F:
                StringInstruction(op);
                break;
            default:
                InvalidOpcode();
                break;
        }
    }

    void BoundFault()
    {
        if (!_legacy) throw new CpuFault(5);
        _eip = _instrEip;
        DeliverReal(5);
    }

    void Enter()
    {
        int v = OpSize;
        ushort frameSize = Fetch16();
        int level = Fetch8() & 0x1F;
        int bpSize = StackBig ? 32 : 16;

        Push(GetReg(RegBP, v), v);
        uint frame = StackPointer;
        if (level > 0)
        {
            uint bp = StackBig ? _regs[RegBP] : BP;
            for (int i = 1; i < level; i++)
            {
                bp -= (uint)(v >> 3);
                if (!StackBig) bp &= 0xFFFF;
                Push(ReadMem(RegSS, bp, v), v);
            }
            Push(frame, v);
        }
        uint newSp = StackPointer - frameSize;
        if (!StackBig) newSp &= 0xFFFF;
        if (!_legacy) Linear(RegSS, newSp, 8, write: true); // el nuevo tope debe ser accesible
        SetReg(RegBP, v == 32 || bpSize == 32 ? v : 16, frame);
        SetStackPointer(newSp);
    }

    void Leave()
    {
        int v = OpSize;
        uint bp = StackBig ? _regs[RegBP] : BP;
        uint value = ReadMem(RegSS, bp, v);
        SetStackPointer(bp + (uint)(v >> 3));
        SetReg(RegBP, v, value);
    }

    uint PortIn(ushort port, int size)
    {
        CheckIoPermission(port, size);
        return size switch
        {
            8 => Io.In8(port),
            16 => Io.In16(port),
            _ => Io.In16(port) | (uint)Io.In16((ushort)(port + 2)) << 16,
        };
    }

    void PortOut(ushort port, int size, uint value)
    {
        CheckIoPermission(port, size);
        switch (size)
        {
            case 8: Io.Out8(port, (byte)value); break;
            case 16: Io.Out16(port, (ushort)value); break;
            default:
                Io.Out16(port, (ushort)value);
                Io.Out16((ushort)(port + 2), (ushort)(value >> 16));
                break;
        }
    }

    /// <summary>
    /// MOVS/CMPS/STOS/LODS/SCAS/INS/OUTS. Con REP se ejecuta una iteración y se rebobina EIP para
    /// poder atender interrupciones entre iteraciones. Los registros índice siguen el tamaño de dirección.
    /// </summary>
    void StringInstruction(byte op)
    {
        bool rep = _repPrefix != 0;
        if (rep && (_addrSize32 ? _regs[RegCX] : CX) == 0) return;

        int size = (op & 1) == 0 ? 8 : OpSize;
        uint step = (uint)(size >> 3);
        if (GetF(DF)) step = (uint)-(int)step;
        uint mask = AddressMask;
        uint si = _regs[RegSI] & mask, di = _regs[RegDI] & mask;
        bool usesZf = false;

        switch (op & 0xFE)
        {
            case 0xA4:
                WriteMem(RegES, di, size, ReadMem(DataSegment, si, size));
                SetIndex(RegSI, si + step);
                SetIndex(RegDI, di + step);
                break;
            case 0xA6:
            {
                uint a = ReadMem(DataSegment, si, size);
                uint b = ReadMem(RegES, di, size);
                Sub(a, b, 0, size);
                SetIndex(RegSI, si + step);
                SetIndex(RegDI, di + step);
                usesZf = true;
                break;
            }
            case 0xAA:
                WriteMem(RegES, di, size, GetReg(RegAX, size));
                SetIndex(RegDI, di + step);
                break;
            case 0xAC:
                SetReg(RegAX, size, ReadMem(DataSegment, si, size));
                SetIndex(RegSI, si + step);
                break;
            case 0xAE:
                Sub(GetReg(RegAX, size), ReadMem(RegES, di, size), 0, size);
                SetIndex(RegDI, di + step);
                usesZf = true;
                break;
            case 0x6C:
            {
                uint value = PortIn(DX, size);
                WriteMem(RegES, di, size, value);
                SetIndex(RegDI, di + step);
                break;
            }
            case 0x6E:
                PortOut(DX, size, ReadMem(DataSegment, si, size));
                SetIndex(RegSI, si + step);
                break;
        }

        if (!rep) return;

        uint count;
        if (_addrSize32) count = --_regs[RegCX];
        else { count = (ushort)(CX - 1); CX = (ushort)count; }
        if (usesZf)
        {
            bool zf = GetF(ZF);
            if (_repPrefix == 0xF3 && !zf) return;
            if (_repPrefix == 0xF2 && zf) return;
        }
        if (count != 0)
        {
            _repOpcode = op;
            _repEndEip = _eip;
            _eip = _instrEip;
            RepeatPending = true;
        }
    }

    void SetIndex(int reg, uint value)
    {
        if (_addrSize32) _regs[reg] = value;
        else _regs[reg] = (_regs[reg] & 0xFFFF0000) | (value & 0xFFFF);
    }
}
