using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;
using Emu.Core;

namespace Emu.App;

/// <summary>
/// Texto traducido en XAML: <c>Text="{l:Tr 'Máquina'}"</c>. Es un enlace, así que cambia al momento al cambiar de idioma.
/// </summary>
public sealed class TrExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding(nameof(LanguageSource.Language))
        {
            Source = LanguageSource.Instance, Mode = BindingMode.OneWay, Converter = Translator.Instance, ConverterParameter = text,
        }.ProvideValue(serviceProvider);

    sealed class Translator : IValueConverter
    {
        public static readonly Translator Instance = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => T((string)parameter);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

/// <summary>Idioma actual, con aviso a los textos del XAML cuando cambia.</summary>
sealed class LanguageSource : INotifyPropertyChanged
{
    public static readonly LanguageSource Instance = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public UiLanguage Language
    {
        get => Lang.Current;
        set
        {
            if (Lang.Current == value) return;
            Lang.Current = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        }
    }
}
