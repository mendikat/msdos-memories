namespace Emu.Core.X86;

/// <summary>
/// Coprocesador matemático x87 integrado del 486DX (opcodes D8-DF y FWAIT). La pila de 8 registros se guarda en
/// <see cref="double"/> (como DOSBox): los formatos de 80 bits se convierten al leer y escribir memoria. Las
/// excepciones del coprocesador se tratan siempre como enmascaradas (lo que hacen los juegos): se anotan en la
/// palabra de estado y el resultado es el valor por defecto (NaN, infinito o el entero indefinido).
/// </summary>
public sealed partial class Cpu
{
    /// <summary>True si la CPU tiene coprocesador (486DX).</summary>
    public bool HasFpu => _is486;

    readonly double[] _fpr = new double[8];   // registros físicos R0-R7
    readonly bool[] _fpEmpty = new bool[8];
    int _fpTop;
    ushort _fpControl = 0x037F;
    ushort _fpStatus;

    // Bits de la palabra de estado
    const ushort FpIE = 0x0001, FpZE = 0x0004, FpSF = 0x0040, FpC0 = 0x0100, FpC1 = 0x0200, FpC2 = 0x0400, FpC3 = 0x4000;
    const ushort FpConditionMask = FpC0 | FpC1 | FpC2 | FpC3;

    void FpuReset()
    {
        _fpControl = 0x037F;
        _fpStatus = 0;
        _fpTop = 0;
        Array.Fill(_fpEmpty, true);
        Array.Clear(_fpr);
    }

    ushort FpuStatusWord => (ushort)((_fpStatus & ~0x3800) | (_fpTop << 11));

    #region Pila

    int Phys(int i) => (_fpTop + i) & 7;

    double ST(int i)
    {
        int p = Phys(i);
        if (_fpEmpty[p])
        {
            // Subdesbordamiento de pila: IE + SF, C1 = 0; el valor es el NaN indefinido
            _fpStatus = (ushort)((_fpStatus | FpIE | FpSF) & ~FpC1);
            return double.NaN;
        }
        return _fpr[p];
    }

    void SetST(int i, double value)
    {
        int p = Phys(i);
        _fpr[p] = value;
        _fpEmpty[p] = false;
    }

    void FpPush(double value)
    {
        int p = (_fpTop - 1) & 7;
        if (!_fpEmpty[p])
        {
            _fpStatus |= FpIE | FpSF | FpC1; // desbordamiento de pila
            value = double.NaN;
        }
        _fpTop = p;
        _fpr[p] = value;
        _fpEmpty[p] = false;
    }

    void FpPop()
    {
        _fpEmpty[_fpTop] = true;
        _fpTop = (_fpTop + 1) & 7;
    }

    #endregion

    #region Memoria

    uint FpEaOffset(int delta) => (_eaOff + (uint)delta) & AddressMaskForEa;

    ulong ReadMem64(int delta = 0) =>
        ReadMem(_eaSeg, FpEaOffset(delta), 32) | (ulong)ReadMem(_eaSeg, FpEaOffset(delta + 4), 32) << 32;

    void WriteMem64(ulong value, int delta = 0)
    {
        WriteMem(_eaSeg, FpEaOffset(delta), 32, (uint)value);
        WriteMem(_eaSeg, FpEaOffset(delta + 4), 32, (uint)(value >> 32));
    }

    double ReadReal32() => BitConverter.Int32BitsToSingle((int)ReadMem(_eaSeg, _eaOff, 32));
    double ReadReal64() => BitConverter.Int64BitsToDouble((long)ReadMem64());

    double ReadReal80(int delta = 0)
    {
        ulong mantissa = ReadMem64(delta);
        ushort se = (ushort)ReadMem(_eaSeg, FpEaOffset(delta + 8), 16);
        return FromExtended(mantissa, se);
    }

    void WriteReal80(double value, int delta = 0)
    {
        var (mantissa, se) = ToExtended(value);
        WriteMem64(mantissa, delta);
        WriteMem(_eaSeg, FpEaOffset(delta + 8), 16, se);
    }

