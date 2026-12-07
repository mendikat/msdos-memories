using System.Runtime.CompilerServices;

namespace Emu.Core.X86;

public sealed partial class Cpu
{
    // PF de cada valor del byte bajo (0 o PF), para sumarlo a los flags sin saltos
    static readonly byte[] ParityFlag = BuildParityTable();

    static byte[] BuildParityTable()
    {
        var table = new byte[256];
        for (int i = 0; i < 256; i++) table[i] = (System.Numerics.BitOperations.PopCount((uint)i) & 1) == 0 ? (byte)PF : (byte)0;
        return table;
    }

    const uint ArithFlags = CF | PF | AF | ZF | SF | OF;

    /// <summary>ZF, SF y PF de un resultado ya recortado a <paramref name="size"/> bits, sin saltos.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint SzpOf(uint r, int size) =>
        (r == 0 ? ZF : 0) | ((r >> (size - 1)) & 1) << 7 | ParityFlag[r & 0xFF];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint MaskOf(int size) => size == 32 ? 0xFFFFFFFFu : (1u << size) - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint SignOf(int size) => 1u << (size - 1);

    void SetSZP(uint result, int size) =>
        _flags = (_flags & ~(ZF | SF | PF)) | SzpOf(result & MaskOf(size), size);

    /// <summary>Operaciones del grupo 1: 0 ADD, 1 OR, 2 ADC, 3 SBB, 4 AND, 5 SUB, 6 XOR, 7 CMP.</summary>
    uint Alu(int op, uint a, uint b, int size) => op switch
    {
        0 => Add(a, b, 0, size),
        1 => Logic(a | b, size),
        2 => Add(a, b, _flags & CF, size),
        3 => Sub(a, b, _flags & CF, size),
        4 => Logic(a & b, size),
        5 => Sub(a, b, 0, size),
        6 => Logic(a ^ b, size),
        _ => Sub(a, b, 0, size),
    };

