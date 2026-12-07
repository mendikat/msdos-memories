using System.Buffers.Binary;
using System.Numerics;

namespace Emu.Core.X86;

/// <summary>Opcodes de dos bytes (0F xx) del 286 y el 386.</summary>
public sealed partial class Cpu
{
    bool RealOrV86 => !ProtectedMode || Virtual8086;

    void ExecuteTwoByte()
    {
        byte op = Fetch8();
        int v = OpSize;

        if (!_is386 && op > 0x06) throw InvalidOpcodeFault();

        switch (op)
        {
            case 0x00: Group6(); break;
            case 0x01: Group7(); break;
            case 0x02: // LAR
            case 0x03: // LSL
            {
                if (RealOrV86) throw InvalidOpcodeFault();
                DecodeModRm();
                ushort selector = (ushort)ReadRm(16);
                if (TryReadAccessible(selector, forLsl: op == 0x03, out var d))
                {
                    uint value = op == 0x02 ? d.High & 0x00FFFF00 : d.Limit;
                    SetReg(_reg, v, value);
                    SetF(ZF, true);
                }
                else SetF(ZF, false);
                break;
            }
            case 0x08 when _is486: // INVD
            case 0x09 when _is486: // WBINVD
                CheckPrivileged();
                break;

            case 0xB0 when _is486: // CMPXCHG r/m8, r8
            case 0xB1 when _is486: // CMPXCHG r/m, r
            {
                int size = op == 0xB0 ? 8 : v;
                DecodeModRm();
                uint dest = ReadRm(size);
                uint acc = GetReg(RegAX, size);
                Sub(acc, dest, 0, size);
                if (acc == dest) WriteRm(size, GetReg(_reg, size));
                else
                {
                    WriteRm(size, dest); // el 486 escribe siempre el destino
                    SetReg(RegAX, size, dest);
                }
                break;
            }
            case 0xC0 when _is486: // XADD r/m8, r8
            case 0xC1 when _is486: // XADD r/m, r
            {
                int size = op == 0xC0 ? 8 : v;
                DecodeModRm();
                uint dest = ReadRm(size);
                uint sum = Add(dest, GetReg(_reg, size), 0, size);
                SetReg(_reg, size, dest);
                WriteRm(size, sum);
                break;
            }
            case >= 0xC8 and <= 0xCF when _is486: // BSWAP r32
            {
                int r = op & 7;
                uint x = _regs[r];
                // Con operando de 16 bits el resultado no está definido; el 486 deja la mitad baja a cero
                _regs[r] = _opSize32 ? BinaryPrimitives.ReverseEndianness(x) : x & 0xFFFF0000;
                break;
            }

            case 0x06: // CLTS
                CheckPrivileged();
                Cr0 &= ~8u;
                break;

            case 0x20: // MOV r32, CRx
            case 0x21: // MOV r32, DRx
            case 0x22: // MOV CRx, r32
            case 0x23: // MOV DRx, r32
            case 0x24: // MOV r32, TRx
            case 0x26: // MOV TRx, r32
                MoveSystemRegister(op);
                break;

            case >= 0x80 and <= 0x8F:
            {
                uint rel = v == 32 ? Fetch32() : (uint)(short)Fetch16();
                if (Condition(op & 0x0F)) NearJump(_eip + rel);
                break;
            }
            case >= 0x90 and <= 0x9F:
                DecodeModRm();
                WriteRm(8, Condition(op & 0x0F) ? 1u : 0u);
                break;

            case 0xA0: Push(_seg[RegFS], v); break;
            case 0xA1: PopSegment(RegFS); break;
            case 0xA8: Push(_seg[RegGS], v); break;
            case 0xA9: PopSegment(RegGS); break;

            case 0xA3: BitTest(0, v, immediate: false); break;  // BT
            case 0xAB: BitTest(1, v, immediate: false); break;  // BTS
            case 0xB3: BitTest(2, v, immediate: false); break;  // BTR
            case 0xBB: BitTest(3, v, immediate: false); break;  // BTC
            case 0xBA:
            {
                int sub = (PeekCode(0) >> 3) & 7;
                if (sub < 4) throw InvalidOpcodeFault();
                BitTest(sub - 4, v, immediate: true);
                break;
            }

            case 0xA4: DoubleShift(left: true, v, useCl: false); break;
            case 0xA5: DoubleShift(left: true, v, useCl: true); break;
            case 0xAC: DoubleShift(left: false, v, useCl: false); break;
            case 0xAD: DoubleShift(left: false, v, useCl: true); break;

            case 0xAF:
            {
                DecodeModRm();
                uint src = ReadRm(v);
                SetReg(_reg, v, ImulTruncated(GetReg(_reg, v), src, v));
                break;
            }

            case 0xB2: LoadFarPointer(RegSS); break; // LSS
            case 0xB4: LoadFarPointer(RegFS); break; // LFS
            case 0xB5: LoadFarPointer(RegGS); break; // LGS

            case 0xB6: DecodeModRm(); SetReg(_reg, v, ReadRm(8)); break;                         // MOVZX r, r/m8
            case 0xB7: DecodeModRm(); SetReg(_reg, v, ReadRm(16)); break;                        // MOVZX r, r/m16
            case 0xBE: DecodeModRm(); SetReg(_reg, v, (uint)(int)(sbyte)ReadRm(8)); break;       // MOVSX r, r/m8
            case 0xBF: DecodeModRm(); SetReg(_reg, v, (uint)(int)(short)ReadRm(16)); break;      // MOVSX r, r/m16

            case 0xBC: // BSF
            case 0xBD: // BSR
            {
                DecodeModRm();
                uint src = ReadRm(v);
                if (src == 0)
                {
                    SetF(ZF, true);
                }
                else
                {
                    SetF(ZF, false);
                    int index = op == 0xBC ? BitOperations.TrailingZeroCount(src) : 31 - BitOperations.LeadingZeroCount(src);
                    SetReg(_reg, v, (uint)index);
                }
                break;
            }

            default:
                throw InvalidOpcodeFault();
        }
    }

