using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace DevWorkbench.Desktop;

public partial class MainWindow
{
    private void OpenAiReview(object sender, RoutedEventArgs e) => Navigation.SelectedItem = AiReviewTab;

    private void ConfigureAiReview(object sender, RoutedEventArgs e)
    {
        AiReviewSettings saved;
        try { saved = _session.ReadAiReviewSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowNotice(error.Message);
            saved = new();
        }

        var profiles = new ObservableCollection<AiReviewProfile>(saved.EffectiveProfiles);
        if (profiles.Count == 0)
            profiles.Add(NewProfile());
        var active = profiles.FirstOrDefault(profile => profile.Id == saved.ActiveProfileId) ?? profiles[0];
        var savedKey = active.ApiKey ?? "";
        var clearRequested = false;
        var loading = false;
        var models = new ObservableCollection<AiReviewModelEditor>();
        var dialog = new WorkbenchDialog
        {
            Owner = this, Title = UiText.Get("AI 配置…"), Width = 920, Height = 760, MinWidth = 760, MinHeight = 560,
            ResizeMode = ResizeMode.CanResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var outer = new DockPanel { Margin = new Thickness(16) };
        dialog.Content = outer;
        var profileBar = new DockPanel { Margin = new Thickness(0, 0, 0, 12), LastChildFill = true };
        DockPanel.SetDock(profileBar, Dock.Top);
        outer.Children.Add(profileBar);
        var profileButtons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(profileButtons, Dock.Right);
        profileBar.Children.Add(profileButtons);
        var addProfile = new Button { Content = UiText.Get("新增服务"), MinWidth = 84, Margin = new Thickness(6, 0, 0, 0) };
        var removeProfile = new Button { Content = UiText.Get("删除服务"), MinWidth = 84, Margin = new Thickness(6, 0, 0, 0) };
        profileButtons.Children.Add(addProfile);
        profileButtons.Children.Add(removeProfile);
        var profilePicker = new ComboBox { ItemsSource = profiles, DisplayMemberPath = nameof(AiReviewProfile.Name), MinWidth = 240 };
        AutomationProperties.SetAutomationId(profilePicker, "AiReviewProfilePicker");
        profileBar.Children.Add(profilePicker);

        var body = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var panel = new StackPanel();
        body.Content = panel;

        var serviceName = new TextBox();
        AddField("名称", serviceName, "AiReviewServiceName");
        var protocol = new ComboBox { MinWidth = 320, HorizontalAlignment = HorizontalAlignment.Stretch };
        protocol.ItemsSource = new[]
        {
            new ProtocolOption(UiText.Get("OpenAI Chat Completions（兼容接口）"), AiReviewProtocol.OpenAiChatCompletions),
            new ProtocolOption(UiText.Get("OpenAI Responses"), AiReviewProtocol.OpenAiResponses),
            new ProtocolOption(UiText.Get("Anthropic Messages"), AiReviewProtocol.AnthropicMessages),
            new ProtocolOption(UiText.Get("Gemini generateContent"), AiReviewProtocol.GeminiGenerateContent)
        };
        protocol.DisplayMemberPath = nameof(ProtocolOption.Label);
        protocol.SelectedValuePath = nameof(ProtocolOption.Value);
        AddField("接口协议", protocol, "AiReviewProtocol");
        var endpoint = new TextBox();
        AddField("API 地址", endpoint, "AiReviewEndpoint");
        var endpointHint = Hint();
        panel.Children.Add(endpointHint);

        var key = new PasswordBox();
        AutomationProperties.SetHelpText(key, UiText.Get("留空表示保留现有密钥；输入新密钥表示替换。"));
        AddField("API Key", key, "AiReviewApiKey");
        var keyInfo = new DockPanel { LastChildFill = true, Margin = new Thickness(0, -5, 0, 12) };
        var clear = new Button { Content = UiText.Get("清除密钥"), MinWidth = 84, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(clear, "AiReviewClearApiKey");
        DockPanel.SetDock(clear, Dock.Right);
        keyInfo.Children.Add(clear);
        var keyState = Hint();
        keyInfo.Children.Add(keyState);
        panel.Children.Add(keyInfo);

        var modelTitle = new DockPanel { Margin = new Thickness(0, 8, 0, 4) };
        var modelActions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(modelActions, Dock.Right);
        modelTitle.Children.Add(modelActions);
        var addModel = new Button { Content = UiText.Get("添加模型"), MinWidth = 84, Margin = new Thickness(6, 0, 0, 0) };
        var removeModel = new Button { Content = UiText.Get("删除模型"), MinWidth = 84, Margin = new Thickness(6, 0, 0, 0) };
        var pasteModels = new Button { Content = UiText.Get("批量粘贴"), MinWidth = 84, Margin = new Thickness(6, 0, 0, 0) };
        var fetchModels = new Button { Content = UiText.Get("获取模型"), MinWidth = 84, Margin = new Thickness(6, 0, 0, 0) };
        modelActions.Children.Add(addModel);
        modelActions.Children.Add(removeModel);
        modelActions.Children.Add(pasteModels);
        modelActions.Children.Add(fetchModels);
        modelTitle.Children.Add(new TextBlock { Text = UiText.Get("模型"), FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(modelTitle);
        panel.Children.Add(Hint("上下文 128000、最大输出 4096 为可编辑建议值，不代表服务商规格；获取模型可更新模型信息。图片能力仅记录，代码审查目前发送文本差异。"));

        var modelGrid = new DataGrid
        {
            ItemsSource = models, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserResizeRows = false, HeadersVisibility = DataGridHeadersVisibility.Column,
            SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
            MinHeight = 110, MaxHeight = 230, Margin = new Thickness(0, 8, 0, 12)
        };
        AddColumn("模型 ID", "Id", new DataGridLength(2, DataGridLengthUnitType.Star));
        AddColumn("显示名称", "DisplayName", new DataGridLength(1.5, DataGridLengthUnitType.Star));
        AddColumn("上下文", "ContextTokens", 90);
        AddColumn("最大输出", "MaxOutputTokens", 90);
        AddColumn("推理档位", "ReasoningEffort", 92);
        var imageColumn = new DataGridCheckBoxColumn { Header = UiText.Get("支持图片"), Binding = new Binding(nameof(AiReviewModelEditor.SupportsImages)) { Mode = BindingMode.TwoWay }, Width = 78 };
        modelGrid.Columns.Add(imageColumn);
        panel.Children.Add(modelGrid);

        var defaultModel = new ComboBox { ItemsSource = models, MinWidth = 340, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(defaultModel, "AiReviewDefaultModel");
        AddField("默认模型", defaultModel, "AiReviewDefaultModelLabel");

        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchWarning");
        panel.Children.Add(notice);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        outer.Children.Add(buttons);
        outer.Children.Add(body);
        var save = new Button { Content = UiText.Get("保存"), IsDefault = true, MinWidth = 84 };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetAutomationId(save, "AiReviewSave");
        buttons.Children.Add(save);
        var test = new Button { Content = UiText.Get("测试链接"), IsEnabled = false, MinWidth = 84, Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(test);
        defaultModel.SelectionChanged += (_, _) => test.IsEnabled = defaultModel.SelectedItem is AiReviewModelEditor;
        buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 84, Margin = new Thickness(8, 0, 0, 0) });

        profilePicker.SelectionChanged += (_, _) =>
        {
            if (loading || profilePicker.SelectedItem is not AiReviewProfile next)
                return;
            if (next.Id == active.Id)
                return;
            if (!TrySaveActive())
            {
                loading = true;
                profilePicker.SelectedItem = active;
                loading = false;
                return;
            }
            active = profiles.First(profile => profile.Id == active.Id);
            LoadProfile(next);
        };
        addProfile.Click += (_, _) =>
        {
            if (!TrySaveActive())
                return;
            active = NewProfile();
            profiles.Add(active);
            LoadProfile(active);
            profilePicker.SelectedItem = active;
        };
        removeProfile.Click += (_, _) =>
        {
            if (!TrySaveActive())
                return;
            if (profiles.Count <= 1)
            {
                active = NewProfile();
                profiles[0] = active;
            }
            else
            {
                var index = profiles.IndexOf(active);
                profiles.Remove(active);
                active = profiles[Math.Clamp(index, 0, profiles.Count - 1)];
            }
            loading = true;
            profilePicker.SelectedItem = active;
            loading = false;
            LoadProfile(active);
        };
        addModel.Click += (_, _) =>
        {
            models.Add(new(new("")));
            defaultModel.SelectedItem ??= models[^1];
            if (models.Count == 1)
                defaultModel.SelectedItem = models[0];
        };
        removeModel.Click += (_, _) =>
        {
            if (modelGrid.SelectedItem is AiReviewModelEditor selected)
                models.Remove(selected);
            if (defaultModel.SelectedItem is not null && !models.Contains((AiReviewModelEditor)defaultModel.SelectedItem))
                defaultModel.SelectedItem = models.FirstOrDefault();
        };
        pasteModels.Click += (_, _) => PasteModels();
        AutomationProperties.SetAutomationId(fetchModels, "AiReviewFetchModels");
        fetchModels.Click += async (_, _) =>
        {
            if (!TrySaveActive())
                return;
            fetchModels.IsEnabled = test.IsEnabled = save.IsEnabled = false;
            notice.Text = UiText.Get("正在获取模型…");
            try
            {
                var selectedModelId = (defaultModel.SelectedItem as AiReviewModelEditor)?.Id;
                var fetched = await AiCodeReview.FetchModelsAsync(active, CancellationToken.None);
                foreach (var model in fetched)
                {
                    var existing = models.FirstOrDefault(item => item.Id == model.Id);
                    if (existing is null)
                        models.Add(new(model));
                    else
                    {
                        var index = models.IndexOf(existing);
                        models[index] = new(model);
                    }
                }
                defaultModel.SelectedItem = models.FirstOrDefault(model => model.Id == selectedModelId)
                    ?? models.FirstOrDefault();
                notice.Text = UiText.Format("已获取 {0} 个模型。", fetched.Length);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                notice.Text = error.Message;
            }
            finally
            {
                fetchModels.IsEnabled = save.IsEnabled = true;
                test.IsEnabled = defaultModel.SelectedItem is AiReviewModelEditor;
            }
        };
        AutomationProperties.SetAutomationId(test, "AiReviewTestConnection");
        test.Click += async (_, _) =>
        {
            if (!TrySaveActive())
                return;
            if (!TryPersistSettings())
                return;
            fetchModels.IsEnabled = test.IsEnabled = save.IsEnabled = false;
            notice.Text = UiText.Get("正在测试 AI 接口…");
            try
            {
                await AiCodeReview.TestConnectionAsync(active, CancellationToken.None);
                notice.Text = UiText.Get("AI 接口测试成功。测试请求未包含仓库内容。");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or AiReviewTimeoutException or OperationCanceledException)
            {
                notice.Text = error.Message;
            }
            finally
            {
                fetchModels.IsEnabled = save.IsEnabled = true;
                test.IsEnabled = defaultModel.SelectedItem is AiReviewModelEditor;
            }
        };
        clear.Click += (_, _) =>
        {
            clearRequested = true;
            key.Clear();
            UpdateKeyState();
        };
        key.PasswordChanged += (_, _) =>
        {
            if (key.Password.Length > 0)
                clearRequested = false;
            UpdateKeyState();
        };
        protocol.SelectionChanged += (_, _) => UpdateEndpointHint();
        save.Click += (_, _) =>
        {
            if (!TrySaveActive())
                return;
            profilePicker.SelectedItem = active;
            if (TryPersistSettings())
            {
                ShowNotice();
                dialog.DialogResult = true;
            }
        };

        profilePicker.SelectedItem = active;
        LoadProfile(active);
        bool TryPersistSettings()
        {
            try
            {
                saved = saved.WithProfiles(profiles, active.Id);
                _session.RememberAiReviewSettings(saved);
                UpdateKeyState();
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
            {
                notice.Text = UiText.Get("无法保存 AI 审查配置。请检查用户配置目录的写入权限和磁盘空间后重试。");
                return false;
            }
        }
        dialog.ShowDialog();

        bool TrySaveActive()
        {
            try
            {
                modelGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                modelGrid.CommitEdit(DataGridEditingUnit.Row, true);
                var modelEntries = models.Select(model => model.ToModel()).ToArray();
                if (modelEntries.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() != modelEntries.Length)
                    throw new InvalidDataException(UiText.Get("模型 ID 不能重复。"));
                var defaultId = (defaultModel.SelectedItem as AiReviewModelEditor)?.Id.Trim() ?? "";
                if (defaultId.Length > 0 && !modelEntries.Any(model => model.Id == defaultId))
                    throw new InvalidDataException(UiText.Get("默认模型必须属于当前服务的模型列表。"));
                var address = endpoint.Text.Trim();
                if (address.Length > 0 && AiReviewSettings.ValidateAddress(address) is null)
                    throw new InvalidDataException(UiText.Get("请输入有效的 HTTPS 地址（本机地址可用 HTTP）；地址不能包含用户名、密码、查询参数或片段。"));
                if (key.Password.Any(character => character is < (char)33 or > (char)126))
                    throw new InvalidDataException(UiText.Get("API 密钥只能包含可见 ASCII 字符，不能包含空格或换行。"));
                if (modelEntries.Length > 0 && (address.Length == 0 || defaultId.Length == 0))
                    throw new InvalidDataException(UiText.Get("有模型时必须填写 API 地址并选择默认模型。"));
                var current = profiles.First(profile => profile.Id == active.Id);
                savedKey = ResolveAiReviewApiKey(savedKey, key.Password, clearRequested);
                active = current with
                {
                    Name = serviceName.Text.Trim(),
                    Protocol = (AiReviewProtocol)(protocol.SelectedValue ?? AiReviewProtocol.OpenAiChatCompletions),
                    Endpoint = address,
                    ApiKey = savedKey,
                    Models = modelEntries,
                    DefaultModelId = defaultId
                };
                var index = profiles.IndexOf(current);
                profiles[index] = active;
                notice.Text = "";
                return true;
            }
            catch (Exception error) when (error is InvalidDataException or FormatException or InvalidOperationException)
            {
                notice.Text = error.Message;
                return false;
            }
        }

        void LoadProfile(AiReviewProfile profile)
        {
            loading = true;
            active = profile;
            savedKey = profile.ApiKey ?? "";
            clearRequested = false;
            serviceName.Text = profile.Name ?? "";
            protocol.SelectedValue = profile.Protocol;
            endpoint.Text = profile.Endpoint ?? "";
            key.Clear();
            models.Clear();
            foreach (var model in profile.ModelCatalog)
                models.Add(new(model));
            defaultModel.SelectedItem = models.FirstOrDefault(model => model.Id == profile.DefaultModelId)
                ?? models.FirstOrDefault();
            notice.Text = "";
            loading = false;
            UpdateKeyState();
            UpdateEndpointHint();
        }

        void UpdateKeyState()
        {
            keyState.Text = UiText.Format("{0} · {1}", UiText.Get(savedKey.Length > 0 && !clearRequested ? "已保存密钥" : "未保存密钥"),
                clearRequested ? UiText.Get("保存后将清除密钥。") : key.Password.Length > 0
                    ? UiText.Get("保存后将保存或替换密钥。") : UiText.Get("留空保留已保存密钥。"));
            clear.IsEnabled = savedKey.Length > 0 || key.Password.Length > 0;
        }

        void UpdateEndpointHint()
        {
            endpointHint.Text = protocol.SelectedValue is AiReviewProtocol selectedProtocol
                ? UiText.Get(selectedProtocol switch
                {
                    AiReviewProtocol.OpenAiChatCompletions => "填写服务根地址或完整的 /chat/completions 地址。",
                    AiReviewProtocol.OpenAiResponses => "填写服务根地址或完整的 /responses 地址。",
                    AiReviewProtocol.AnthropicMessages => "填写 Anthropic API 根地址，自动请求 /v1/messages。",
                    AiReviewProtocol.GeminiGenerateContent => "填写 Gemini API 根地址，模型路径由选中的模型 ID 生成。密钥通过请求头发送。",
                    _ => ""
                }) : "";
        }

        void PasteModels()
        {
            var pasteDialog = new WorkbenchDialog
            {
                Owner = dialog, Title = UiText.Get("批量粘贴模型 ID"), Width = 520, Height = 440,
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
            var existing = models.Select(model => model.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in pasteText.Text.Split(['\r', '\n', '\t', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (existing.Add(id))
                    models.Add(new(new(id)));
            if (defaultModel.SelectedItem is null)
                defaultModel.SelectedItem = models.FirstOrDefault();
        }

        void AddField(string label, Control control, string automationId)
        {
            var title = UiText.Get(label);
            panel.Children.Add(new Label { Content = title, Target = control, Padding = new Thickness(0, 2, 0, 4) });
            AutomationProperties.SetName(control, title);
            AutomationProperties.SetAutomationId(control, automationId);
            control.Margin = new Thickness(0, 0, 0, 6);
            panel.Children.Add(control);
        }

        void AddColumn(string header, string property, DataGridLength width)
        {
            modelGrid.Columns.Add(new DataGridTextColumn
            {
                Header = UiText.Get(header),
                Binding = new Binding(property) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = width
            });
        }

        static TextBlock Hint(string? text = null)
        {
            var hint = new TextBlock { Text = text is null ? "" : UiText.Get(text), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -2, 0, 10) };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
            return hint;
        }

        static AiReviewProfile NewProfile() => new(Guid.NewGuid().ToString("N"), UiText.Get("新服务"),
            AiReviewProtocol.OpenAiChatCompletions, "", "", [], "");
    }

    internal void StartAiReview(string scope, Func<CancellationToken, Task<string>> collect)
    {
        if (AiReview.IsRunning)
        {
            Navigation.SelectedItem = AiReviewTab;
            return;
        }
        AiReviewSettings settings;
        try { settings = _session.ReadAiReviewSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowNotice(error.Message);
            return;
        }
        if (!settings.IsConfigured)
        {
            ShowNotice(UiText.Get("请先配置 AI 接口地址和模型。"));
            return;
        }
        ShowNotice();
        Navigation.SelectedItem = AiReviewTab;
        AiReview.ShowPreparing(scope);
        _ = AiReview.RunAsync(scope, settings, collect);
    }

    internal void StartAiReview(string repository, string kind, string scope, Func<CancellationToken, Task<string>> collect)
        => StartAiReview($"{repository} · {kind} · {scope}", collect);

    internal static string ResolveAiReviewApiKey(string savedApiKey, string enteredApiKey, bool clearRequested)
    {
        if (clearRequested)
            return "";
        return enteredApiKey.Length > 0 ? enteredApiKey : savedApiKey;
    }

    private sealed record ProtocolOption(string Label, AiReviewProtocol Value);
}
