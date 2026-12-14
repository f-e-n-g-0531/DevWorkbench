using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace DevWorkbench.Desktop;

internal sealed partial class AiReviewModelPicker : WorkbenchDialog
{
    private readonly Candidate[] _candidates;
    private readonly ListCollectionView _view;
    private string _query = "";

    public AiReviewModelPicker(IEnumerable<AiReviewModel> candidates)
    {
        _candidates = candidates.Select(model => new Candidate(model, RefreshSelection))
            .OrderBy(candidate => candidate.Label, StringComparer.OrdinalIgnoreCase).ToArray();
        _view = new(_candidates)
        {
            Filter = item => ((Candidate)item).Label.Contains(_query, StringComparison.OrdinalIgnoreCase)
        };
        InitializeComponent();
        ModelResults.ItemsSource = _view;
        RefreshSelection();
    }

    internal AiReviewModel[] SelectedModels => _candidates.Where(candidate => candidate.Include).Select(candidate => candidate.Model).ToArray();

    private void FilterModels(object sender, TextChangedEventArgs e)
    {
        _query = ModelQuery.Text.Trim();
        _view.Refresh();
    }

    private void RefreshSelection()
    {
        var count = _candidates.Count(candidate => candidate.Include);
        AddSelectedModels.IsEnabled = count > 0;
        SelectionCount.Text = UiText.Format("已选 {0} 个模型", count);
    }

    private void ConfirmModels(object sender, RoutedEventArgs e) => DialogResult = true;

    private sealed class Candidate(AiReviewModel model, Action changed)
    {
        private bool _include;

        public AiReviewModel Model { get; } = model;
        public string Label => Model.Label;
        public bool Include
        {
            get => _include;
            set
            {
                if (_include == value)
                    return;
                _include = value;
                changed();
            }
        }
    }
}
