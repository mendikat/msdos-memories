using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Emu.App.Dialogs;

/// <summary>
/// Sustituto de <see cref="MessageBox"/> con el tema oscuro de la aplicación (el cuadro nativo de Windows siempre
/// sale en claro). Misma forma de uso: <c>MessageDialog.Show(this, texto, título, botones, icono)</c>.
/// </summary>
public partial class MessageDialog : Window
{
    MessageBoxResult _result;

    MessageDialog(string text, string caption, MessageBoxButton buttons, MessageBoxImage image)
    {
        InitializeComponent();
        Title = caption;
        MessageText.Text = text;

        (string glyph, string brush, SystemSound? sound) = image switch
        {
            MessageBoxImage.Error => ("", "IconRed", SystemSounds.Hand),
            MessageBoxImage.Warning => ("", "IconYellow", SystemSounds.Exclamation),
            MessageBoxImage.Question => ("", "IconBlue", SystemSounds.Question),
            MessageBoxImage.Information => ("", "IconCyan", SystemSounds.Asterisk),
            _ => ("", "", (SystemSound?)null),
        };
        if (glyph.Length > 0)
        {
            IconGlyph.Text = glyph;
            IconGlyph.Foreground = (Brush)FindResource(brush);
            IconGlyph.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) => sound?.Play();

        // Como en MessageBox: cerrar la ventana equivale a Cancelar, o a No si no hay Cancelar, o a Aceptar
        _result = buttons switch
        {
            MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
            MessageBoxButton.YesNo => MessageBoxResult.No,
            _ => MessageBoxResult.OK,
        };

        switch (buttons)
        {
            case MessageBoxButton.OK:
                AddButton(T("Aceptar"), MessageBoxResult.OK, isDefault: true, isCancel: true);
                break;
            case MessageBoxButton.OKCancel:
                AddButton(T("Aceptar"), MessageBoxResult.OK, isDefault: true);
                AddButton(T("Cancelar"), MessageBoxResult.Cancel, isCancel: true);
                break;
            case MessageBoxButton.YesNo:
                AddButton(T("Sí"), MessageBoxResult.Yes, isDefault: true);
                AddButton(T("No"), MessageBoxResult.No, isCancel: true);
                break;
            default:
                AddButton(T("Sí"), MessageBoxResult.Yes, isDefault: true);
                AddButton(T("No"), MessageBoxResult.No);
                AddButton(T("Cancelar"), MessageBoxResult.Cancel, isCancel: true);
                break;
        }
    }

    void AddButton(string text, MessageBoxResult result, bool isDefault = false, bool isCancel = false)
    {
        var button = new Button
        {
            Content = text, MinWidth = 90, IsDefault = isDefault, IsCancel = isCancel,
            Margin = new Thickness(ButtonPanel.Children.Count == 0 ? 0 : 8, 0, 0, 0),
        };
        button.Click += (_, _) =>
        {
            _result = result;
            Close();
        };
        ButtonPanel.Children.Add(button);
        if (isDefault) Loaded += (_, _) => button.Focus();
    }

    public static MessageBoxResult Show(Window? owner, string text, string caption,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None)
    {
        var dialog = new MessageDialog(text, caption, buttons, image);
        if (owner is { IsLoaded: true }) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.ShowDialog();
        return dialog._result;
    }
}