    static double FromExtended(ulong mantissa, ushort signExponent)
    {
        bool negative = (signExponent & 0x8000) != 0;
        int exponent = signExponent & 0x7FFF;
        double value;
        if (exponent == 0x7FFF)
            value = (mantissa << 1) == 0 ? double.PositiveInfinity : double.NaN;
        else if (mantissa == 0)
            value = 0;
        else
            value = Math.ScaleB((double)mantissa, (exponent == 0 ? 1 : exponent) - 16383 - 63);
        return negative ? -value : value;
    }

    static (ulong Mantissa, ushort SignExponent) ToExtended(double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        ushort sign = (ushort)(bits < 0 ? 0x8000 : 0);
        int exponent = (int)((bits >> 52) & 0x7FF);
        ulong fraction = (ulong)bits & 0xFFFFFFFFFFFFF;
        if (exponent == 0x7FF)
            return (fraction == 0 ? 0x8000000000000000 : 0xC000000000000000 | fraction << 11, (ushort)(sign | 0x7FFF));
        if (exponent == 0)
        {
            if (fraction == 0) return (0, sign);
            // Subnormal en double: en 80 bits es un número normal
            int shift = System.Numerics.BitOperations.LeadingZeroCount(fraction) - 11;
            fraction <<= shift;
            exponent = 1 - shift;
            return ((fraction << 11) | 0x8000000000000000, (ushort)(sign | (exponent - 1023 + 16383)));
        }
        return ((fraction << 11) | 0x8000000000000000, (ushort)(sign | (exponent - 1023 + 16383)));
    }

    /// <summary>Redondeo a entero según el campo RC de la palabra de control.</summary>
    double FpRound(double value) => ((_fpControl >> 10) & 3) switch
    {
        0 => Math.Round(value, MidpointRounding.ToEven),
        1 => Math.Floor(value),
        2 => Math.Ceiling(value),
        _ => Math.Truncate(value),
    };

    /// <summary>Entero con signo de <paramref name="bits"/> bits; fuera de rango o NaN: el "entero indefinido" e IE.</summary>
    long FpToInteger(double value, int bits)
    {
        double r = FpRound(value);
        double limit = Math.ScaleB(1.0, bits - 1);
        if (double.IsNaN(r) || r >= limit || r < -limit)
        {
            _fpStatus |= FpIE;
            return long.MinValue >> (64 - bits);
        }
        return (long)r;
    }

    double ReadBcd()
    {
        double value = 0;
        for (int i = 8; i >= 0; i--)
        {
            byte b = (byte)ReadMem(_eaSeg, FpEaOffset(i), 8);
            value = value * 100 + (b >> 4) * 10 + (b & 0x0F);
        }
        bool negative = (ReadMem(_eaSeg, FpEaOffset(9), 8) & 0x80) != 0;
        return negative ? -value : value;
    }

    void WriteBcd(double value)
    {
        double r = FpRound(value);
        if (double.IsNaN(r) || Math.Abs(r) >= 1e18)
        {
            // BCD indefinido
            _fpStatus |= FpIE;
            WriteMem64(0xC000000000000000);
            WriteMem(_eaSeg, FpEaOffset(8), 16, 0xFFFF);
            return;
        }
        ulong n = (ulong)Math.Abs(r);
        for (int i = 0; i < 9; i++)
        {
            byte b = (byte)(n % 10);
            n /= 10;
            b |= (byte)((n % 10) << 4);
            n /= 10;
            WriteMem(_eaSeg, FpEaOffset(i), 8, b);
        }
        WriteMem(_eaSeg, FpEaOffset(9), 8, r < 0 || (r == 0 && double.IsNegative(r)) ? 0x80u : 0u);
    }

    #endregion

    #region Comparaciones y clasificación

    void FpCompare(double a, double b)
    {
        ushort c = double.IsNaN(a) || double.IsNaN(b) ? (ushort)(FpC0 | FpC2 | FpC3)
            : a > b ? (ushort)0
            : a < b ? FpC0
            : FpC3;
        if (c == (FpC0 | FpC2 | FpC3)) _fpStatus |= FpIE;
        _fpStatus = (ushort)((_fpStatus & ~FpConditionMask) | c);
    }