    /// <summary>0F 00: SLDT, STR, LLDT, LTR, VERR, VERW (solo modo protegido).</summary>
    void Group6()
    {
        if (RealOrV86) throw InvalidOpcodeFault();
        DecodeModRm();
        switch (_reg)
        {
            case 0: WriteRm(_eaIsReg ? OpSize : 16, _ldtr); break;
            case 1: WriteRm(_eaIsReg ? OpSize : 16, _tr); break;
            case 2: CheckPrivileged(); LoadLdt((ushort)ReadRm(16)); break;
            case 3: CheckPrivileged(); LoadTaskRegister((ushort)ReadRm(16)); break;
            case 4:
            case 5:
            {
                ushort selector = (ushort)ReadRm(16);
                bool ok = false;
                if (!IsNullSelector(selector) && TryReadDescriptor(selector, out var d) && d.IsSegment)
                {
                    bool privilegeOk = d.Conforming || (_cpl <= d.Dpl && (selector & 3) <= d.Dpl);
                    ok = privilegeOk && (_reg == 4 ? d.Readable : d.Writable);
                }
                SetF(ZF, ok);
                break;
            }
            default:
                throw InvalidOpcodeFault();
        }
    }

    /// <summary>0F 01: SGDT, SIDT, LGDT, LIDT, SMSW, LMSW.</summary>
    void Group7()
    {
        DecodeModRm();
        switch (_reg)
        {
            case 0:
            case 1:
            {
                if (_eaIsReg) throw InvalidOpcodeFault();
                (uint baseAddr, ushort limit) = _reg == 0 ? (_gdtBase, _gdtLimit) : (_idtBase, _idtLimit);
                WriteMem(_eaSeg, _eaOff, 16, limit);
                uint stored = _opSize32 ? baseAddr : _is386 ? baseAddr & 0x00FFFFFF : baseAddr | 0xFF000000;
                WriteMem(_eaSeg, (_eaOff + 2) & AddressMaskForEa, 32, stored);
                break;
            }
            case 2:
            case 3:
            {
                if (_eaIsReg) throw InvalidOpcodeFault();
                CheckPrivileged();
                ushort limit = (ushort)ReadMem(_eaSeg, _eaOff, 16);
                uint baseAddr = ReadMem(_eaSeg, (_eaOff + 2) & AddressMaskForEa, 32);
                if (!_opSize32) baseAddr &= 0x00FFFFFF;
                if (_reg == 2) { _gdtBase = baseAddr; _gdtLimit = limit; }
                else { _idtBase = baseAddr; _idtLimit = limit; }
                break;
            }
            case 4: // SMSW
                WriteRm(_eaIsReg ? OpSize : 16, _is386 ? Cr0 & (_eaIsReg && _opSize32 ? 0xFFFFFFFF : 0xFFFF) : Cr0 | 0xFFF0);
                break;
            case 6: // LMSW: solo los 4 bits bajos, y no puede desactivar PE
            {
                CheckPrivileged();
                uint value = ReadRm(16) & 0x0F;
                if ((Cr0 & 1) != 0) value |= 1;
                SetCr0((Cr0 & ~0x0Fu) | value);
                break;
            }
            case 7 when _is486: // INVLPG
                if (_eaIsReg) throw InvalidOpcodeFault();
                CheckPrivileged();
                FlushTlb();
                break;
            default:
                throw InvalidOpcodeFault();
        }
    }

