using System.Collections.ObjectModel;
using System.Windows;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;

namespace VpnCampusGuard.Views;

public partial class NetworkCaptureDialog : Window
{
    public sealed class CapturedNetworkItem : ObservableObject
    {
        private bool _isSelected = true;

        public string Category { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty; // SSID / CIDR / GW / DNS
        public string Value { get; init; } = string.Empty;
        public string SourceAdapter { get; init; } = string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }

    public ObservableCollection<CapturedNetworkItem> Items { get; } = new();

    public IReadOnlyList<string> SelectedSsids => Items.Where(i => i.IsSelected && i.Kind == "SSID").Select(i => i.Value).ToList();
    public IReadOnlyList<string> SelectedCidrs => Items.Where(i => i.IsSelected && i.Kind == "CIDR").Select(i => i.Value).ToList();
    public IReadOnlyList<string> SelectedGateways => Items.Where(i => i.IsSelected && i.Kind == "GW").Select(i => i.Value).ToList();
    public IReadOnlyList<string> SelectedDnsSuffixes => Items.Where(i => i.IsSelected && i.Kind == "DNS").Select(i => i.Value).ToList();

    public NetworkCaptureDialog(CurrentNetworkProfileSnapshot snapshot)
    {
        InitializeComponent();

        if (snapshot.LocationPermissionRestricted)
        {
            LocationBanner.Visibility = Visibility.Visible;
            LocationWarningTextBlock.Text = snapshot.LocationPermissionHint
                ?? "Windows 定位权限已关闭，未能读取 Wi-Fi SSID。仍可勾选下方 IPv4 网段、默认网关或 DNS 后缀作为可靠识别依据。";
        }

        var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var adapter in snapshot.PhysicalAdapters)
        {
            string source = $"{adapter.Name} ({adapter.Description} · {adapter.InterfaceType})";

            if (!string.IsNullOrWhiteSpace(adapter.SsidOrProfileName) && dedup.Add($"SSID:{adapter.SsidOrProfileName}"))
            {
                Items.Add(new CapturedNetworkItem
                {
                    Category = "Wi-Fi SSID / 配置文件",
                    Kind = "SSID",
                    Value = adapter.SsidOrProfileName.Trim(),
                    SourceAdapter = source,
                    IsSelected = true
                });
            }

            foreach (var cidr in adapter.IPv4Cidrs)
            {
                if (!string.IsNullOrWhiteSpace(cidr) && dedup.Add($"CIDR:{cidr}"))
                {
                    Items.Add(new CapturedNetworkItem
                    {
                        Category = "IPv4 CIDR 网段",
                        Kind = "CIDR",
                        Value = cidr.Trim(),
                        SourceAdapter = source,
                        IsSelected = true
                    });
                }
            }

            foreach (var gw in adapter.DefaultGateways)
            {
                if (!string.IsNullOrWhiteSpace(gw) && dedup.Add($"GW:{gw}"))
                {
                    Items.Add(new CapturedNetworkItem
                    {
                        Category = "默认网关",
                        Kind = "GW",
                        Value = gw.Trim(),
                        SourceAdapter = source,
                        IsSelected = true
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(adapter.DnsSuffix) && dedup.Add($"DNS:{adapter.DnsSuffix}"))
            {
                Items.Add(new CapturedNetworkItem
                {
                    Category = "DNS 后缀",
                    Kind = "DNS",
                    Value = adapter.DnsSuffix.Trim(),
                    SourceAdapter = source,
                    IsSelected = true
                });
            }
        }

        if (Items.Count == 0)
        {
            LocationBanner.Visibility = Visibility.Visible;
            LocationWarningTextBlock.Text = "未检测到处于连接状态的活动物理网卡（或当前物理网卡未分配 IPv4 信息）。请先连入目标校园网后再提取。";
        }

        ItemsList.ItemsSource = Items;
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in Items)
        {
            item.IsSelected = true;
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
