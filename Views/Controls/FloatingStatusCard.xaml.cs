using System.Windows;
using WpfUserControl = System.Windows.Controls.UserControl;

namespace VpnCampusGuard.Views.Controls;

public partial class FloatingStatusCard : WpfUserControl
{
    public static readonly DependencyProperty IsCompanionProperty = DependencyProperty.Register(
        nameof(IsCompanion), typeof(bool), typeof(FloatingStatusCard), new PropertyMetadata(false));

    public FloatingStatusCard() => InitializeComponent();

    public bool IsCompanion
    {
        get => (bool)GetValue(IsCompanionProperty);
        set => SetValue(IsCompanionProperty, value);
    }

    public event RoutedEventHandler? CloseVpnNowRequested;
    public event RoutedEventHandler? PauseRequested;
    public event RoutedEventHandler? DismissRequested;
    public event RoutedEventHandler? ResolveCloseRequested;
    public event RoutedEventHandler? ResolveKeepRequested;
    public event RoutedEventHandler? UnlockNetworkRequested;

    private void OnCloseVpnNowClick(object sender, RoutedEventArgs e) => CloseVpnNowRequested?.Invoke(this, e);
    private void OnPause10MinutesClick(object sender, RoutedEventArgs e) => PauseRequested?.Invoke(this, e);
    private void OnDismissClick(object sender, RoutedEventArgs e) => DismissRequested?.Invoke(this, e);
    private void OnResolveCloseClick(object sender, RoutedEventArgs e) => ResolveCloseRequested?.Invoke(this, e);
    private void OnResolveKeepClick(object sender, RoutedEventArgs e) => ResolveKeepRequested?.Invoke(this, e);
    private void OnUnlockNetworkClick(object sender, RoutedEventArgs e) => UnlockNetworkRequested?.Invoke(this, e);
}
