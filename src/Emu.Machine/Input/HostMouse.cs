namespace Emu.Machine.Input;

/// <summary>
/// Ratón del anfitrión. La interfaz informa de la posición (fracción 0-1 de la imagen de la pantalla) y de los
/// botones desde su hilo; el controlador INT 33h lo recoge periódicamente en el hilo de emulación.
/// Los cambios de botones se guardan en cola para no perder clics rápidos entre dos sondeos.
/// </summary>
public sealed class HostMouse
{
    public const int Left = 1, Right = 2, Middle = 4;

    readonly object _lock = new();
    readonly Queue<int> _buttonChanges = new();
    double _x = 0.5, _y = 0.5, _dx, _dy;
    int _buttons;

    // Segundo consumidor: el ratón serie lleva su propia cuenta de movimiento y de cambios de botones
    readonly Queue<int> _serialChanges = new();
    double _sdx, _sdy;

    /// <summary>Hay un ratón serie que también lee el ratón del anfitrión (lo activa la máquina).</summary>
    public bool SerialEnabled { get; set; }

    /// <summary>Hilo de la interfaz: nueva posición dentro de la pantalla (0-1; se recorta).</summary>
    public void MoveTo(double x, double y)
    {
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        lock (_lock)
        {
            _dx += x - _x;
            _dy += y - _y;
            if (SerialEnabled)
            {
                _sdx += x - _x;
                _sdy += y - _y;
            }
            _x = x;
            _y = y;
        }
    }

    /// <summary>Hilo de la interfaz: pulsación o liberación de un botón (<see cref="Left"/>, <see cref="Right"/>...).</summary>
    public void SetButton(int button, bool down)
    {
        lock (_lock)
        {
            int state = down ? _buttons | button : _buttons & ~button;
            if (state == _buttons) return;
            _buttons = state;
            Enqueue(state);
        }
    }

    /// <summary>Suelta todos los botones (al perder el foco la ventana).</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            if (_buttons == 0) return;
            _buttons = 0;
            Enqueue(0);
        }
    }

    void Enqueue(int state)
    {
        _buttonChanges.Enqueue(state);
        if (SerialEnabled && _serialChanges.Count < 64) _serialChanges.Enqueue(state);
    }

    /// <summary>
    /// Hilo de emulación, para el ratón serie: movimiento acumulado (fracción de la pantalla) desde la última llamada
    /// y, como mucho, un cambio de botones (-1 si no hay).
    /// </summary>
    public (double Dx, double Dy, int ButtonChange) TakeSerial()
    {
        lock (_lock)
        {
            var result = (_sdx, _sdy, _serialChanges.Count > 0 ? _serialChanges.Dequeue() : -1);
            _sdx = _sdy = 0;
            return result;
        }
    }

    /// <summary>
    /// Hilo de emulación: posición actual, movimiento acumulado desde la última llamada y, como mucho, un
    /// cambio de botones (el siguiente de la cola; -1 si no hay).
    /// </summary>
    public (double X, double Y, double Dx, double Dy, int ButtonChange) Take()
    {
        lock (_lock)
        {
            var result = (_x, _y, _dx, _dy, _buttonChanges.Count > 0 ? _buttonChanges.Dequeue() : -1);
            _dx = _dy = 0;
            return result;
        }
    }
}
