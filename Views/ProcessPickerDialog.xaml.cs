using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using VpnCampusGuard.Contracts;
using VpnCampusGuard.ViewModels;

namespace VpnCampusGuard.Views;

public partial class ProcessPickerDialog : Window
{
    public sealed class SelectableProcessItem : ObservableObject
    {
        private bool _isSelected;

        public SelectableProcessItem(RunningProcessCandidate candidate, string existingStatus = "已监控")
        {
            Candidate = candidate;
            StatusText = candidate.AlreadyMonitored ? existingStatus : "未添加";
        }

        public RunningProcessCandidate Candidate { get; }

        public string StatusText { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }

    private readonly List<SelectableProcessItem> _allItems;
    private readonly ObservableCollection<SelectableProcessItem> _filtered = new();

    public IReadOnlyList<RunningProcessCandidate> SelectedCandidates =>
        _allItems.Where(i => i.IsSelected).Select(i => i.Candidate).ToList();

    public ProcessPickerDialog(IReadOnlyList<RunningProcessCandidate> candidates)
        : this(candidates, title: null)
    {
    }

    public ProcessPickerDialog(IReadOnlyList<RunningProcessCandidate> candidates,
        string? title, string? description = null, string? confirmText = null, string existingStatus = "已监控")
    {
        InitializeComponent();
        if (title is not null) Title = PickerHeading.Text = title;
        if (description is not null) PickerDescription.Text = description;
        if (confirmText is not null) ConfirmButton.Content = confirmText;
        _allItems = candidates
            .OrderBy(c => c.AlreadyMonitored)
            .ThenBy(c => c.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(c => new SelectableProcessItem(c, existingStatus))
            .ToList();

        ApplyFilter(string.Empty);
        ProcessGrid.ItemsSource = _filtered;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_allItems is not null)
            ApplyFilter(SearchBox.Text);
    }

    private void ApplyFilter(string keyword)
    {
        _filtered.Clear();
        var k = keyword?.Trim() ?? string.Empty;
        foreach (var item in _allItems)
        {
            if (string.IsNullOrEmpty(k)
                || item.Candidate.ProcessName.Contains(k, StringComparison.OrdinalIgnoreCase)
                || (item.Candidate.SampleWindowTitle?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false)
                || (item.Candidate.ExecutablePath?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                _filtered.Add(item);
            }
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
