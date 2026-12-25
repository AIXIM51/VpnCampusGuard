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

    public void CommitPendingEdits()
    {
        if (ProcessRulesGrid.IsLoaded)
            ProcessRulesGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, exitEditingMode: true);
        if (AutoHideRulesGrid.IsLoaded)
            AutoHideRulesGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, exitEditingMode: true);
    }

    private void OnWorkspaceLostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (e.OldFocus is System.Windows.Controls.TextBox
            or System.Windows.Controls.Slider
            or System.Windows.Controls.Primitives.Thumb)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                _ = vm.FlushAutoSaveAsync();
            }
        }
    }

    private void OnDataGridCellEditEnding(object? sender, System.Windows.Controls.DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != System.Windows.Controls.DataGridEditAction.Commit)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                _ = vm.FlushAutoSaveAsync();
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnResetMascotScaleClick(object sender, RoutedEventArgs e) => ViewModel.MascotScale = 1.0;
    private void OnOpenMascotSoundDirectoryClick(object sender, RoutedEventArgs e) => ViewModel.OpenMascotSoundDirectory();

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
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        CommitPendingEdits();
        if (DataContext is MainWindowViewModel vm)
        {
            _ = vm.FlushAutoSaveAsync();
        }
        if (!IsVisible) return;
        RevealSelectedTab();
        if (SystemParameters.ClientAreaAnimation && Sections.SelectedContent is FrameworkElement page)
        {
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(.86, 1, TimeSpan.FromMilliseconds(130))
            {
                FillBehavior = FillBehavior.Stop
            });
        }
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
        var dialog = new ProcessPickerDialog(
            ViewModel.GetVpnFirewallCandidates(),
            "选择常用的 VPN 软件",
            "勾选后将同时用于连校园网自动禁联网与 VPN 冲突识别，无需重复设置。可按软件名或文件位置搜索。",
            "添加所选软件",
            "已记住")
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() == true && dialog.SelectedCandidates.Count > 0)
        {
            ViewModel.AddUnifiedVpnPrograms(dialog.SelectedCandidates);
        }
    }

    private void OnPickVpnExecutableClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 VPN 程序",
            Filter = "可执行程序 (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            ViewModel.AddUnifiedVpnExecutables(dialog.FileNames);
        }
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
        var dialog = new ProcessPickerDialog(
            candidates,
            "选择要加入免打扰名单的软件",
            $"可按程序名、窗口标题或文件位置搜索。本次加入的软件将设为「{mode}」，添加后可在高级细项中逐条修改。",
            "添加所选软件",
            "已添加")
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() == true && dialog.SelectedCandidates.Count > 0)
        {
            if (!ViewModel.EnableCustomBlockList)
                ViewModel.EnableCustomBlockList = true;
            ViewModel.AddSelectedAutoHideProcesses(dialog.SelectedCandidates);
        }
    }

    private void OnPickFullscreenExclusionsClick(object sender, RoutedEventArgs e)
    {
        var candidates = ViewModel.GetAutoHideProcessCandidates(forExclusions: true);
        var dialog = new ProcessPickerDialog(
            candidates,
            "选择全屏时不用自动隐藏的软件",
            "可按程序名、窗口标题或文件位置搜索。选中的软件会加入排除白名单。",
            "添加到排除白名单",
            "已添加")
        {
            Owner = Window.GetWindow(this)
        };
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
