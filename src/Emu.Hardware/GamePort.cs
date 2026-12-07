using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>
/// Puerto de juegos del PC (201h): dos joysticks analógicos (A y B) con dos ejes y dos botones cada uno.
/// Escribir en el puerto dispara los cuatro monoestables del 558; cada bit de eje (0-3) se queda a 1 lo que tarda en
/// cargarse el condensador a través del potenciómetro: 24,2 µs + 11 µs por kΩ (0-100 kΩ), así que los programas
/// miden la posición contando vueltas de un bucle. Los botones (bits 4-7) están a 0 mientras se pulsan.
/// Sin joystick conectado el condensador no se carga nunca y el bit se queda a 1: así detectan los programas que no hay.
/// La interfaz (otro hilo) fija los ejes y botones con <see cref="SetStick"/> y <see cref="SetButtons"/>.
/// </summary>
public sealed class GamePort : IIoDevice
{
    public const ushort Port = 0x201;

    /// <summary>Duración del pulso en ms con el eje en un extremo (0 kΩ) y por kΩ de resistencia.</summary>
    const double BaseMs = 0.0242, MsPerKOhm = 0.011;

    readonly Func<double> _nowMs;
    readonly double[] _axes = new double[4];   // -1..1: A.X, A.Y, B.X, B.Y
    readonly double[] _ends = new double[4];   // instante (ms) en que cae cada bit de eje
    volatile bool _connectedA, _connectedB;
    volatile int _buttons;                      // bits 0-3: botones pulsados (A1, A2, B1, B2)
    bool _fired;

    public GamePort(Func<double> nowMs) => _nowMs = nowMs;

    public void RegisterPorts(IoBus io) => io.Register(Port, 1, this);

    /// <summary>Hay joystick A / B conectado.</summary>
    public bool ConnectedA => _connectedA;
    public bool ConnectedB => _connectedB;

    /// <summary>Botones pulsados ahora (bit 0 = A1, 1 = A2, 2 = B1, 3 = B2).</summary>
    public int Buttons => _buttons;

    /// <summary>Hilo de la interfaz: posición de un joystick (0 = A, 1 = B), ejes de -1 a 1; o desconectado.</summary>
    public void SetStick(int stick, bool connected, double x, double y)
    {
        lock (_axes)
        {
            _axes[stick * 2] = Math.Clamp(x, -1, 1);
            _axes[stick * 2 + 1] = Math.Clamp(y, -1, 1);
        }
        if (stick == 0) _connectedA = connected;
        else _connectedB = connected;
    }

    /// <summary>Hilo de la interfaz: botones pulsados (bit 0 = A1, 1 = A2, 2 = B1, 3 = B2).</summary>
    public void SetButtons(int pressed) => _buttons = pressed & 0x0F;

    /// <summary>Duración del pulso de un eje en ms (lo que mide el programa).</summary>
    public double PulseMs(int axis)
    {
        double value;
        lock (_axes) value = _axes[axis];
        return BaseMs + MsPerKOhm * (value + 1) * 50; // centro = 50 kΩ
    }

    bool AxisConnected(int axis) => axis < 2 ? _connectedA : _connectedB;

    public byte In8(ushort port)
    {
        double now = _nowMs();
        int value = (~_buttons & 0x0F) << 4;
        for (int axis = 0; axis < 4; axis++)
        {
            // Sin joystick, el monoestable no termina nunca; antes del primer disparo, todo a 0
            bool high = _fired && (!AxisConnected(axis) || now < _ends[axis]);
            if (high) value |= 1 << axis;
        }
        return (byte)value;
    }

    public void Out8(ushort port, byte value)
    {
        double now = _nowMs();
        for (int axis = 0; axis < 4; axis++) _ends[axis] = now + PulseMs(axis);
        _fired = true;
    }
}
