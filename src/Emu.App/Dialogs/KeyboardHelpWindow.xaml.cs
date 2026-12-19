using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Emu.Core;

namespace Emu.App.Dialogs;

/// <summary>
/// Ayuda del teclado: un teclado dibujado (el español o, en inglés, el británico, que tiene la misma forma ISO) y los atajos del emulador. Al pasar el ratón por un atajo se
/// iluminan sus teclas; al pasarlo por una tecla se resaltan los atajos que la usan.
/// </summary>
public partial class KeyboardHelpWindow : Window
{
    /// <summary>Atajo: combinaciones alternativas (cada una, sus teclas), teclas del dibujo, texto y a quién llega.</summary>
    sealed record Shortcut(string[][] Combos, string[] Keys, string Text, string Note, string Color);

    static readonly string[] NumpadDigits = ["Num0", "Num1", "Num2", "Num3", "Num4", "Num5", "Num6", "Num7", "Num8", "Num9"];

    static readonly Shortcut[] Shortcuts =
    [
        new([["F11"], ["Alt", N("Intro")]], ["F11", "AltL", "Enter"],
            N("Entrar en pantalla completa y salir de ella"), N("Se la queda el emulador"), "IconGreen"),
        new([["Ctrl", N("Mayús"), "C"]], ["CtrlL", "ShiftL", "C"],
            N("Copiar la pantalla: el texto, o la imagen en modo gráfico"), N("Se la queda el emulador"), "IconCyan"),
        new([["Ctrl", N("Mayús"), "V"]], ["CtrlL", "ShiftL", "V"],
            N("Pegar: el texto del portapapeles se teclea en DOS"), N("Se la queda el emulador"), "IconBlue"),
        new([["Ctrl", N("Mayús"), N("🖱 arrastrar")]], ["CtrlL", "ShiftL"],
            N("Seleccionar con el ratón una parte del texto para copiarla"), N("Se la queda el emulador"), "IconMagenta"),
        new([["Alt", "F4"]], ["AltL", "F4"],
            N("Cerrar el emulador"), N("Se la queda el emulador"), "IconRed"),
        new([["Ctrl", "Alt", N("Supr")]], ["CtrlL", "AltL", "Delete"],
            N("Windows se la queda. Para reiniciar DOS: menú Máquina o el botón de la barra"),
            N("No llega a DOS"), "IconGray"),
        new([["Ctrl", N("Pausa")]], ["CtrlL", "Pause"],
            N("Ctrl+Inter: interrumpe el programa de DOS"), N("Llega a DOS"), "IconYellow"),
        new([["Alt", N("nº del teclado numérico")]], ["AltL", .. NumpadDigits],
            N("Escribir un carácter por su código (Alt+164 = ñ, Alt+219 = █)"), N("Llega a DOS"), "IconYellow"),
        new([["Ctrl", "Alt", "F5"], ["Ctrl", "Alt", "F9"]], ["CtrlL", "AltL", "F5", "F9"],
            N("Guardado rápido de la máquina (F5) y volver a él al instante (F9)"), N("Se la queda el emulador"), "IconGreen"),
        new([["Ctrl", "Alt", "F6"]], ["CtrlL", "AltL", "F6"],
            N("Guardar una captura de la pantalla (PNG en Imágenes)"), N("Se la queda el emulador"), "IconMagenta"),
        new([["Ctrl", "Alt", "F7"], ["Ctrl", "Alt", "F8"]], ["CtrlL", "AltL", "F7", "F8"],
            N("Grabar el sonido en WAV (F7) o vídeo con sonido en AVI (F8); otra vez para parar"), N("Se la queda el emulador"), "IconRed"),
        new([["Ctrl", "Alt", "F2"], ["Ctrl", "Alt", "F3"], ["Ctrl", "Alt", "F1"]], ["CtrlL", "AltL", "F1", "F2", "F3"],
            N("Velocidad de la CPU: −10 % (F2), +10 % (F3) o 100 % (F1)"), N("Se la queda el emulador"), "IconBlue"),
        new([["Ctrl", "Alt", "F10"]], ["CtrlL", "AltL", "F10"],
            N("Avance rápido mientras se mantiene pulsada (sin sonido)"), N("Se la queda el emulador"), "IconCyan"),
    ];

    const double U = 46, Gap = 5, Depth = 4;

    sealed class KeyCap
    {
        public required Path Top;
        public required TextBlock Label;
        public required Brush Fill;
        public readonly List<Border> Cards = [];
    }

    readonly Dictionary<string, KeyCap> _keys = [];
    readonly Dictionary<Border, Shortcut> _cards = [];

    public KeyboardHelpWindow()
    {
        InitializeComponent();
        BuildKeyboard();
        foreach (var s in Shortcuts) AddCard(s);
    }

    #region Teclado

    static double Row(int row) => row == 0 ? 0 : row + 0.3;