    void MoveSystemRegister(byte op)
    {
        byte m = Fetch8();
        int reg = (m >> 3) & 7;
        int rm = m & 7;
        CheckPrivileged();

        switch (op)
        {
            case 0x20:
                _regs[rm] = reg switch
                {
                    0 => Cr0,
                    2 => Cr2,
                    3 => Cr3,
                    _ => throw InvalidOpcodeFault(),
                } & 0xFFFFFFFFu;
                break;
            case 0x22:
                switch (reg)
                {
                    case 0: SetCr0(_regs[rm]); break;
                    case 2: Cr2 = _regs[rm]; break;
                    case 3: Cr3 = _regs[rm]; FlushTlb(); break;
                    default: throw InvalidOpcodeFault();
                }
                break;
            case 0x21:
                _regs[rm] = Dr[reg is 4 or 5 ? reg + 2 : reg];
                break;
            case 0x23:
                Dr[reg is 4 or 5 ? reg + 2 : reg] = _regs[rm];
                break;
            case 0x24:
                if (reg < 6) throw InvalidOpcodeFault();
                _regs[rm] = reg == 6 ? _tr6 : _tr7;
                break;
            case 0x26:
                if (reg < 6) throw InvalidOpcodeFault();
                if (reg == 6) _tr6 = _regs[rm]; else _tr7 = _regs[rm];
                break;
        }
    }

    uint _tr6, _tr7;

    void SetCr0(uint value)
    {
        uint old = Cr0;
        // 486: además NE (5), WP (16), AM (18), NW (29) y CD (30)
        Cr0 = (value & (_is486 ? 0xE005003Fu : 0x8000001Fu)) | (_is386 ? 0u : 0xFFF0u) | (_is486 ? 0x10u : 0u); // ET fijo en el 486
        if (((old ^ Cr0) & 0x80000001) != 0) FlushTlb();
        if ((Cr0 & 1) == 0) _cpl = 0;
    }

    bool TryReadDescriptor(ushort selector, out Descriptor d)
    {
        try
        {
            d = ReadDescriptor(selector);
            return true;
        }
        catch (CpuFault)
        {
            d = default;
            return false;
        }
    }

