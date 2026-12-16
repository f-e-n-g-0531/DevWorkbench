using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record BranchHistoryPreferences
{
    public HashSet<string> Pinned { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> Hidden { get; init; } = new(StringComparer.Ordinal);
}

public partial class VcsView
{
    private sealed record BranchHistoryState(BranchHistoryPreferences Preferences)
    {
        internal HashSet<string> Filtered { get; } = new(StringComparer.Ordinal);
    }

    private sealed record BranchRowState(bool Pinned, bool Filtered, bool Hidden, VcsReference Branch)
    {
        public string PinHint => UiText.Format(Pinned ? "取消固定「{0}」" : "固定「{0}」", Branch.Label);
        public string FilterHint => UiText.Format(Filtered ? "移除分支筛选「{0}」" : "按分支「{0}」筛选提交", Branch.Label);
        public string VisibilityHint => UiText.Format(Hidden ? "在提交列表中显示「{0}」" : "在提交列表中隐藏「{0}」", Branch.Label);
        public bool HasUpstreamDifference => Branch.UpstreamDistance != default;
        public string UpstreamCounts => Branch.UpstreamDistance switch
        {
            (0, 0) => "",
            (var ahead, 0) => $"{ahead}↑",
            (0, var behind) => $"{behind}↓",
            (var ahead, var behind) => $"{ahead}↑ {behind}↓"
        };

        public string UpstreamHint => Branch.UpstreamDistance switch
        {
            (var ahead, 0) => UiText.Format("领先上游 {0} 个提交", ahead),
            (0, var behind) => UiText.Format("落后上游 {0} 个提交", behind),
            (var ahead, var behind) => UiText.Format("领先上游 {0} 个提交，落后 {1} 个提交", ahead, behind)
        };
    }

    private readonly Dictionary<string, BranchHistoryState> _branchHistory = new(StringComparer.OrdinalIgnoreCase);

    private BranchHistoryState GetBranchHistory(VcsRepository repository)
    {
        var key = RepositoryKey(repository);
        if (!_branchHistory.TryGetValue(key, out var state))
        {
            state = new(_preferences?.ReadBranchHistory(key) ?? new());
            _branchHistory.Add(key, state);
        }
        return state;
    }

    private static void UpdateBranchRow(TreeViewItem leaf, VcsReference reference, BranchHistoryState state)
    {
        var row = new BranchRowState(state.Preferences.Pinned.Contains(reference.Name),
            state.Filtered.Contains(reference.Name), state.Preferences.Hidden.Contains(reference.Name), reference);
        leaf.DataContext = row;
        if (row.HasUpstreamDifference)
        {
            leaf.SetBinding(ToolTipProperty, UiText.Bind(() => $"{reference.Label}\n{row.UpstreamHint}"));
            leaf.SetBinding(System.Windows.Automation.AutomationProperties.HelpTextProperty, UiText.Bind(() => row.UpstreamHint));
        }
    }

    private void ToggleBranchHistory(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { TemplatedParent: TreeViewItem { Tag: VcsReference { IsBranch: true } reference } leaf } button
            || !RepositoryMenuState.Ready || RepositoryTabs.SelectedItem is not VcsRepository { Kind: RepositoryKind.Git } repository
            || repository != _referenceRepository)
            return;

        var state = GetBranchHistory(repository);
        if (button.Name == "FilterBranch")
        {
            if (!state.Filtered.Remove(reference.Name))
            {
                state.Filtered.Add(reference.Name);
                if (state.Preferences.Hidden.Remove(reference.Name))
                    SaveBranchHistory();
            }
            UpdateBranchRow(leaf, reference, state);
            ShowReferenceHistory("");
            return;
        }

        if (button.Name == "PinBranch")
        {
            if (!state.Preferences.Pinned.Remove(reference.Name))
                state.Preferences.Pinned.Add(reference.Name);
            SaveBranchHistory();
            RebuildReferenceTree();
            return;
        }

        if (!state.Preferences.Hidden.Remove(reference.Name))
        {
            state.Preferences.Hidden.Add(reference.Name);
            state.Filtered.Remove(reference.Name);
        }
        SaveBranchHistory();
        UpdateBranchRow(leaf, reference, state);
        if (HistoryView.IsChecked == true)
            LoadHistory(repository, (ComparisonParent.SelectedItem as ParentChoice)?.Id, refresh: true);

        void SaveBranchHistory()
        {
            try
            {
                _preferences?.RememberBranchHistory(RepositoryKey(repository), state.Preferences);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ToolTip = UiText.Format("无法保存分支显示设置。{0}", error.Message);
            }
        }
    }
}
