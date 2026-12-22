using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using VpnCampusGuard.ViewModels;

namespace VpnCampusGuard.Views;

public partial class MainWindow : Window
{
    private bool _allowClose;

    public MainWindow(MainWindowViewModel viewModel)
    {
        Resources["JoinListConverter"] = new StringListJoinConverter();
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
    }

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void ForceCloseWindow()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            // 关闭窗口隐藏至后台托盘，不退出守护进程
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    private sealed class StringListJoinConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is IEnumerable<string> list)
            {
                var text = string.Join(", ", list.Where(s => !string.IsNullOrWhiteSpace(s)));
                return string.IsNullOrEmpty(text) ? "-" : text;
            }
            return "-";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
