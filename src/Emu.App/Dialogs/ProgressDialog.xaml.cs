using System.Runtime.ExceptionServices;
using System.Windows;

namespace Emu.App.Dialogs;

/// <summary>
/// Ventana «espera, que estoy trabajando» para las tareas largas (descomprimir y copiar los disquetes de Windows,
/// p. ej.). El trabajo va en otro hilo para que la aplicación no parezca colgada; desde él se informa del paso,
/// del fichero y del avance con <see cref="Report"/>. <see cref="Run{T}"/> no vuelve hasta que el trabajo acaba y
/// relanza en el hilo de la interfaz la excepción que haya lanzado.
/// </summary>
public partial class ProgressDialog : Window
{
    bool _done;
    string _step = "";

    ProgressDialog(string title, string step)
    {
        InitializeComponent();
        Title = title;
        StepText.Text = _step = step;
        Closing += (_, e) => e.Cancel = !_done; // no se puede cerrar a medias
    }

    /// <summary>Paso (si cambia), detalle (el fichero) y fracción hecha de 0 a 1, o null si no se sabe. Vale desde cualquier hilo.</summary>
    public void Report(string? step, string detail, double? fraction = null) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (step != null && step != _step) StepText.Text = _step = step;
            DetailText.Text = fraction is { } f ? $"{f:P0} · {detail}" : detail;
            Bar.IsIndeterminate = fraction == null;
            if (fraction is { } v) Bar.Value = v * 100;
        });

    public static T Run<T>(Window owner, string title, string step, Func<ProgressDialog, T> work)
    {
        var dialog = new ProgressDialog(title, step) { Owner = owner };
        T result = default!;
        ExceptionDispatchInfo? error = null;
        dialog.Loaded += async (_, _) =>
        {
            try { result = await Task.Run(() => work(dialog)); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
            dialog._done = true;
            dialog.Close();
        };
        dialog.ShowDialog();
        error?.Throw();
        return result;
    }
}
