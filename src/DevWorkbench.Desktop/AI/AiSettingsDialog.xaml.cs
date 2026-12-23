using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

internal sealed partial class AiSettingsDialog : WorkbenchDialog
{
    private readonly AiSettingsStore _store;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ObservableCollection<AiReviewProfile> _profiles;
    private readonly ObservableCollection<AiReviewModelEditor> _models = new();
    private AiReviewSettings _saved;
    private AiReviewProfile _active;
    private bool _clearRequested;
    private bool _loading;
    private bool _busy;

    internal AiSettingsDialog(AiReviewSettings settings, AiSettingsStore store)
    {
        _store = store;
        _saved = settings;
        _profiles = new(settings.EffectiveProfiles);
        if (_profiles.Count == 0)
            _profiles.Add(NewProfile());
        _active = _profiles.FirstOrDefault(profile => profile.Id == settings.ActiveProfileId) ?? _profiles[0];

        InitializeComponent();
        ProfilePicker.ItemsSource = _profiles;
        ModelGrid.ItemsSource = _models;
        DefaultModel.ItemsSource = new ListCollectionView(_models);
        Protocol.ItemsSource = new[]
        {
            new ProtocolOption(UiText.Get("OpenAI Chat Completions（兼容接口）"), AiReviewProtocol.OpenAiChatCompletions),
            new ProtocolOption(UiText.Get("OpenAI Responses"), AiReviewProtocol.OpenAiResponses),
            new ProtocolOption(UiText.Get("Anthropic Messages"), AiReviewProtocol.AnthropicMessages),
            new ProtocolOption(UiText.Get("Gemini generateContent"), AiReviewProtocol.GeminiGenerateContent)
        };
        DefaultModel.SelectionChanged += (_, _) => Test.IsEnabled = !_busy && DefaultModel.SelectedItem is AiReviewModelEditor;
        ApiKey.PasswordChanged += (_, _) =>
        {
            if (ApiKey.Password.Length > 0)
                _clearRequested = false;
            UpdateKeyState();
        };
        Protocol.SelectionChanged += (_, _) => UpdateEndpointHint();
        ProfilePicker.SelectedItem = _active;
        LoadProfile(_active);
    }

    protected override void OnClosed(EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    private void SelectProfile(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProfilePicker.SelectedItem is not AiReviewProfile next)
            return;
        if (next.Id == _active.Id)
            return;
        if (!TrySaveActive())
        {
            _loading = true;
            ProfilePicker.SelectedItem = _active;
            _loading = false;
            return;
        }
        LoadProfile(next);
    }

    private void AddProfile(object sender, RoutedEventArgs e)
    {
        if (!TrySaveActive())
            return;
        _active = NewProfile();
        _profiles.Add(_active);
        LoadProfile(_active);
        ProfilePicker.SelectedItem = _active;
    }

    private void RemoveProfile(object sender, RoutedEventArgs e)
    {
        if (!TrySaveActive())
            return;
        if (_profiles.Count <= 1)
        {
            _active = NewProfile();
            _profiles[0] = _active;
        }
        else
        {
            var index = _profiles.IndexOf(_active);
            _profiles.Remove(_active);
            _active = _profiles[Math.Clamp(index, 0, _profiles.Count - 1)];
        }
        _loading = true;
        ProfilePicker.SelectedItem = _active;
        _loading = false;
        LoadProfile(_active);
    }

    private void AddModel(object sender, RoutedEventArgs e)
    {
        _models.Add(new(new("")));
        DefaultModel.SelectedItem ??= _models[^1];
        if (_models.Count == 1)
            DefaultModel.SelectedItem = _models[0];
    }

    private void SelectModels(object sender, SelectionChangedEventArgs e)
    {
        var count = ModelGrid.SelectedItems.Count;
        RemoveModel.IsEnabled = count > 0;
        RemoveModel.Content = count > 1 ? UiText.Format("删除所选 ({0})", count) : UiText.Get("删除模型");
    }

