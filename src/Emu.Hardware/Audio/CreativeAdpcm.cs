namespace Emu.Hardware.Audio;

/// <summary>
/// ADPCM de Creative (órdenes 16h/17h, 74h-77h y sus variantes autoinicializadas): cada código es una diferencia con
/// la muestra anterior, multiplicada por un paso que crece con las diferencias grandes y baja con las nulas.
/// <list type="bullet">
/// <item>4 bits: 2 muestras por byte, la primera en el nibble alto.</item>
/// <item>2,6 bits: 3 por byte, en los bits 7-5, 4-2 y 1-0 (a la tercera le falta el bit bajo).</item>
/// <item>2 bits: 4 por byte, de los bits altos a los bajos.</item>
/// </list>
/// </summary>
public sealed class CreativeAdpcm
{
    int _samplesPerByte = 2, _step, _data, _left;

    /// <summary>Última muestra (8 bits sin signo). Se conserva entre bloques: las órdenes sin referencia siguen desde ella.</summary>
    public byte Reference { get; private set; } = 128;

    /// <summary>Muestras del último byte que aún no se han sacado.</summary>
    public int Pending => _left;

    /// <summary>Empieza un bloque con 2, 3 o 4 muestras por byte, sin tocar la referencia ni el paso.</summary>
    public void Start(int samplesPerByte)
    {
        _samplesPerByte = samplesPerByte;
        _left = 0;
    }

    /// <summary>Primer byte de las órdenes «con referencia»: una muestra sin comprimir, y el paso al mínimo.</summary>
    public void SetReference(byte value)
    {
        Reference = value;
        _step = 0;
    }

    public void Load(byte data)
    {
        _data = data;
        _left = _samplesPerByte;
    }

    /// <summary>Siguiente muestra del byte cargado (<see cref="Pending"/> debe ser mayor que 0).</summary>
    public byte Next()
    {
        int index = _samplesPerByte - _left--;
        return _samplesPerByte switch
        {
            2 => Decode(_data >> (4 - index * 4), magnitudeBits: 3, maxStep: 3, growFrom: 5),
            3 => Decode(index == 2 ? _data << 1 & 0x06 : _data >> (5 - index * 3), magnitudeBits: 2, maxStep: 4, growFrom: 3),
            _ => Decode(_data >> (6 - index * 2), magnitudeBits: 1, maxStep: 5, growFrom: 1),
        };
    }

    byte Decode(int code, int magnitudeBits, int maxStep, int growFrom)
    {
        int magnitude = code & ((1 << magnitudeBits) - 1);
        bool negative = (code >> magnitudeBits & 1) != 0;
        // El paso 0 es la diferencia tal cual; los demás, (2m + 1) por 1, 2, 4... (el último de 2,6 bits es 5, no 8)
        int scale = _samplesPerByte == 3 && _step == 4 ? 5 : 1 << Math.Max(0, _step - 1);
        int delta = _step == 0 ? magnitude : (2 * magnitude + 1) * scale;
        Reference = (byte)Math.Clamp(Reference + (negative ? -delta : delta), 0, 255);

        if (magnitude >= growFrom) _step = Math.Min(_step + 1, maxStep);
        else if (magnitude == 0) _step = Math.Max(_step - 1, 0);
        return Reference;
    }
}