    void FpExamine()
    {
        int p = Phys(0);
        double v = _fpr[p];
        ushort c = _fpEmpty[p] ? (ushort)(FpC3 | FpC0)
            : double.IsNaN(v) ? FpC0
            : double.IsInfinity(v) ? (ushort)(FpC2 | FpC0)
            : v == 0 ? FpC3
            : FpC2; // normal (los subnormales de double son normales en 80 bits)
        if (!_fpEmpty[p] && double.IsNegative(v)) c |= FpC1;
        _fpStatus = (ushort)((_fpStatus & ~FpConditionMask) | c);
    }

    #endregion

    /// <summary>Aritmética del grupo D8/DC/DA/DE: 0 FADD, 1 FMUL, 4 FSUB, 5 FSUBR, 6 FDIV, 7 FDIVR (dest op src).</summary>
    double FpArith(int op, double dest, double src)
    {
        switch (op)
        {
            case 0: return dest + src;
            case 1: return dest * src;
            case 4: return dest - src;
            case 5: return src - dest;
            case 6:
                if (src == 0 && !double.IsNaN(dest) && dest != 0) _fpStatus |= FpZE;
                return dest / src;
            default:
                if (dest == 0 && !double.IsNaN(src) && src != 0) _fpStatus |= FpZE;
                return src / dest;
        }
    }

    void ExecuteFpu(byte op)
    {
        DecodeModRm();
        int reg = _reg;
        if (!_eaIsReg)
        {
            ExecuteFpuMemory(op, reg);
            return;
        }

        int i = _rm;
        switch (op)
        {
            case 0xD8: // FADD..FDIVR ST(0), ST(i)
                if (reg is 2 or 3)
                {
                    FpCompare(ST(0), ST(i));
                    if (reg == 3) FpPop();
                }
                else SetST(0, FpArith(reg, ST(0), ST(i)));
                break;

            case 0xD9:
                ExecuteD9Register(reg, i);
                break;

            case 0xDA:
                if (reg == 5 && i == 1) // FUCOMPP
                {
                    FpCompare(ST(0), ST(1));
                    FpPop();
                    FpPop();
                }
                else throw InvalidOpcodeFault();
                break;

            case 0xDB:
                if (reg != 4) throw InvalidOpcodeFault();
                switch (i)
                {
                    case 0: case 1: case 4: break;             // FNENI, FNDISI, FNSETPM: sin efecto desde el 387
                    case 2: _fpStatus &= 0x7F00; break;         // FNCLEX
                    case 3: FpuReset(); break;                  // FNINIT
                    default: throw InvalidOpcodeFault();
                }
                break;

            case 0xDC: // ST(i) = ST(i) op ST(0), con SUB/SUBR y DIV/DIVR intercambiados
            case 0xDE: // ... y extrae (FADDP, FMULP, FSUBRP, FSUBP, FDIVRP, FDIVP)
                if (reg is 2 or 3)
                {
                    // DC D0/D8 y DE D0: alias de FCOM/FCOMP; DE D9: FCOMPP
                    bool compp = op == 0xDE && reg == 3;
                    if (compp && i != 1) throw InvalidOpcodeFault();
                    FpCompare(ST(0), ST(i));
                    if (reg == 3 || op == 0xDE) FpPop();
                    if (compp) FpPop();
                }
                else
                {
                    int arith = reg >= 4 ? reg ^ 1 : reg;
                    SetST(i, FpArith(arith, ST(i), ST(0)));
                    if (op == 0xDE) FpPop();
                }
                break;

            case 0xDD:
                switch (reg)
                {
                    case 0: _fpEmpty[Phys(i)] = true; break;              // FFREE
                    case 1: FpExchange(i); break;                          // FXCH (alias)
                    case 2: SetST(i, ST(0)); break;                        // FST ST(i)
                    case 3: SetST(i, ST(0)); FpPop(); break;               // FSTP ST(i)
                    case 4: FpCompare(ST(0), ST(i)); break;                // FUCOM
                    case 5: FpCompare(ST(0), ST(i)); FpPop(); break;       // FUCOMP
                    default: throw InvalidOpcodeFault();
                }
                break;

            default: // DF
                switch (reg)
                {
                    case 0: _fpEmpty[Phys(i)] = true; FpPop(); break;      // FFREEP (no documentada)
                    case 1: FpExchange(i); break;
                    case 2: case 3: SetST(i, ST(0)); FpPop(); break;       // FSTP (alias)
                    case 4 when i == 0: AX = FpuStatusWord; break;         // FNSTSW AX
                    default: throw InvalidOpcodeFault();
                }
                break;
        }
    }