    /// <summary>Descriptor visible para LAR/LSL desde el CPL actual.</summary>
    bool TryReadAccessible(ushort selector, bool forLsl, out Descriptor d)
    {
        d = default;
        if (IsNullSelector(selector) || !TryReadDescriptor(selector, out d)) return false;
        if (!d.IsSegment)
        {
            // Tipos de sistema válidos: TSS, LDT y (solo LAR) puertas
            int t = d.SystemType;
            bool valid = t is 1 or 2 or 3 or 9 or 0xB || (!forLsl && t is 4 or 5 or 0xC);
            if (!valid) return false;
        }
        bool conforming = d.Conforming;
        return conforming || (d.Dpl >= _cpl && d.Dpl >= (selector & 3));
    }

    /// <summary>BT/BTS/BTR/BTC (0 = test, 1 = set, 2 = reset, 3 = complement).</summary>
    void BitTest(int action, int size, bool immediate)
    {
        DecodeModRm();
        uint bitOffset;
        uint offsetAdjust = 0;
        if (immediate)
        {
            bitOffset = Fetch8() & (uint)(size - 1);
        }
        else
        {
            uint raw = GetReg(_reg, size);
            if (_eaIsReg)
            {
                bitOffset = raw & (uint)(size - 1);
            }
            else
            {
                // Con operando en memoria el desplazamiento de bit es con signo y puede salirse del operando
                int signed = size == 16 ? (short)raw : (int)raw;
                int unit = size >> 3;
                offsetAdjust = (uint)((signed >> (size == 16 ? 4 : 5)) * unit);
                bitOffset = (uint)signed & (uint)(size - 1);
            }
        }

        uint address = (_eaOff + offsetAdjust) & AddressMaskForEa;
        uint value = _eaIsReg ? GetReg(_rm, size) : ReadMem(_eaSeg, address, size);
        uint mask = 1u << (int)bitOffset;
        SetF(CF, (value & mask) != 0);
        if (action == 0) return;

        value = action switch
        {
            1 => value | mask,
            2 => value & ~mask,
            _ => value ^ mask,
        };
        if (_eaIsReg) SetReg(_rm, size, value);
        else WriteMem(_eaSeg, address, size, value);
    }

    /// <summary>SHLD/SHRD.</summary>
    void DoubleShift(bool left, int size, bool useCl)
    {
        DecodeModRm();
        int count = (useCl ? CL : Fetch8()) & 0x1F;
        uint dest = ReadRm(size);
        if (count == 0) return;
        uint src = GetReg(_reg, size);
        uint mask = MaskOf(size);
        uint result;
        bool cf;

        if (size == 32)
        {
            if (left)
            {
                result = (dest << count) | (src >> (32 - count));
                cf = ((dest >> (32 - count)) & 1) != 0;
            }
            else
            {
                result = (dest >> count) | (src << (32 - count));
                cf = ((dest >> (count - 1)) & 1) != 0;
            }
        }
        else
        {
            // 16 bits: el 386 desplaza la concatenación de 48 bits dest:src:src (SHLD) o src:src:dest (SHRD),
            // así que con count > 16 el resultado es src rotado (count - 16) posiciones (verificado con la suite).
            if (left)
            {
                ulong combined = ((ulong)dest << 32) | ((ulong)src << 16) | src;
                result = (uint)((combined << count) >> 32) & mask;
                cf = ((combined >> (48 - count)) & 1) != 0;
            }
            else
            {
                ulong combined = ((ulong)src << 32) | ((ulong)src << 16) | dest;
                result = (uint)(combined >> count) & mask;
                cf = ((combined >> (count - 1)) & 1) != 0;
            }
        }

        result &= mask;
        SetF(CF, cf);
        SetF(OF, ((result ^ dest) & SignOf(size)) != 0);
        SetSZP(result, size);
        WriteRm(size, result);
    }
}