    // Los flags se calculan sin saltos y se escriben de una vez: es el camino más caliente del intérprete
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    uint Add(uint a, uint b, uint carry, int size)
    {
        uint mask = MaskOf(size);
        ulong full = (ulong)a + b + carry;
        uint r = (uint)full & mask;
        uint f = (full > mask ? CF : 0)
               | ((a ^ b ^ r) & AF)
               | (((a ^ r) & (b ^ r)) >> (size - 1) & 1) << 11
               | SzpOf(r, size);
        _flags = (_flags & ~ArithFlags) | f;
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    uint Sub(uint a, uint b, uint borrow, int size)
    {
        uint r = (a - b - borrow) & MaskOf(size);
        uint f = ((ulong)a < (ulong)b + borrow ? CF : 0)
               | ((a ^ b ^ r) & AF)
               | (((a ^ b) & (a ^ r)) >> (size - 1) & 1) << 11
               | SzpOf(r, size);
        _flags = (_flags & ~ArithFlags) | f;
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    uint Logic(uint r, int size)
    {
        r &= MaskOf(size);
        _flags = (_flags & ~ArithFlags) | SzpOf(r, size);
        return r;
    }

    uint Inc(uint v, int size)
    {
        uint cf = _flags & CF;
        uint r = Add(v, 1, 0, size);
        _flags = (_flags & ~CF) | cf;
        return r;
    }

    uint Dec(uint v, int size)
    {
        uint cf = _flags & CF;
        uint r = Sub(v, 1, 0, size);
        _flags = (_flags & ~CF) | cf;
        return r;
    }

    /// <summary>
    /// Desplazamientos y rotaciones del grupo 2 (0 ROL, 1 ROR, 2 RCL, 3 RCR, 4 SHL, 5 SHR, 6 SETMO/SAL, 7 SAR).
    /// Se itera bit a bit, igual que el microcódigo del 8086: con contador mayor que 1, OF y CF salen del último paso.
    /// </summary>
    uint Shift(int op, uint v, int count, int size)
    {
        if (count == 0) return v;

        uint mask = MaskOf(size);
        uint sign = SignOf(size);

        if (_is386 && op is 4 or 5 && count > size)
        {
            // 386: SHL/SHR de 8/16 bits con contador > ancho (indefinido según Intel). Observado en la suite:
            // resultado 0; CF = bit 0 (SHL) o bit alto (SHR) solo si el contador es múltiplo del ancho, si no 0;
            // en SHL, OF = CF.
            bool carry = count % size == 0 && ((op == 4 ? v : v >> (size - 1)) & 1) != 0;
            SetF(CF, carry);
            SetF(OF, op == 4 && carry);
            SetSZP(0, size);
            _flags &= ~AF;
            return 0;
        }

        if (op == 6 && Model == CpuModel.I8086)
        {
            // SETMO/SETMOC (no documentada): el resultado son todo unos.
            _flags &= ~(CF | OF | AF);
            SetSZP(mask, size);
            return mask;
        }

        if (count <= 31 && op != 2 && op != 3 && (op is 0 or 1 or 7 || count <= size))
            return ShiftDirect(op, v & mask, count, size);

        bool cf = GetF(CF);
        bool of = GetF(OF);
        for (int i = 0; i < count; i++)
        {
            switch (op)
            {
                case 0: // ROL
                    cf = (v & sign) != 0;
                    v = ((v << 1) | (cf ? 1u : 0)) & mask;
                    of = cf ^ ((v & sign) != 0);
                    break;
                case 1: // ROR
                    cf = (v & 1) != 0;
                    v = (v >> 1) | (cf ? sign : 0);
                    of = ((v ^ (v << 1)) & sign) != 0;
                    break;
                case 2: // RCL
                {
                    bool outBit = (v & sign) != 0;
                    v = ((v << 1) | (cf ? 1u : 0)) & mask;
                    cf = outBit;
                    of = cf ^ ((v & sign) != 0);
                    break;
                }
                case 3: // RCR
                {
                    bool outBit = (v & 1) != 0;
                    v = (v >> 1) | (cf ? sign : 0);
                    cf = outBit;
                    of = ((v ^ (v << 1)) & sign) != 0;
                    break;
                }
                case 4: // SHL
                case 6: // SAL (alias en 186+)
                    cf = (v & sign) != 0;
                    v = (v << 1) & mask;
                    of = cf ^ ((v & sign) != 0);
                    break;
                case 5: // SHR
                    of = (v & sign) != 0;
                    cf = (v & 1) != 0;
                    v >>= 1;
                    break;
                default: // SAR
                    cf = (v & 1) != 0;
                    v = (v >> 1) | (v & sign);
                    of = false;
                    break;
            }
        }

        SetF(CF, cf);
        SetF(OF, of);
        if (op >= 4)
        {
            SetSZP(v, size);
            _flags &= ~AF;
        }
        return v;
    }

    /// <summary>
    /// ROL, ROR, SHL/SAL, SHR y SAR sin iterar: da los mismos resultados y flags que el bucle bit a bit de
    /// <see cref="Shift"/> (CF y OF del último paso). Requiere 1 ≤ count ≤ 31 y, en SHL/SHR, count ≤ size.
    /// </summary>
    uint ShiftDirect(int op, uint v, int count, int size)
    {
        uint mask = MaskOf(size);
        int top = size - 1;
        uint r, cf, of;
        switch (op)
        {
            case 0: // ROL
            {
                int n = count % size;
                r = n == 0 ? v : ((v << n) | (v >> (size - n))) & mask;
                cf = r & 1;
                of = cf ^ (r >> top & 1);
                _flags = (_flags & ~(CF | OF)) | cf | of << 11;
                return r;
            }
            case 1: // ROR
            {
                int n = count % size;
                r = n == 0 ? v : ((v >> n) | (v << (size - n))) & mask;
                cf = r >> top & 1;
                of = cf ^ (r >> (top - 1) & 1);
                _flags = (_flags & ~(CF | OF)) | cf | of << 11;
                return r;
            }
            case 4: // SHL
            case 6: // SAL
                r = (uint)(((ulong)v << count) & mask);
                cf = v >> (size - count) & 1;
                of = cf ^ (r >> top & 1);
                break;
            case 5: // SHR
                r = v >> count;
                cf = v >> (count - 1) & 1;
                of = v >> (count - 1) >> top & 1;
                break;
            default: // SAR
            {
                int signed = (int)(v << (32 - size)) >> (32 - size);
                r = (uint)(signed >> count) & mask;
                cf = (uint)(signed >> (count - 1)) & 1;
                of = 0;
                break;
            }
        }
        _flags = (_flags & ~(CF | OF | AF | ZF | SF | PF)) | cf | of << 11 | SzpOf(r, size);
        return r;
    }

    void Mul(uint v, int size)
    {
        bool high;
        if (size == 8)
        {
            uint r = AL * v;
            AX = (ushort)r;
            high = (r & 0xFF00) != 0;
        }
        else if (size == 16)
        {
            uint r = AX * v;
            AX = (ushort)r;
            DX = (ushort)(r >> 16);
            high = DX != 0;
        }
        else
        {
            ulong r = (ulong)_regs[RegAX] * v;
            _regs[RegAX] = (uint)r;
            _regs[RegDX] = (uint)(r >> 32);
            high = _regs[RegDX] != 0;
        }
        SetF(CF, high);
        SetF(OF, high);
    }

    void Imul(uint v, int size)
    {
        bool overflow;
        if (size == 8)
        {
            int r = (sbyte)AL * (sbyte)(byte)v;
            AX = (ushort)r;
            overflow = r != (sbyte)r;
        }
        else if (size == 16)
        {
            int r = (short)AX * (short)(ushort)v;
            AX = (ushort)r;
            DX = (ushort)(r >> 16);
            overflow = r != (short)r;
        }
        else
        {
            long r = (long)(int)_regs[RegAX] * (int)v;
            _regs[RegAX] = (uint)r;
            _regs[RegDX] = (uint)((ulong)r >> 32);
            overflow = r != (int)r;
        }
        SetF(CF, overflow);
        SetF(OF, overflow);
    }

    /// <summary>IMUL de dos y tres operandos (186+): resultado truncado al tamaño del destino.</summary>
    uint ImulTruncated(uint a, uint b, int size)
    {
        bool overflow;
        uint result;
        if (size == 16)
        {
            int r = (short)(ushort)a * (short)(ushort)b;
            overflow = r != (short)r;
            result = (ushort)r;
        }
        else
        {
            long r = (long)(int)a * (int)b;
            overflow = r != (int)r;
            result = (uint)r;
        }
        SetF(CF, overflow);
        SetF(OF, overflow);
        return result;
    }

    /// <summary>
    /// Excepción de división. En el 8086 se apila la dirección de la instrucción siguiente; en el 186 la
    /// de la propia instrucción; en 286+ es un fallo normal (reiniciable).
    /// </summary>
    void DivideError()
    {
        if (!_legacy) throw new CpuFault(0);
        if (Model == CpuModel.I80186) _eip = _instrEip;
        DeliverReal(0);
    }

    void Div(uint v, int size)
    {
        if (v == 0) { DivideError(); return; }
        if (size == 8)
        {
            uint dividend = AX;
            uint q = dividend / v;
            if (q > 0xFF) { DivideError(); return; }
            AH = (byte)(dividend % v);
            AL = (byte)q;
        }
        else if (size == 16)
        {
            uint dividend = ((uint)DX << 16) | AX;
            uint q = dividend / v;
            if (q > 0xFFFF) { DivideError(); return; }
            DX = (ushort)(dividend % v);
            AX = (ushort)q;
        }
        else
        {
            ulong dividend = ((ulong)_regs[RegDX] << 32) | _regs[RegAX];
            ulong q = dividend / v;
            if (q > 0xFFFFFFFF) { DivideError(); return; }
            _regs[RegDX] = (uint)(dividend % v);
            _regs[RegAX] = (uint)q;
        }
    }

    void Idiv(uint v, int size)
    {
        // El 8086 no admite el cociente mínimo (-128 / -32768); el 186+ sí.
        bool strictRange = Model == CpuModel.I8086;
        // En el 8086 un prefijo REP delante de IDIV invierte el signo del cociente.
        bool negate = Model == CpuModel.I8086 && _repPrefix != 0;

        if (size == 8)
        {
            int divisor = (sbyte)(byte)v;
            if (divisor == 0) { DivideError(); return; }
            int dividend = (short)AX;
            int q = dividend / divisor;
            int r = dividend % divisor;
            if (q > 127 || q < (strictRange ? -127 : -128)) { DivideError(); return; }
            if (negate) q = -q;
            AH = (byte)r;
            AL = (byte)q;
        }
        else if (size == 16)
        {
            long divisor = (short)(ushort)v;
            if (divisor == 0) { DivideError(); return; }
            long dividend = (int)(((uint)DX << 16) | AX);
            long q = dividend / divisor;
            long r = dividend % divisor;
            if (q > 32767 || q < (strictRange ? -32767 : -32768)) { DivideError(); return; }
            if (negate) q = -q;
            DX = (ushort)r;
            AX = (ushort)q;
        }
        else
        {
            long divisor = (int)v;
            if (divisor == 0) { DivideError(); return; }
            long dividend = (long)(((ulong)_regs[RegDX] << 32) | _regs[RegAX]);
            if (dividend == long.MinValue && divisor == -1) { DivideError(); return; }
            long q = dividend / divisor;
            long r = dividend % divisor;
            if (q > int.MaxValue || q < int.MinValue) { DivideError(); return; }
            _regs[RegDX] = (uint)r;
            _regs[RegAX] = (uint)q;
        }
    }

    void Daa()
    {
        byte oldAl = AL;
        bool oldCf = GetF(CF);
        bool oldAf = GetF(AF);
        byte al = oldAl;

        if ((al & 0x0F) > 9 || oldAf)
        {
            al += 6;
            SetF(AF, true);
        }
        else SetF(AF, false);

        // En el 8086 el umbral depende de AF: 0x9F en vez de 0x99.
        byte threshold = (byte)(Model == CpuModel.I8086 && oldAf ? 0x9F : 0x99);
        if (oldAl > threshold || oldCf)
        {
            al += 0x60;
            SetF(CF, true);
        }
        else SetF(CF, false);

        AL = al;
        SetSZP(al, 8);
        SetF(OF, (~oldAl & al & 0x80) != 0);
    }

    void Das()
    {
        byte oldAl = AL;
        bool oldCf = GetF(CF);
        bool oldAf = GetF(AF);
        byte al = oldAl;

        if ((al & 0x0F) > 9 || oldAf)
        {
            al -= 6;
            SetF(AF, true);
        }
        else SetF(AF, false);

        if (!_legacy)
        {
            // 286+: el préstamo del primer ajuste también pone CF, y el segundo ajuste no lo borra
            bool cf = (oldAl & 0x0F) > 9 || oldAf ? oldCf || oldAl < 6 : false;
            if (oldAl > 0x99 || oldCf)
            {
                al -= 0x60;
                cf = true;
            }
            SetF(CF, cf);
        }
        else
        {
            byte threshold = (byte)(Model == CpuModel.I8086 && oldAf ? 0x9F : 0x99);
            if (oldAl > threshold || oldCf)
            {
                al -= 0x60;
                SetF(CF, true);
            }
            else SetF(CF, false);
        }

        AL = al;
        SetSZP(al, 8);
        SetF(OF, (oldAl & ~al & 0x80) != 0);
    }

    void Aaa()
    {
        if ((AL & 0x0F) > 9 || GetF(AF))
        {
            if (Model >= CpuModel.I80286) AX += 0x106;
            else { AL += 6; AH += 1; }
            SetF(AF, true);
            SetF(CF, true);
        }
        else
        {
            SetF(AF, false);
            SetF(CF, false);
        }
        AL &= 0x0F;
    }

    void Aas()
    {
        if ((AL & 0x0F) > 9 || GetF(AF))
        {
            if (Model >= CpuModel.I80286) { AX -= 6; AH -= 1; }
            else { AL -= 6; AH -= 1; }
            SetF(AF, true);
            SetF(CF, true);
        }
        else
        {
            SetF(AF, false);
            SetF(CF, false);
        }
        AL &= 0x0F;
    }

    void Aam(byte divisor)
    {
        if (divisor == 0)
        {
            // El 8088 deja SZP como si el resultado fuera 0 antes de lanzar la excepción;
            // el 386 deja SF/ZF/PF calculados sobre AL >> 1 (observado en la suite).
            if (_legacy)
            {
                _flags &= ~(CF | AF | OF);
                SetSZP(0, 8);
            }
            else
            {
                SetSZP((uint)(AL >> 1), 8);
            }
            DivideError();
            return;
        }
        byte al = AL;
        AH = (byte)(al / divisor);
        AL = (byte)(al % divisor);
        SetSZP(AL, 8);
    }

    void Aad(byte multiplier)
    {
        // El 8086 lo hace con la ALU como una suma: OF/AF/CF salen de AL + AH*imm.
        byte product = (byte)(AH * multiplier);
        AL = (byte)Add(AL, product, 0, 8);
        AH = 0;
    }

    bool Condition(int cc)
    {
        bool r = (cc >> 1) switch
        {
            0 => GetF(OF),
            1 => GetF(CF),
            2 => GetF(ZF),
            3 => GetF(CF) || GetF(ZF),
            4 => GetF(SF),
            5 => GetF(PF),
            6 => GetF(SF) != GetF(OF),
            _ => GetF(ZF) || GetF(SF) != GetF(OF),
        };
        return (cc & 1) != 0 ? !r : r;
    }
}