    void FpExchange(int i)
    {
        double a = ST(0), b = ST(i);
        SetST(0, b);
        SetST(i, a);
    }

    void ExecuteD9Register(int reg, int i)
    {
        switch (reg)
        {
            case 0: FpPush(ST(i)); return;                     // FLD ST(i)
            case 1: FpExchange(i); return;                     // FXCH
            case 2:
                if (i != 0) throw InvalidOpcodeFault();
                return;                                        // FNOP
            case 3: SetST(i, ST(0)); FpPop(); return;          // FSTP1 (no documentada)
        }

        int code = reg << 3 | i;
        double x;
        switch (code)
        {
            case 0x20: SetST(0, -ST(0)); break;                           // FCHS
            case 0x21: SetST(0, Math.Abs(ST(0))); break;                  // FABS
            case 0x24: FpCompare(ST(0), 0.0); break;                      // FTST
            case 0x25: FpExamine(); break;                                // FXAM
            case 0x28: FpPush(1.0); break;                                // FLD1
            case 0x29: FpPush(Math.Log2(10)); break;                      // FLDL2T
            case 0x2A: FpPush(Math.Log2(Math.E)); break;                  // FLDL2E
            case 0x2B: FpPush(Math.PI); break;                            // FLDPI
            case 0x2C: FpPush(Math.Log10(2)); break;                      // FLDLG2
            case 0x2D: FpPush(Math.Log(2)); break;                        // FLDLN2
            case 0x2E: FpPush(0.0); break;                                // FLDZ
            case 0x30: SetST(0, Math.Pow(2, ST(0)) - 1); break;           // F2XM1
            case 0x31:                                                    // FYL2X
                SetST(1, ST(1) * Math.Log2(ST(0)));
                FpPop();
                break;
            case 0x32:                                                    // FPTAN
                SetST(0, Math.Tan(ST(0)));
                FpPush(1.0);
                _fpStatus &= unchecked((ushort)~FpC2);
                break;
            case 0x33:                                                    // FPATAN
                SetST(1, Math.Atan2(ST(1), ST(0)));
                FpPop();
                break;
            case 0x34:                                                    // FXTRACT
            {
                x = ST(0);
                if (x == 0 || double.IsInfinity(x) || double.IsNaN(x))
                {
                    if (x == 0) _fpStatus |= FpZE;
                    SetST(0, x == 0 ? double.NegativeInfinity : x);
                    FpPush(x);
                    break;
                }
                int e = Math.ILogB(x);
                SetST(0, e);
                FpPush(Math.ScaleB(x, -e));
                break;
            }
            case 0x35:                                                    // FPREM1
            case 0x38:                                                    // FPREM
            {
                // FPREM trunca el cociente (el resto tiene el signo del dividendo, como fmod); FPREM1 lo redondea (IEEE)
                double a = ST(0), b = ST(1);
                bool truncate = code == 0x38;
                double q = truncate ? Math.Truncate(a / b) : Math.Round(a / b, MidpointRounding.ToEven);
                SetST(0, truncate ? a % b : Math.IEEERemainder(a, b));
                long qi = double.IsFinite(q) ? (long)Math.Abs(q % 8) : 0;
                ushort c = 0;
                if ((qi & 4) != 0) c |= FpC0;
                if ((qi & 2) != 0) c |= FpC3;
                if ((qi & 1) != 0) c |= FpC1;
                _fpStatus = (ushort)((_fpStatus & ~FpConditionMask) | c); // C2 = 0: reducción completa
                break;
            }
            case 0x36: _fpTop = (_fpTop - 1) & 7; break;                  // FDECSTP
            case 0x37: _fpTop = (_fpTop + 1) & 7; break;                  // FINCSTP
            case 0x39:                                                    // FYL2XP1
                SetST(1, ST(1) * Math.Log2(ST(0) + 1));
                FpPop();
                break;
            case 0x3A:                                                    // FSQRT
                x = ST(0);
                if (x < 0) _fpStatus |= FpIE;
                SetST(0, Math.Sqrt(x));
                break;
            case 0x3B:                                                    // FSINCOS
                x = ST(0);
                SetST(0, Math.Sin(x));
                FpPush(Math.Cos(x));
                _fpStatus &= unchecked((ushort)~FpC2);
                break;
            case 0x3C: SetST(0, FpRound(ST(0))); break;                   // FRNDINT
            case 0x3D:                                                    // FSCALE
            {
                double s = Math.Truncate(ST(1));
                int n = double.IsNaN(s) ? 0 : (int)Math.Clamp(s, -100000, 100000);
                SetST(0, double.IsNaN(s) ? double.NaN : Math.ScaleB(ST(0), n));
                break;
            }
            case 0x3E: SetST(0, Math.Sin(ST(0))); _fpStatus &= unchecked((ushort)~FpC2); break; // FSIN
            case 0x3F: SetST(0, Math.Cos(ST(0))); _fpStatus &= unchecked((ushort)~FpC2); break; // FCOS
            default: throw InvalidOpcodeFault();
        }
    }