    void BuildKeyboard()
    {
        // Fila de funciones
        Key("Esc", 0, 0);
        for (int i = 0; i < 12; i++) Key($"F{i + 1}", 2 + i + (i / 4) * 0.5, 0);
        Key(T("Impr\nPant"), 15.5, 0, id: "PrintScreen");
        Key(T("Bloq\nDespl"), 16.5, 0, id: "ScrollLock");
        Key(T("Pausa\nInter"), 17.5, 0, id: "Pause");

        // Fila de números
        bool uk = Lang.Current == UiLanguage.English;
        string[] numbers = uk
            ? ["¬\n`", "!\n1", "\"\n2", "£\n3", "$\n4", "%\n5", "^\n6", "&\n7", "*\n8", "(\n9", ")\n0", "_\n-", "+\n="]
            : ["ª\nº", "!\n1", "\"\n2", "·\n3", "$\n4", "%\n5", "&\n6", "/\n7", "(\n8", ")\n9", "=\n0", "?\n'", "¿\n¡"];
        for (int i = 0; i < numbers.Length; i++) Key(numbers[i], i, 1);
        Key("⟵", 13, 1, 2, id: "Backspace");

        Key("Tab ⇥", 0, 2, 1.5, id: "Tab");
        Letters("QWERTYUIOP", 1.5, 2);
        Key(uk ? "{\n[" : "^\n`", 11.5, 2);
        Key(uk ? "}\n]" : "*\n+", 12.5, 2);
        // Intro en forma de L invertida (ISO)
        var enter = new PathGeometry([new PathFigure(new Point(0, 0),
        [
            new LineSegment(new Point(1.5 * U - Gap, 0), true),
            new LineSegment(new Point(1.5 * U - Gap, 2 * U - Gap), true),
            new LineSegment(new Point(0.25 * U, 2 * U - Gap), true),
            new LineSegment(new Point(0.25 * U, U - Gap), true),
            new LineSegment(new Point(0, U - Gap), true),
        ], closed: true)]);
        Key(T("Intro ↵"), 13.5, 2, 1.5, 1, id: "Enter", shape: enter);

        Key(T("Bloq\nMayús"), 0, 3, 1.75, id: "CapsLock");
        Letters("ASDFGHJKL", 1.75, 3);
        Key(uk ? ":\n;" : "Ñ", 10.75, 3);
        Key(uk ? "@\n'" : "¨\n´", 11.75, 3);
        Key(uk ? "~\n#" : "Ç", 12.75, 3);

        Key(T("⇧ Mayús"), 0, 4, 1.25, id: "ShiftL");
        Key(uk ? "|\n\\" : ">\n<", 1.25, 4);
        Letters("ZXCVBNM", 2.25, 4);
        Key(uk ? "<\n," : ";\n,", 9.25, 4);
        Key(uk ? ">\n." : ":\n.", 10.25, 4);
        Key(uk ? "?\n/" : "_\n-", 11.25, 4);
        Key(T("⇧ Mayús"), 12.25, 4, 2.75, id: "ShiftR");

        Key("Ctrl", 0, 5, 1.25, id: "CtrlL");
        Key("⊞", 1.25, 5, 1.25, id: "WinL");
        Key("Alt", 2.5, 5, 1.25, id: "AltL");
        Key("", 3.75, 5, 6.25, id: "Space");
        Key("Alt Gr", 10, 5, 1.25, id: "AltGr");
        Key("⊞", 11.25, 5, 1.25, id: "WinR");
        Key("☰", 12.5, 5, 1.25, id: "Menu");
        Key("Ctrl", 13.75, 5, 1.25, id: "CtrlR");

        // Bloque de edición y cursores
        Key(T("Insert"), 15.5, 1, id: "Insert");
        Key(T("Inicio"), 16.5, 1, id: "Home");
        Key(T("Re\nPág"), 17.5, 1, id: "PageUp");
        Key(T("Supr"), 15.5, 2, id: "Delete");
        Key(T("Fin"), 16.5, 2, id: "End");
        Key(T("Av\nPág"), 17.5, 2, id: "PageDown");
        Key("↑", 16.5, 4, id: "Up");
        Key("←", 15.5, 5, id: "Left");
        Key("↓", 16.5, 5, id: "Down");
        Key("→", 17.5, 5, id: "Right");

        // Teclado numérico
        Key(T("Bloq\nNum"), 19, 1, id: "NumLock");
        Key("/", 20, 1, id: "NumDivide");
        Key("*", 21, 1, id: "NumMultiply");
        Key("-", 22, 1, id: "NumMinus");
        string[] pad = ["7", "8", "9", "4", "5", "6", "1", "2", "3"];
        for (int i = 0; i < 9; i++) Key(pad[i], 19 + i % 3, 2 + i / 3, id: "Num" + pad[i]);
        Key("+", 22, 2, 1, 2, id: "NumPlus");
        Key(T("Intro"), 22, 4, 1, 2, id: "NumEnter");
        Key("0", 19, 5, 2, id: "Num0");
        Key(".", 21, 5, id: "NumDecimal");

        KeyboardCanvas.Width = 23 * U - Gap;
        KeyboardCanvas.Height = (Row(5) + 1) * U - Gap + Depth;
    }

    void Letters(string letters, double x, int row)
    {
        for (int i = 0; i < letters.Length; i++) Key(letters[i].ToString(), x + i, row);
    }

