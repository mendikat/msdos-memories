using System.Runtime.InteropServices;
using Emu.Config;
using Emu.Hardware;
using Emu.Machine;
using Emu.Machine.Input;

namespace Emu.App;

/// <summary>
/// Mandos XInput (Xbox y compatibles) como joystick del PC: el primer mando es el joystick A (stick izquierdo, botones
/// A y B) y, con los botones X e Y y el stick derecho, también el B, como los joysticks de 4 botones. Un segundo
/// mando, si lo hay, es el joystick B. Los botones con una tecla asignada (<see cref="InputConfig.PadKeys"/>) pulsan
/// esa tecla en lugar del botón del joystick. Se sondea en el hilo de la interfaz, con cada fotograma.
/// </summary>
sealed class Gamepad
{
    const float DeadZone = 0.24f;
    const int MaxPads = 4;

    readonly Dictionary<string, string> _keysDown = []; // botón → tecla que tiene pulsada
    bool _available = true;
    int _connectedMask;
    long _nextScan;

    /// <summary>Nombres de los mandos conectados ahora (para el menú).</summary>
    public int ConnectedCount => System.Numerics.BitOperations.PopCount((uint)_connectedMask);

    /// <summary>XInput no está disponible en este Windows.</summary>
    public bool Unavailable => !_available;

    /// <summary>
    /// Lee los mandos y actualiza el joystick y las teclas de <paramref name="machine"/>. <paramref name="active"/>:
    /// la ventana tiene el foco (si no, se sueltan las teclas y el joystick queda en reposo).
    /// </summary>
    public void Poll(PcMachine machine, InputConfig config, bool active)
    {
        if (!_available) return;
        var pads = new List<XInputGamepad>();
        try
        {
            // Los mandos que no están conectados tardan en contestar: se buscan nuevos una vez por segundo
            long now = Environment.TickCount64;
            bool scan = now >= _nextScan;
            if (scan) _nextScan = now + 1000;
            for (int i = 0; i < MaxPads; i++)
            {
                if (!scan && (_connectedMask & (1 << i)) == 0) continue;
                if (XInputGetState(i, out var state) == 0)
                {
                    _connectedMask |= 1 << i;
                    pads.Add(state.Gamepad);
                }
                else _connectedMask &= ~(1 << i);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _available = false;
            return;
        }

        var port = machine.GamePort;
        if (!config.UseGamepad || pads.Count == 0 || !active)
        {
            ReleaseKeys(machine);
            port?.SetStick(0, pads.Count > 0 && config.UseGamepad, 0, 0);
            port?.SetStick(1, pads.Count > 0 && config.UseGamepad, 0, 0);
            port?.SetButtons(0);
            return;
        }

        var first = pads[0];
        var keys = config.PadKeys;
        int buttons = 0;
        // Botones del joystick: A, B, X, Y → 1, 2, 3, 4 (salvo los que tienen tecla)
        if (Pressed(first, "A") && !keys.ContainsKey("A")) buttons |= 1;
        if (Pressed(first, "B") && !keys.ContainsKey("B")) buttons |= 2;
        if (Pressed(first, "X") && !keys.ContainsKey("X")) buttons |= 4;
        if (Pressed(first, "Y") && !keys.ContainsKey("Y")) buttons |= 8;

        var (ax, ay) = Stick(first.ThumbLX, first.ThumbLY);
        var (bx, by) = Stick(first.ThumbRX, first.ThumbRY);
        if (pads.Count > 1)
        {
            // El segundo mando es el joystick B, con sus botones A y B como 3 y 4
            var second = pads[1];
            (bx, by) = Stick(second.ThumbLX, second.ThumbLY);
            if (Pressed(second, "A")) buttons |= 4;
            if (Pressed(second, "B")) buttons |= 8;
        }
        port?.SetStick(0, true, ax, ay);
        port?.SetStick(1, true, bx, by);
        port?.SetButtons(buttons);

        // Teclas asignadas a botones del primer mando
        foreach (var (button, keyName) in keys)
        {
            bool down = Pressed(first, button);
            if (down && !_keysDown.ContainsKey(button))
            {
                _keysDown[button] = keyName;
                Send(machine, keyName, release: false);
            }
            else if (!down && _keysDown.Remove(button, out string? held)) Send(machine, held, release: true);
        }
        // Botones que ya no tienen tecla (se ha cambiado la asignación con el botón pulsado)
        foreach (var (button, held) in _keysDown.Where(k => !keys.ContainsKey(k.Key)).ToList())
        {
            _keysDown.Remove(button);
            Send(machine, held, release: true);
        }
    }

    static void Send(PcMachine machine, string keyName, bool release)
    {
        if (PcKeys.Scancodes(keyName, release) is { } codes) machine.Keyboard.EnqueueFromHost(codes);
    }

    /// <summary>Suelta las teclas que tenga pulsadas el mando (al perder el foco o apagar).</summary>
    public void ReleaseKeys(PcMachine? machine)
    {
        foreach (string held in _keysDown.Values)
            if (machine != null) Send(machine, held, release: true);
        _keysDown.Clear();
    }

    static (double X, double Y) Stick(short x, short y)
    {
        // Y del mando: arriba positiva; la del joystick del PC crece hacia abajo
        double fx = x / 32767.0, fy = -y / 32767.0;
        double magnitude = Math.Sqrt(fx * fx + fy * fy);
        if (magnitude < DeadZone) return (0, 0);
        double scale = Math.Min(1, (magnitude - DeadZone) / (1 - DeadZone)) / magnitude;
        return (Math.Clamp(fx * scale, -1, 1), Math.Clamp(fy * scale, -1, 1));
    }

    static bool Pressed(XInputGamepad pad, string button) => button switch
    {
        "LT" => pad.LeftTrigger > 100,
        "RT" => pad.RightTrigger > 100,
        _ => ButtonMask(button) is { } mask && (pad.Buttons & mask) != 0,
    };

    static ushort? ButtonMask(string button) => button switch
    {
        "Up" => 0x0001, "Down" => 0x0002, "Left" => 0x0004, "Right" => 0x0008,
        "Start" => 0x0010, "Back" => 0x0020, "LS" => 0x0040, "RS" => 0x0080,
        "LB" => 0x0100, "RB" => 0x0200, "A" => 0x1000, "B" => 0x2000, "X" => 0x4000, "Y" => 0x8000,
        _ => null,
    };

    #region XInput

    [StructLayout(LayoutKind.Sequential)]
    struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [DllImport("xinput1_4.dll")]
    static extern int XInputGetState(int userIndex, out XInputState state);

    #endregion
}
