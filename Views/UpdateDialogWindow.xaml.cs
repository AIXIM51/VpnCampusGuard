using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using VpnCampusGuard.ViewModels;
using WinForms = System.Windows.Forms;

namespace VpnCampusGuard.Views;

public partial class UpdateDialogWindow : Window
{
    private readonly UpdateDialogViewModel _viewModel;

    internal UpdateDialogWindow(UpdateDialogViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.CloseRequested += ForceClose;
        Closing += (_, e) => e.Cancel = !_forceClose && _viewModel.IsBusy;
        Closed += (_, _) => viewModel.OnClosed();
    }

    private bool _forceClose;

    internal void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    public void ShowAtCenter(Window? anchorWindow)
    {
        var hasVisibleAnchor = anchorWindow is { IsVisible: true, WindowState: not WindowState.Minimized };
        if (hasVisibleAnchor && !ReferenceEquals(Owner, anchorWindow))
            Owner = anchorWindow;
        else if (!hasVisibleAnchor && Owner is not null)
            Owner = null;

        if (!IsVisible)
        {
            var area = SystemParameters.WorkArea;
            if (hasVisibleAnchor)
            {
                var screen = WinForms.Screen.FromHandle(new WindowInteropHelper(anchorWindow!).Handle).WorkingArea;
                var dpi = VisualTreeHelper.GetDpi(anchorWindow!);
                area = new Rect(screen.Left / dpi.DpiScaleX, screen.Top / dpi.DpiScaleY,
                    screen.Width / dpi.DpiScaleX, screen.Height / dpi.DpiScaleY);
                WindowStartupLocation = WindowStartupLocation.Manual;
                Width = Math.Min(Width, area.Width);
                Height = Math.Min(Height, area.Height);
                Left = Math.Clamp(anchorWindow!.Left + (anchorWindow.ActualWidth - Width) / 2, area.Left, area.Right - Width);
                Top = Math.Clamp(anchorWindow.Top + (anchorWindow.ActualHeight - Height) / 2, area.Top, area.Bottom - Height);
            }
            else
            {
                Width = Math.Min(Width, area.Width);
                Height = Math.Min(Height, area.Height);
            }
            Show();
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }
}