    void Key(string label, double x, int row, double w = 1, double h = 1, string? id = null, Geometry? shape = null)
    {
        double left = x * U, top = Row(row) * U, width = w * U - Gap, height = h * U - Gap;
        shape ??= new RectangleGeometry(new Rect(0, 0, width, height), 6, 6);
        var fill = new LinearGradientBrush(Color.FromRgb(0x44, 0x44, 0x4E), Color.FromRgb(0x2E, 0x2E, 0x36), 90);
        fill.Freeze();

        var shadow = new Path { Data = shape, Fill = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0F)) };
        Place(shadow, left, top + Depth);
        var cap = new Path
        {
            Data = shape, Fill = fill, StrokeThickness = 1, StrokeLineJoin = PenLineJoin.Round,
            Stroke = new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x66)),
        };
        Place(cap, left, top);

        bool single = label.Length == 1 || label is "⟵" or "↑" or "↓" or "←" or "→" or "⊞" or "☰";
        var text = new TextBlock
        {
            Text = label, Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xE4)), IsHitTestVisible = false,
            FontFamily = new FontFamily("Segoe UI"), LineHeight = 13, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        if (single)
        {
            text.FontSize = 17;
            text.Width = width;
            text.TextAlignment = TextAlignment.Center;
            Place(text, left, top + (Math.Min(height, U - Gap) - 24) / 2);
        }
        else
        {
            text.FontSize = 11;
            Place(text, left + 7, top + 4);
        }

        var key = new KeyCap { Top = cap, Label = text, Fill = fill };
        _keys[id ?? label] = key;
        cap.MouseEnter += (_, _) => HoverKey(key, true);
        cap.MouseLeave += (_, _) => HoverKey(key, false);
    }

    void Place(UIElement element, double left, double top)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        KeyboardCanvas.Children.Add(element);
    }

    void LightKey(KeyCap key, Brush? color)
    {
        if (color is null)
        {
            key.Top.Fill = key.Fill;
            key.Top.Effect = null;
            key.Label.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xE4));
            return;
        }
        key.Top.Fill = color;
        key.Top.Effect = new DropShadowEffect
        {
            Color = ((SolidColorBrush)color).Color, BlurRadius = 18, ShadowDepth = 0, Opacity = 0.9,
        };
        key.Label.Foreground = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x16));
    }

    void ClearHighlight()
    {
        foreach (var key in _keys.Values) LightKey(key, null);
        foreach (var card in _cards.Keys) LightCard(card, false);
    }

    void HoverKey(KeyCap key, bool enter)
    {
        ClearHighlight();
        if (!enter || key.Cards.Count == 0) return;
        var first = _cards[key.Cards[0]];
        LightKey(key, Res(first.Color));
        foreach (var card in key.Cards) LightCard(card, true);
    }

    #endregion

    #region Atajos

    Brush Res(string key) => (Brush)FindResource(key);

    void AddCard(Shortcut s)
    {
        var color = Res(s.Color);
        var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        for (int c = 0; c < s.Combos.Length; c++)
        {
            if (c > 0) chips.Children.Add(Joiner(T("o")));
            for (int k = 0; k < s.Combos[c].Length; k++)
            {
                if (k > 0) chips.Children.Add(Joiner("+"));
                chips.Children.Add(Chip(T(s.Combos[c][k])));
            }
        }
        var note = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        note.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = color, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        note.Children.Add(new TextBlock { Text = T(s.Note), FontSize = 11, Foreground = Res("MutedText") });

        var body = new StackPanel();
        body.Children.Add(chips);
        body.Children.Add(new TextBlock { Text = T(s.Text), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(note);

        var card = new Border
        {
            Child = body, CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(4), BorderThickness = new Thickness(4, 1, 1, 1), BorderBrush = color,
            Background = Res("PanelBackground"),
        };
        card.MouseEnter += (_, _) =>
        {
            ClearHighlight();
            LightCard(card, true);
            foreach (string id in s.Keys) LightKey(_keys[id], color);
        };
        card.MouseLeave += (_, _) => ClearHighlight();
        _cards[card] = s;
        foreach (string id in s.Keys) _keys[id].Cards.Add(card);
        ShortcutGrid.Children.Add(card);
    }

    void LightCard(Border card, bool on) =>
        card.Background = on ? new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x34)) : Res("PanelBackground");

    static Border Chip(string text) => new()
    {
        Child = new TextBlock { Text = text, FontFamily = new FontFamily("Consolas"), FontSize = 13, Foreground = Brushes.White },
        Background = new LinearGradientBrush(Color.FromRgb(0x48, 0x48, 0x52), Color.FromRgb(0x32, 0x32, 0x3A), 90),
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x18)),
        BorderThickness = new Thickness(1, 1, 1, 3), CornerRadius = new CornerRadius(5),
        Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 0, 2),
    };

    TextBlock Joiner(string text) => new()
    {
        Text = text, Margin = new Thickness(6, 0, 6, 3), VerticalAlignment = VerticalAlignment.Center,
        Foreground = Res("MutedText"),
    };

    #endregion
}
