using System.Windows;
using System.Windows.Controls;
using Emu.Config;
using Emu.Machine.Input;

namespace Emu.App.Dialogs;

/// <summary>Asigna una tecla (o el botón del joystick) a cada botón del mando.</summary>
public partial class PadKeysDialog : Window
{
    const string Joystick = "Joystick";
    readonly Dictionary<string, ComboBox> _boxes = [];

    public PadKeysDialog(IReadOnlyDictionary<string, string> current)
    {
        InitializeComponent();
        int row = 0;
        foreach (var (id, name) in InputConfig.PadButtons)
        {
            ButtonGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = T(name), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 12, 3) };
            var box = new ComboBox { Margin = new Thickness(0, 3, 0, 3) };
            bool joystickButton = id is "A" or "B" or "X" or "Y";
            box.Items.Add(joystickButton ? T($"{Joystick} (botón {"ABXY".IndexOf(id[0]) + 1})") : T("Nada"));
            foreach (string key in PcKeys.Names) box.Items.Add(T(key));
            Grid.SetRow(label, row);
            Grid.SetRow(box, row);
            Grid.SetColumn(box, 1);
            ButtonGrid.Children.Add(label);
            ButtonGrid.Children.Add(box);
            _boxes[id] = box;
            row++;
        }
        Show(current);
    }

    void Show(IReadOnlyDictionary<string, string> keys)
    {
        foreach (var (id, box) in _boxes)
            box.SelectedIndex = keys.TryGetValue(id, out string? key) && PcKeys.Codes.ContainsKey(key)
                ? 1 + PcKeys.Names.ToList().FindIndex(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase))
                : 0;
    }

    /// <summary>Botón → tecla, solo los que tienen tecla.</summary>
    public Dictionary<string, string> Keys { get; } = [];

    void Defaults_Click(object sender, RoutedEventArgs e) => Show(InputConfig.DefaultPadKeys());

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (id, box) in _boxes)
            if (box.SelectedIndex > 0) Keys[id] = PcKeys.Names[box.SelectedIndex - 1]; // el nombre sin traducir
        DialogResult = true;
    }
}