    void ExecuteFpuMemory(byte op, int reg)
    {
        switch (op)
        {
            case 0xD8: FpMemoryArith(reg, ReadReal32()); break;
            case 0xDC: FpMemoryArith(reg, ReadReal64()); break;
            case 0xDA: FpMemoryArith(reg, (int)ReadMem(_eaSeg, _eaOff, 32)); break;
            case 0xDE: FpMemoryArith(reg, (short)ReadMem(_eaSeg, _eaOff, 16)); break;

            case 0xD9:
                switch (reg)
                {
                    case 0: FpPush(ReadReal32()); break;                                                   // FLD m32
                    case 2: WriteMem(_eaSeg, _eaOff, 32, (uint)BitConverter.SingleToInt32Bits((float)ST(0))); break; // FST m32
                    case 3: WriteMem(_eaSeg, _eaOff, 32, (uint)BitConverter.SingleToInt32Bits((float)ST(0))); FpPop(); break;
                    case 4: FpLoadEnvironment(); break;                                                    // FLDENV
                    case 5: _fpControl = (ushort)(ReadMem(_eaSeg, _eaOff, 16) | 0x0040); break;           // FLDCW
                    case 6: FpStoreEnvironment(); break;                                                   // FNSTENV
                    case 7: WriteMem(_eaSeg, _eaOff, 16, _fpControl); break;                              // FNSTCW
                    default: throw InvalidOpcodeFault();
                }
                break;

            case 0xDB:
                switch (reg)
                {
                    case 0: FpPush((int)ReadMem(_eaSeg, _eaOff, 32)); break;                              // FILD m32
                    case 2: WriteMem(_eaSeg, _eaOff, 32, (uint)FpToInteger(ST(0), 32)); break;            // FIST m32
                    case 3: WriteMem(_eaSeg, _eaOff, 32, (uint)FpToInteger(ST(0), 32)); FpPop(); break;   // FISTP m32
                    case 5: FpPush(ReadReal80()); break;                                                   // FLD m80
                    case 7: WriteReal80(ST(0)); FpPop(); break;                                            // FSTP m80
                    default: throw InvalidOpcodeFault();
                }
                break;

            case 0xDD:
                switch (reg)
                {
                    case 0: FpPush(ReadReal64()); break;                                                   // FLD m64
                    case 2: WriteMem64((ulong)BitConverter.DoubleToInt64Bits(ST(0))); break;              // FST m64
                    case 3: WriteMem64((ulong)BitConverter.DoubleToInt64Bits(ST(0))); FpPop(); break;     // FSTP m64
                    case 4: FpRestore(); break;                                                            // FRSTOR
                    case 6: FpSave(); break;                                                               // FNSAVE
                    case 7: WriteMem(_eaSeg, _eaOff, 16, FpuStatusWord); break;                           // FNSTSW m16
                    default: throw InvalidOpcodeFault();
                }
                break;

            default: // DF
                switch (reg)
                {
                    case 0: FpPush((short)ReadMem(_eaSeg, _eaOff, 16)); break;                            // FILD m16
                    case 2: WriteMem(_eaSeg, _eaOff, 16, (uint)FpToInteger(ST(0), 16)); break;            // FIST m16
                    case 3: WriteMem(_eaSeg, _eaOff, 16, (uint)FpToInteger(ST(0), 16)); FpPop(); break;   // FISTP m16
                    case 4: FpPush(ReadBcd()); break;                                                      // FBLD
                    case 5: FpPush((long)ReadMem64()); break;                                              // FILD m64
                    case 6: WriteBcd(ST(0)); FpPop(); break;                                               // FBSTP
                    case 7: WriteMem64((ulong)FpToInteger(ST(0), 64)); FpPop(); break;                    // FISTP m64
                    default: throw InvalidOpcodeFault();
                }
                break;
        }
    }