    private void ModelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || Keyboard.Modifiers != ModifierKeys.None || !RemoveModel.IsEnabled
            || e.OriginalSource is not (DataGridCell { IsEditing: false } or DataGrid))
            return;
        e.Handled = true;
        RemoveSelectedModels();
    }

    private async void FetchModels(object sender, RoutedEventArgs e)
    {
        var dialogToken = _lifetime.Token;
        try
        {
            var service = ReadService();
            ModelGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            ModelGrid.CommitEdit(DataGridEditingUnit.Row, true);
            SetBusy(true);
            Notice.Text = UiText.Get("正在获取模型…");
            var fetched = await AiServiceClient.FetchModelsAsync(service, dialogToken);
            dialogToken.ThrowIfCancellationRequested();
            var existing = _models.Select(model => model.Id.Trim()).ToHashSet(StringComparer.Ordinal);
            var candidates = fetched.Where(model => !existing.Contains(model.Id)).ToArray();
            if (candidates.Length == 0)
            {
                Notice.Text = UiText.Get(fetched.Length == 0 ? "服务未返回模型。" : "返回的模型都已添加。");
                return;
            }
            var picker = new AiReviewModelPicker(candidates) { Owner = this };
            Notice.Text = "";
            if (picker.ShowDialog() != true)
                return;
            var selected = picker.SelectedModels;
            foreach (var model in selected)
                _models.Add(new(model));
            DefaultModel.SelectedItem ??= _models.FirstOrDefault();
            Notice.Text = UiText.Format("已添加 {0} 个模型。", selected.Length);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            if (!dialogToken.IsCancellationRequested)
                Notice.Text = error.Message;
        }
        finally
        {
            if (!dialogToken.IsCancellationRequested)
                SetBusy(false);
        }
    }

    private async void TestConnection(object sender, RoutedEventArgs e)
    {
        var dialogToken = _lifetime.Token;
        if (!TrySaveActive())
            return;
        SetBusy(true);
        Notice.Text = UiText.Get("正在测试 AI 接口…");
        try
        {
            await AiCodeReview.TestConnectionAsync(_active, dialogToken);
            Notice.Text = UiText.Get("AI 接口测试成功。测试请求未包含仓库内容。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or AiReviewTimeoutException or OperationCanceledException)
        {
            if (!dialogToken.IsCancellationRequested)
                Notice.Text = error.Message;
        }
        finally
        {
            if (!dialogToken.IsCancellationRequested)
                SetBusy(false);
        }
    }

    private void ClearKey(object sender, RoutedEventArgs e)
    {
        _clearRequested = true;
        ApiKey.Clear();
        UpdateKeyState();
    }

    private void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (!TrySaveActive())
            return;
        ProfilePicker.SelectedItem = _active;
        if (TryPersistSettings())
        {
            DialogResult = true;
        }
    }

    private void RemoveModels(object sender, RoutedEventArgs e) => RemoveSelectedModels();

    private void RemoveSelectedModels()
    {
        if (_busy || !ModelGrid.CommitEdit(DataGridEditingUnit.Cell, true)
            || !ModelGrid.CommitEdit(DataGridEditingUnit.Row, true))
            return;
        var selected = ModelGrid.SelectedItems.OfType<AiReviewModelEditor>().ToHashSet();
        var replaceDefault = DefaultModel.SelectedItem is AiReviewModelEditor current && selected.Contains(current);
        ModelGrid.UnselectAll();
        for (var i = _models.Count - 1; i >= 0; i--)
            if (selected.Contains(_models[i]))
                _models.RemoveAt(i);
        if (replaceDefault)
            DefaultModel.SelectedItem = _models.FirstOrDefault();
    }

    private bool TryPersistSettings()
    {
        try
        {
            _saved = _saved.WithProfiles(_profiles, _active.Id);
            _store.Save(_saved);
            UpdateKeyState();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Notice.Text = UiText.Get("无法保存 AI 审查配置。请检查用户配置目录的写入权限和磁盘空间后重试。");
            return false;
        }
    }

    private void SetBusy(bool value)
    {
        _busy = value;
        ProfileBar.IsEnabled = Body.IsEnabled = Save.IsEnabled = !_busy;
        Test.IsEnabled = !_busy && DefaultModel.SelectedItem is AiReviewModelEditor;
    }

    private AiReviewProfile ReadService()
    {
        var address = Endpoint.Text.Trim();
        if (address.Length > 0 && AiReviewSettings.ValidateAddress(address) is null)
            throw new InvalidDataException(UiText.Get("请输入有效的 HTTPS 地址（本机地址可用 HTTP）；地址不能包含用户名、密码、查询参数或片段。"));
        var enteredKey = ApiKey.Password;
        if (enteredKey.Any(character => character is < (char)33 or > (char)126))
            throw new InvalidDataException(UiText.Get("API 密钥只能包含可见 ASCII 字符，不能包含空格或换行。"));
        var original = _active.BaseAddress;
        var next = AiReviewSettings.ValidateAddress(address);
        var sameOrigin = original is not null && next is not null
            && original.Scheme == next.Scheme && original.IdnHost == next.IdnHost && original.Port == next.Port;
        if (!sameOrigin && !_clearRequested && enteredKey.Length == 0 && !string.IsNullOrEmpty(_active.ApiKey))
            throw new InvalidDataException(UiText.Get("服务地址已更换，请重新输入或清除密钥。"));
        return _active with
        {
            Name = ServiceName.Text.Trim(),
            Protocol = (AiReviewProtocol)(Protocol.SelectedValue ?? AiReviewProtocol.OpenAiChatCompletions),
            Endpoint = address,
            ApiKey = _clearRequested ? "" : enteredKey.Length > 0 ? enteredKey : _active.ApiKey ?? ""
        };
    }

    private bool TrySaveActive()
    {
        try
        {
            ModelGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            ModelGrid.CommitEdit(DataGridEditingUnit.Row, true);
            var modelEntries = _models.Select(model => model.ToModel()).ToArray();
            if (modelEntries.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() != modelEntries.Length)
                throw new InvalidDataException(UiText.Get("模型 ID 不能重复。"));
            var defaultId = (DefaultModel.SelectedItem as AiReviewModelEditor)?.Id.Trim() ?? "";
            if (defaultId.Length > 0 && !modelEntries.Any(model => model.Id == defaultId))
                throw new InvalidDataException(UiText.Get("默认模型必须属于当前服务的模型列表。"));
            var service = ReadService();
            if (modelEntries.Length > 0 && (service.Endpoint.Length == 0 || defaultId.Length == 0))
                throw new InvalidDataException(UiText.Get("有模型时必须填写 API 地址并选择默认模型。"));
            var current = _profiles.First(profile => profile.Id == _active.Id);
            _active = service with
            {
                Models = modelEntries,
                DefaultModelId = defaultId
            };
            var selection = ProfilePicker.SelectedItem as AiReviewProfile;
            _loading = true;
            _profiles[_profiles.IndexOf(current)] = _active;
            ProfilePicker.SelectedItem = selection?.Id == _active.Id ? _active : selection;
            _loading = false;
            Notice.Text = "";
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or InvalidOperationException)
        {
            Notice.Text = error.Message;
            return false;
        }
    }

    private void LoadProfile(AiReviewProfile profile)
    {
        _loading = true;
        _active = profile;
        _clearRequested = false;
        ServiceName.Text = profile.Name ?? "";
        Protocol.SelectedValue = profile.Protocol;
        Endpoint.Text = profile.Endpoint ?? "";
        ApiKey.Clear();
        _models.Clear();
        foreach (var model in profile.ModelCatalog)
            _models.Add(new(model));
        DefaultModel.SelectedItem = _models.FirstOrDefault(model => model.Id == profile.DefaultModelId)
            ?? _models.FirstOrDefault();
        Notice.Text = "";
        _loading = false;
        UpdateKeyState();
        UpdateEndpointHint();
    }

    private void UpdateKeyState()
    {
        KeyState.Text = UiText.Format("{0} · {1}", UiText.Get((_active.ApiKey?.Length ?? 0) > 0 && !_clearRequested ? "已保存密钥" : "未保存密钥"),
            _clearRequested ? UiText.Get("保存后将清除密钥。") : ApiKey.Password.Length > 0
                ? UiText.Get("保存后将保存或替换密钥。") : UiText.Get("留空保留已保存密钥。"));
        Clear.IsEnabled = (_active.ApiKey?.Length ?? 0) > 0 || ApiKey.Password.Length > 0;
    }

    private void UpdateEndpointHint()
    {
        EndpointHint.Text = Protocol.SelectedValue is AiReviewProtocol selectedProtocol
            ? UiText.Get(selectedProtocol switch
            {
                AiReviewProtocol.OpenAiChatCompletions => "填写服务根地址或完整的 /chat/completions 地址。",
                AiReviewProtocol.OpenAiResponses => "填写服务根地址或完整的 /responses 地址。",
                AiReviewProtocol.AnthropicMessages => "填写 Anthropic API 根地址，自动请求 /v1/messages。",
                AiReviewProtocol.GeminiGenerateContent => "填写 Gemini API 根地址，模型路径由选中的模型 ID 生成。密钥通过请求头发送。",
                _ => ""
            }) : "";
    }

    private void PasteModels(object sender, RoutedEventArgs e)
    {
        var pasteDialog = new WorkbenchDialog
        {
            Owner = this, Title = UiText.Get("批量粘贴模型 ID"), Width = 520, Height = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var content = new DockPanel { Margin = new Thickness(16) };
        pasteDialog.Content = content;
        var pasteActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(pasteActions, Dock.Bottom);
        content.Children.Add(pasteActions);
        var pasteText = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        content.Children.Add(pasteText);
        var import = new Button { Content = UiText.Get("导入"), IsDefault = true, MinWidth = 84, Margin = new Thickness(0, 10, 8, 0) };
        import.Click += (_, _) => pasteDialog.DialogResult = true;
        pasteActions.Children.Add(import);
        pasteActions.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 84, Margin = new Thickness(0, 10, 0, 0) });
        if (pasteDialog.ShowDialog() != true)
            return;
        var existing = _models.Select(model => model.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in pasteText.Text.Split(new char[] { '\r', '\n', '\t', ',' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (existing.Add(id))
                _models.Add(new(new(id)));
        if (DefaultModel.SelectedItem is null)
            DefaultModel.SelectedItem = _models.FirstOrDefault();
    }

    private static AiReviewProfile NewProfile() => new(Guid.NewGuid().ToString("N"), UiText.Get("新服务"),
        AiReviewProtocol.OpenAiChatCompletions, "", "", [], "");

    private sealed record ProtocolOption(string Label, AiReviewProtocol Value);
}
