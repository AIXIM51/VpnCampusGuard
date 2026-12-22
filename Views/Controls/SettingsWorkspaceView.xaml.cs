using System.Windows;
using System.Windows.Media.Animation;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;
using WpfButton = System.Windows.Controls.Button;

namespace VpnCampusGuard.Views.Controls;

public sealed class SettingsTab : System.Windows.Controls.TabItem
{
    public SettingsSection Section { get; set; }
    public string? GroupTitle { get; set; }
}

public partial class SettingsWorkspaceView : System.Windows.Controls.UserControl
{
    private MainWindowViewModel ViewModel => (MainWindowViewModel)DataContext;

    public SettingsWorkspaceView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RevealSelectedTab(focus: true);
        };
    }

    private void RevealSelectedTab(bool focus = false)
    {
        // 等折叠的导航栏完成布局后，再滚动到快捷入口指定的分类。
        Dispatcher.InvokeAsync(() =>
        {
            if (!IsVisible || Sections.SelectedItem is not SettingsTab selected) return;
            if (focus && !IsKeyboardFocusWithin) selected.Focus();
            selected.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnPageChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource) || !IsVisible) return;
        RevealSelectedTab();
        if (SystemParameters.ClientAreaAnimation && Sections.SelectedContent is FrameworkElement page)
        {
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(.86, 1, TimeSpan.FromMilliseconds(130))
            {
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    private void OnManagedWiredAdapterClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox { DataContext: WiredAdapterCandidate candidate, IsChecked: bool managed })
            ViewModel.SetManagedWiredAdapter(candidate, managed);
    }

    private void OnCaptureCurrentNetworkClick(object sender, RoutedEventArgs e)
    {
        var snapshot = ViewModel.CaptureCurrentPhysicalNetworks();
        var dialog = new NetworkCaptureDialog(snapshot) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            ViewModel.ApplyCapturedNetworkToSelectedRule(
                dialog.SelectedSsids,
                dialog.SelectedCidrs,
                dialog.SelectedGateways,
                dialog.SelectedDnsSuffixes);
        }
    }

    private void OnPickRunningProcessesClick(object sender, RoutedEventArgs e)
    {
        var candidates = ViewModel.GetRunningProcessCandidates();
        var dialog = new ProcessPickerDialog(candidates) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            ViewModel.AddSelectedProcesses(dialog.SelectedCandidates);
        }
    }

    private void OnPickRunningVpnFirewallProgramsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ProcessPickerDialog(ViewModel.GetVpnFirewallCandidates(), "选择要记住的 VPN 程序",
            "只勾选需要在校园网内禁止联网的 VPN 程序。可按程序名或文件位置搜索。",
            "记住所选程序", "已记住") { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true && dialog.SelectedCandidates.Count > 0)
            ViewModel.AddKnownVpnPrograms(dialog.SelectedCandidates.Select(candidate => candidate.ExecutablePath));
    }

    private void OnPickVpnExecutableClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 VPN 程序", Filter = "可执行程序 (*.exe)|*.exe", CheckFileExists = true, Multiselect = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            ViewModel.AddKnownVpnPrograms(dialog.FileNames);
    }

    private void OnRemoveKnownVpnProgramClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { DataContext: KnownVpnProgramRow row })
            ViewModel.RemoveKnownVpnProgram(row.Path);
    }

    private void OnPickAutoHideProcessesClick(object sender, RoutedEventArgs e)
    {
        var candidates = ViewModel.GetAutoHideProcessCandidates(forExclusions: false);
        var mode = ViewModel.AutoHideMatchModeOptions.First(option => option.Value == ViewModel.NewAutoHideMatchMode).Label;
        var dialog = new ProcessPickerDialog(candidates, "选择要加入隐藏名单的软件",
            $"可按程序名、窗口标题或文件位置搜索。本次加入的软件将设为「{mode}」，添加后可以逐条修改。",
            "添加所选软件", "已添加") { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true && dialog.SelectedCandidates.Count > 0)
            ViewModel.AddSelectedAutoHideProcesses(dialog.SelectedCandidates);
    }

    private void OnPickFullscreenExclusionsClick(object sender, RoutedEventArgs e)
    {
        var candidates = ViewModel.GetAutoHideProcessCandidates(forExclusions: true);
        var dialog = new ProcessPickerDialog(candidates, "选择全屏时不用自动隐藏的软件",
            "可按程序名、窗口标题或文件位置搜索。选中的软件会加入排除白名单。",
            "添加到排除白名单", "已添加") { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true && dialog.SelectedCandidates.Count > 0)
            ViewModel.AddSelectedFullscreenExclusions(dialog.SelectedCandidates);
    }

    private void OnMarkAdapterVpnClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: NetworkAdapterInventoryRow row })
        {
            ViewModel.SetAdapterOverrideCommand.Execute(Tuple.Create(row, AdapterOverrideAction.TreatAsVpn));
        }
    }

    private void OnMarkAdapterIgnoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: NetworkAdapterInventoryRow row })
        {
            ViewModel.SetAdapterOverrideCommand.Execute(Tuple.Create(row, AdapterOverrideAction.Ignore));
        }
    }

    private void OnMarkAdapterAutoClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: NetworkAdapterInventoryRow row })
        {
            ViewModel.SetAdapterOverrideCommand.Execute(Tuple.Create(row, AdapterOverrideAction.Auto));
        }
    }
}