    void FpMemoryArith(int reg, double src)
    {
        if (reg is 2 or 3)
        {
            FpCompare(ST(0), src);
            if (reg == 3) FpPop();
        }
        else SetST(0, FpArith(reg, ST(0), src));
    }

    #region Entorno y estado completo

    ushort FpuTagWord()
    {
        int tags = 0;
        for (int p = 0; p < 8; p++)
        {
            int tag = _fpEmpty[p] ? 3 : _fpr[p] == 0 ? 1 : double.IsFinite(_fpr[p]) ? 0 : 2;
            tags |= tag << (p * 2);
        }
        return (ushort)tags;
    }

    /// <summary>Tamaño del entorno: 28 bytes con operando de 32 bits, 14 con 16 bits.</summary>
    int FpEnvironmentSize => _opSize32 ? 28 : 14;

    void FpStoreEnvironment()
    {
        // Los punteros a la última instrucción y al último operando se guardan a cero
        int step = _opSize32 ? 4 : 2;
        int size = _opSize32 ? 32 : 16;
        WriteMem(_eaSeg, FpEaOffset(0), size, _fpControl | (_opSize32 ? 0xFFFF0000 : 0));
        WriteMem(_eaSeg, FpEaOffset(step), size, FpuStatusWord | (_opSize32 ? 0xFFFF0000 : 0));
        WriteMem(_eaSeg, FpEaOffset(step * 2), size, FpuTagWord() | (_opSize32 ? 0xFFFF0000 : 0));
        for (int k = 3; k < 7; k++) WriteMem(_eaSeg, FpEaOffset(step * k), size, 0);
        _fpControl |= 0x3F; // FNSTENV enmascara todas las excepciones
    }

    void FpLoadEnvironment()
    {
        int step = _opSize32 ? 4 : 2;
        _fpControl = (ushort)(ReadMem(_eaSeg, FpEaOffset(0), 16) | 0x0040);
        ushort status = (ushort)ReadMem(_eaSeg, FpEaOffset(step), 16);
        ushort tags = (ushort)ReadMem(_eaSeg, FpEaOffset(step * 2), 16);
        _fpTop = (status >> 11) & 7;
        _fpStatus = (ushort)(status & ~0x3800);
        for (int p = 0; p < 8; p++) _fpEmpty[p] = ((tags >> (p * 2)) & 3) == 3;
    }

    void FpSave()
    {
        FpStoreEnvironment();
        int envSize = FpEnvironmentSize;
        for (int i = 0; i < 8; i++)
        {
            int p = Phys(i);
            WriteReal80(_fpEmpty[p] ? 0 : _fpr[p], envSize + i * 10);
        }
        FpuReset();
    }

    void FpRestore()
    {
        FpLoadEnvironment();
        int envSize = FpEnvironmentSize;
        for (int i = 0; i < 8; i++) _fpr[Phys(i)] = ReadReal80(envSize + i * 10);
    }

    #endregion
}
