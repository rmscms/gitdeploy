using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Windows.Threading;
using FluentFTP;
using GitDeployPro.Controls;
using GitDeployPro.Models;
using GitDeployPro.Services;
using GitDeployPro.Services.Localization;
using GitDeployPro.Services.Theme;
using GitDeployPro.Services.Update;
using GitDeployPro.Services.Telegram;
using GitDeployPro.Windows;
using GitDeployPro.Services.Vpn;
using System.Diagnostics;
using System.Windows.Forms; // For FolderBrowserDialog

namespace GitDeployPro.Pages
{
    public partial class SettingsPage : Page
    {
        private readonly ConfigurationService _configService;
        private readonly GitService _gitService;
        private readonly AutoStartService _autoStartService = new();
        private readonly ProjectSetupResetService _setupResetService = new();
        private static readonly string[] DefaultIgnorePatterns = new[]
        {
            "bin/", "obj/", ".vs/", ".idea/", ".vscode/", ".cursor/", "packages/", "dist/", "build/", "node_modules/", ".env", "*.log", "/vendor/", ".gitdeploy.config", ".gitdeploy.history"
        };

        private bool _suppressLanguageComboChange;
        private bool _suppressEditorModeChange;
        private bool _suppressTerminalAppearanceChange;
        private bool _suppressModemDriverChange;
        private readonly List<string> _draftAssignedFtpIds = new();
        private string _draftDefaultFtpId = string.Empty;
        private bool _draftFtpConfirmed = true;
        private string _draftDefaultSshId = string.Empty;
        private List<ConnectionProfile> _remoteFtpProfiles = new();
        private List<ConnectionProfile> _sshTerminalProfiles = new();
        private bool _telegramTokenDirty;
        private bool _vpnStatusHooked;
        private bool _suppressVpnProviderChange;

        public SettingsPage()
        {
            InitializeComponent();
            _configService = new ConfigurationService();
            _gitService = new GitService();
            LocalizationService.Instance.LanguageChanged += (_, _) => RefreshLanguageUiTexts();
            Unloaded += SettingsPage_Unloaded;
            BuildSettingsTabs();
            ShowSettingsSection("general");
            HookDirtyTracking();
            LoadSettings();
        }

        // ---- Dirty tracking / search / shortcuts ----
        private bool _isDirty;

        private void HookDirtyTracking()
        {
            AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler(DirtyTextChanged));
            AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler(DirtyToggleChanged));
            AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler(DirtyToggleChanged));
            AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler(DirtySelectionChanged));
            PreviewKeyDown += SettingsPage_PreviewKeyDown;
        }

        private void DirtyTextChanged(object sender, TextChangedEventArgs e)
        {
            if (e.OriginalSource is System.Windows.Controls.TextBox tb && tb != SettingsSearchBox && tb.IsKeyboardFocused)
            {
                MarkDirty();
            }
        }

        private void DirtyToggleChanged(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is System.Windows.Controls.CheckBox or System.Windows.Controls.RadioButton)
            {
                var fe = (FrameworkElement)e.OriginalSource;
                if (fe.IsMouseOver || fe.IsKeyboardFocusWithin)
                {
                    MarkDirty();
                }
            }
        }

        private void DirtySelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.OriginalSource is System.Windows.Controls.ComboBox cb && (cb.IsMouseOver || cb.IsKeyboardFocusWithin || cb.IsDropDownOpen))
            {
                MarkDirty();
            }
        }

        private void MarkDirty() => SetDirty(true);

        private void SetDirty(bool dirty)
        {
            _isDirty = dirty;
            if (DirtyDot == null || DirtyStatusText == null)
            {
                return;
            }

            DirtyDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dirty ? "Status.Warning" : "Status.Success");
            DirtyStatusText.Text = dirty ? "Unsaved changes" : "All changes saved";
        }

        private void DiscardChanges_Click(object sender, RoutedEventArgs e)
        {
            LoadSettings();
            SetDirty(false);
        }

        private void SettingsPage_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0)
            {
                return;
            }

            if (e.Key == System.Windows.Input.Key.S)
            {
                e.Handled = true;
                SaveSettings_Click(this, new RoutedEventArgs());
            }
            else if (e.Key == System.Windows.Input.Key.F && SettingsSearchBox != null)
            {
                e.Handled = true;
                SettingsSearchBox.Focus();
                SettingsSearchBox.SelectAll();
            }
        }

        private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var text = SettingsSearchBox.Text ?? string.Empty;
            SettingsSearchPlaceholder.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SettingsSearchClearButton.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            ApplySettingsFilter(text);
        }

        private void SettingsSearchClear_Click(object sender, RoutedEventArgs e)
        {
            SettingsSearchBox.Text = string.Empty;
            SettingsSearchBox.Focus();
        }

        // ---- Horizontal tabs: each direct Expander of a section becomes one tab ----
        private sealed class TabState
        {
            public Border Bar = null!;
            public List<Expander> Items = new();
            public List<System.Windows.Controls.Button> Buttons = new();
            public int Selected;
        }

        private readonly Dictionary<StackPanel, TabState> _tabStates = new();

        private static string FirstHeaderTitle(Expander expander)
        {
            string? found = null;
            void Walk(DependencyObject node)
            {
                if (found != null)
                {
                    return;
                }

                if (node is System.Windows.Controls.TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
                {
                    found = tb.Text.Trim();
                    return;
                }

                foreach (var child in LogicalTreeHelper.GetChildren(node))
                {
                    if (child is DependencyObject d)
                    {
                        Walk(d);
                    }
                }
            }

            if (expander.Header is DependencyObject h)
            {
                Walk(h);
            }

            return found ?? expander.Header?.ToString() ?? "…";
        }

        private void BuildSettingsTabs()
        {
            foreach (var panel in AllSettingsPanels())
            {
                var expanders = panel.Children.OfType<Expander>().ToList();
                if (expanders.Count < 2)
                {
                    continue;
                }

                var state = new TabState { Items = expanders };
                var strip = new WrapPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                for (var i = 0; i < expanders.Count; i++)
                {
                    var index = i;
                    var btn = new System.Windows.Controls.Button
                    {
                        Content = FirstHeaderTitle(expanders[i]),
                        Style = (Style)FindResource("Settings.Tab")
                    };
                    btn.Click += (_, _) => SelectSettingsTab(panel, index);
                    state.Buttons.Add(btn);
                    strip.Children.Add(btn);
                }

                state.Bar = new Border
                {
                    Child = strip,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Margin = new Thickness(0, 0, 0, 12)
                };
                state.Bar.SetResourceReference(Border.BorderBrushProperty, "Border.Subtle");
                panel.Children.Insert(0, state.Bar);
                _tabStates[panel] = state;
                SelectSettingsTab(panel, 0);
            }
        }

        private void SelectSettingsTab(StackPanel panel, int index)
        {
            if (!_tabStates.TryGetValue(panel, out var state))
            {
                return;
            }

            state.Selected = Math.Clamp(index, 0, state.Items.Count - 1);
            for (var i = 0; i < state.Items.Count; i++)
            {
                var on = i == state.Selected;
                state.Items[i].Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on)
                {
                    state.Items[i].IsExpanded = true;
                }

                state.Buttons[i].Style = (Style)FindResource(on ? "Settings.Tab.Active" : "Settings.Tab");
            }
        }

        private IEnumerable<StackPanel> AllSettingsPanels()
        {
            foreach (var p in new[] { SettingsPanelGeneral, SettingsPanelServer, SettingsPanelGit, SettingsPanelTerminal, SettingsPanelTelegram, SettingsPanelAiAgent, SettingsPanelVpn, SettingsPanelModem, SettingsPanelAgent, })
            {
                if (p != null)
                {
                    yield return p;
                }
            }
        }

        private static void CollectHeaderText(DependencyObject node, StringBuilder sb)
        {
            if (node is System.Windows.Controls.TextBlock tb)
            {
                sb.Append(tb.Text).Append(' ');
            }

            foreach (var child in LogicalTreeHelper.GetChildren(node))
            {
                if (child is DependencyObject d)
                {
                    CollectHeaderText(d, sb);
                }
            }
        }

        private void ApplySettingsFilter(string query)
        {
            query = (query ?? string.Empty).Trim();
            foreach (var panel in AllSettingsPanels())
            {
                if (_tabStates.TryGetValue(panel, out var tabState))
                {
                    tabState.Bar.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                    if (query.Length == 0)
                    {
                        SelectSettingsTab(panel, tabState.Selected);
                    }
                }

                foreach (var expander in panel.Children.OfType<Expander>())
                {
                    if (query.Length == 0)
                    {
                        if (!_tabStates.ContainsKey(panel))
                        {
                            expander.Visibility = Visibility.Visible;
                        }

                        continue;
                    }

                    var sb = new StringBuilder();
                    if (expander.Header is DependencyObject header)
                    {
                        CollectHeaderText(header, sb);
                    }
                    else if (expander.Header != null)
                    {
                        sb.Append(expander.Header);
                    }

                    var match = sb.ToString().IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    expander.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    if (match)
                    {
                        expander.IsExpanded = true;
                    }
                }
            }
        }

        private void UpdateNavBadges()
        {
            try
            {
                if (NavServerBadge != null)
                {
                    var count = _remoteFtpProfiles?.Count ?? 0;
                    NavServerBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    NavServerBadgeText.Text = count.ToString();
                }

                if (NavTelegramBadge != null && TelegramEnabledCheckBox != null)
                {
                    var on = TelegramEnabledCheckBox.IsChecked == true;
                    NavTelegramBadge.Visibility = Visibility.Visible;
                    NavTelegramBadgeText.Text = on ? "On" : "Off";
                    NavTelegramBadgeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, on ? "Status.Success" : "Text.Muted");
                }
            }
            catch
            {
                // badges are cosmetic
            }
        }

        private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_vpnStatusHooked)
            {
                VpnKeepAliveService.Instance.StatusChanged -= VpnKeepAlive_StatusChanged;
                _vpnStatusHooked = false;
            }
        }

        private void SettingsNav_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button button && button.Tag is string section)
            {
                ShowSettingsSection(section);
            }
        }

        private void ShowSettingsSection(string section)
        {
            section = (section ?? "general").Trim().ToLowerInvariant();

            if (SettingsPanelGeneral != null)
            {
                SettingsPanelGeneral.Visibility = section == "general" ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsPanelServer != null)
            {
                SettingsPanelServer.Visibility = section == "server" ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsPanelGit != null)
            {
                SettingsPanelGit.Visibility = section == "git" ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsPanelTerminal != null)
            {
                SettingsPanelTerminal.Visibility = section == "terminal" ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsPanelTelegram != null)
            {
                SettingsPanelTelegram.Visibility = section == "telegram" ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsPanelAiAgent != null)
            {
                SettingsPanelAiAgent.Visibility = section == "ai-agent" ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsPanelVpn != null)
            {
                SettingsPanelVpn.Visibility = section == "vpn" ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsPanelModem != null)
            {
                SettingsPanelModem.Visibility = section == "modem" ? Visibility.Visible : Visibility.Collapsed;
            }

            if (SettingsPanelAgent != null)
            {
                SettingsPanelAgent.Visibility = section == "agent-api" ? Visibility.Visible : Visibility.Collapsed;
            }

            SetNavActive(NavGeneralButton, section == "general");
            SetNavActive(NavServerButton, section == "server");
            SetNavActive(NavGitButton, section == "git");
            SetNavActive(NavTerminalButton, section == "terminal");
            SetNavActive(NavTelegramButton, section == "telegram");
            SetNavActive(NavAiAgentButton, section == "ai-agent");
            SetNavActive(NavVpnButton, section == "vpn");
            SetNavActive(NavModemButton, section == "modem");
            SetNavActive(NavAgentButton, section == "agent-api");

            if (SettingsSearchBox != null && SettingsSearchBox.Text.Length > 0)
            {
                SettingsSearchBox.Text = string.Empty;
            }

            UpdateNavBadges();

            if (SettingsSectionSubtitle != null)
            {
                SettingsSectionSubtitle.Text = section switch
                {
                    "server" => "FTP/SFTP connection profile and setup recovery.",
                    "git" => "Remote, branches, deploy automation, and ignore patterns.",
                    "terminal" => "Terminal autocomplete commands and scopes.",
                    "telegram" => Loc.T("settings.telegramHint"),
                    "ai-agent" => Loc.T("settings.aiAgentHint"),
                    "vpn" => Loc.T("vpn.subtitle"),
                    _ => "Project path, startup, updates, and danger zone."
                };
            }

            if (section == "git")
            {
                RefreshGitIgnoreFromDisk();
            }

            if (section == "terminal")
            {
                var projectPath = _configService.LoadGlobalConfig().LastProjectPath;
                TerminalSuggestionsPanel?.Reload(projectPath);
            }

            if (section == "telegram")
            {
                var projectPath = _configService.LoadGlobalConfig().LastProjectPath;
                TelegramTerminalCommandsPanel?.Reload(projectPath);
                TelegramGroupRulesPanel?.Reload();
            }
        }

        private void SetNavActive(System.Windows.Controls.Button? button, bool active)
        {
            if (button == null)
            {
                return;
            }

            button.Style = (Style)FindResource(active ? "Settings.NavButton.Active" : "Settings.NavButton");
        }

        private async void LoadSettings()
        {
            try
            {
                // Let the page paint first — theme pack scan / git / panel reloads were freezing open.
                await Dispatcher.Yield(DispatcherPriority.Loaded);

                var globalConfig = _configService.LoadGlobalConfig();
                if (!string.IsNullOrEmpty(globalConfig.LastProjectPath))
                {
                    await ReloadSettingsForPath(globalConfig.LastProjectPath);
                }
                else
                {
                    UpdateDangerZoneUi(null);
                }

                var startupEnabled = _autoStartService.IsEnabled();
                LaunchOnStartupCheckBox.IsChecked = startupEnabled;
                ShowBackupLocalhostWarningCheckBox.IsChecked = globalConfig.ShowBackupSchedulerLocalhostWarning;
                MinimizeToTrayCheckBox.IsChecked = globalConfig.MinimizeToTray;
                if (globalConfig.LaunchOnStartup != startupEnabled)
                {
                    _configService.UpdateGlobalConfig(cfg => cfg.LaunchOnStartup = startupEnabled);
                }

                RefreshUpdateStatus(globalConfig);
                LoadLanguageCombo(globalConfig.UiLanguage);
                LoadWorkspacePreferences();
                RefreshLanguageUiTexts();
                LoadTelegramSettings(globalConfig);
                LoadVpnSettings(globalConfig);
                LoadModemSettings(globalConfig);
                LoadAgentApiSettings(globalConfig);
                if (SshKeyPathTextBox != null)
                {
                    SshKeyPathTextBox.Text = globalConfig.DefaultSshKeyPath ?? string.Empty;
                }

                if (DeployDefaultWorkersTextBox != null)
                {
                    DeployDefaultWorkersTextBox.Text = Math.Clamp(
                        globalConfig.DeployDefaultWorkers > 0 ? globalConfig.DeployDefaultWorkers : 8,
                        1,
                        8).ToString();
                }

                if (ServerBackupPasswordBox != null)
                {
                    ServerBackupPasswordBox.Password = EncryptionService.Decrypt(globalConfig.ServerBackupPassword ?? string.Empty);
                }

                // Heavy / section-scoped work: defer so opening Settings stays responsive.
                await Dispatcher.Yield(DispatcherPriority.Background);
                RefreshStartupAudit();
                UpdateNavBadges();
                SetDirty(false);
                // Theme packs / terminal dictionaries load when those nav sections open.
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Error loading settings: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RefreshLanguageUiTexts()
        {
            // Chrome stays English; Loc.T already resolves non-tip keys from the EN pack.
            if (LanguageSectionTitle != null)
            {
                LanguageSectionTitle.Text = Loc.T("settings.language");
            }

            if (LanguageSectionHint != null)
            {
                LanguageSectionHint.Text = Loc.T("settings.languageHint");
            }

            if (LanguageLabel != null)
            {
                LanguageLabel.Text = Loc.T("settings.language");
            }

            if (LanguageNoteText != null)
            {
                LanguageNoteText.Text = Loc.T("settings.languageNote");
            }

            if (ProjectKindSectionTitle != null)
            {
                ProjectKindSectionTitle.Text = Loc.T("settings.projectKind");
            }

            if (ProjectKindSectionHint != null)
            {
                ProjectKindSectionHint.Text = Loc.T("settings.projectKindHint");
            }

            if (ProjectKindLabel != null)
            {
                ProjectKindLabel.Text = Loc.T("settings.projectKind");
            }

            if (ProjectKindNoteText != null)
            {
                ProjectKindNoteText.Text = Loc.T("settings.projectKindNote");
            }

            ReloadProjectKindComboItems();

            if (EditorPrefTitle != null)
            {
                EditorPrefTitle.Text = Loc.T("settings.editor");
            }

            if (EditorPrefHint != null)
            {
                EditorPrefHint.Text = Loc.T("settings.editorHint");
            }

            if (EditorOpenDockRadio != null)
            {
                EditorOpenDockRadio.Content = Loc.T("settings.editorDock");
            }

            if (EditorOpenFloatRadio != null)
            {
                EditorOpenFloatRadio.Content = Loc.T("settings.editorFloat");
            }

            if (TerminalAppearanceTitle != null)
            {
                TerminalAppearanceTitle.Text = Loc.T("settings.terminalAppearance");
            }

            if (TerminalAppearanceHint != null)
            {
                TerminalAppearanceHint.Text = Loc.T("settings.terminalAppearanceHint");
            }

            if (TerminalFontLabel != null)
            {
                TerminalFontLabel.Text = Loc.T("settings.terminalFont");
            }

            if (TerminalColorLabel != null)
            {
                TerminalColorLabel.Text = Loc.T("settings.terminalColor");
            }

            if (!_suppressLanguageComboChange)
            {
                LoadLanguageCombo(LocalizationService.Instance.Language);
            }
        }

        private void LoadLanguageCombo(string? selectedCode = null)
        {
            if (UiLanguageComboBox == null)
            {
                return;
            }

            _suppressLanguageComboChange = true;
            try
            {
                var options = LocalizationService.Instance.GetLanguageOptions().ToList();
                UiLanguageComboBox.ItemsSource = options;
                UiLanguageComboBox.DisplayMemberPath = string.Empty;
                UiLanguageComboBox.SelectedValuePath = nameof(LocalizationService.LanguageOption.Code);
                var code = string.IsNullOrWhiteSpace(selectedCode)
                    ? LocalizationService.Instance.Language
                    : selectedCode;
                var selected = options.FirstOrDefault(o =>
                    string.Equals(o.Code, code, StringComparison.OrdinalIgnoreCase))
                    ?? options.FirstOrDefault();
                UiLanguageComboBox.SelectedItem = selected;
            }
            finally
            {
                _suppressLanguageComboChange = false;
            }
        }

        private void UiLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressLanguageComboChange)
            {
                return;
            }

            string? code = UiLanguageComboBox?.SelectedValue as string
                           ?? (UiLanguageComboBox?.SelectedItem as LocalizationService.LanguageOption)?.Code;
            if (string.IsNullOrWhiteSpace(code))
            {
                return;
            }

            LocalizationService.Instance.SetLanguage(code, persist: true, raiseUi: true);
            RefreshLanguageUiTexts();
        }

        private void ReloadProjectKindComboItems()
        {
            if (ProjectKindComboBox == null)
            {
                return;
            }

            var selected = ReadProjectKindFromCombo();
            ProjectKindComboBox.Items.Clear();
            foreach (ProjectKind kind in Enum.GetValues(typeof(ProjectKind)))
            {
                ProjectKindComboBox.Items.Add(new ComboBoxItem
                {
                    Tag = kind,
                    Content = ProjectKindLabelText(kind)
                });
            }

            SelectProjectKind(selected);
        }

        private static string ProjectKindLabelText(ProjectKind kind)
        {
            return kind switch
            {
                ProjectKind.WindowsDesktop => Loc.T("settings.projectKind.windowsDesktop"),
                ProjectKind.NoDeploy => Loc.T("settings.projectKind.noDeploy"),
                _ => Loc.T("settings.projectKind.webFtp")
            };
        }

        private void SelectProjectKind(ProjectKind kind)
        {
            if (ProjectKindComboBox == null)
            {
                return;
            }

            if (ProjectKindComboBox.Items.Count == 0)
            {
                ReloadProjectKindComboItems();
            }

            foreach (ComboBoxItem item in ProjectKindComboBox.Items)
            {
                if (item.Tag is ProjectKind tagged && tagged == kind)
                {
                    ProjectKindComboBox.SelectedItem = item;
                    return;
                }
            }

            if (ProjectKindComboBox.Items.Count > 0)
            {
                ProjectKindComboBox.SelectedIndex = 0;
            }
        }

        private ProjectKind ReadProjectKindFromCombo()
        {
            if (ProjectKindComboBox?.SelectedItem is ComboBoxItem item && item.Tag is ProjectKind kind)
            {
                return kind;
            }

            return ProjectKind.WebFtpDeploy;
        }

        private void LoadWorkspacePreferences()
        {
            _suppressEditorModeChange = true;
            _suppressTerminalAppearanceChange = true;
            try
            {
                var floatMode = WorkspacePreferencesStore.OpenEditorInFloat();
                if (EditorOpenFloatRadio != null)
                {
                    EditorOpenFloatRadio.IsChecked = floatMode;
                }

                if (EditorOpenDockRadio != null)
                {
                    EditorOpenDockRadio.IsChecked = !floatMode;
                }

                var (fontSize, foreground) = WorkspacePreferencesStore.LoadAppearance();
                SelectComboByContent(SettingsTerminalFontCombo, fontSize.ToString("0"));
                SelectComboByTag(SettingsTerminalColorCombo, foreground);
            }
            finally
            {
                _suppressEditorModeChange = false;
                _suppressTerminalAppearanceChange = false;
            }
        }

        private static void SelectComboByContent(System.Windows.Controls.ComboBox? combo, string content)
        {
            if (combo == null)
            {
                return;
            }

            foreach (var item in combo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Content?.ToString(), content, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }

            if (combo.Items.Count > 0)
            {
                combo.SelectedIndex = 0;
            }
        }

        private static void SelectComboByTag(System.Windows.Controls.ComboBox? combo, string tag)
        {
            if (combo == null)
            {
                return;
            }

            foreach (var item in combo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }

            if (combo.Items.Count > 0)
            {
                combo.SelectedIndex = 0;
            }
        }

        private void EditorOpenModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_suppressEditorModeChange)
            {
                return;
            }

            var mode = EditorOpenFloatRadio?.IsChecked == true
                ? WorkspacePreferencesStore.EditorModeFloat
                : WorkspacePreferencesStore.EditorModeDock;
            WorkspacePreferencesStore.SaveEditorOpenMode(mode);
        }

        private void SettingsTerminalAppearance_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressTerminalAppearanceChange)
            {
                return;
            }

            double fontSize = WorkspacePreferencesStore.DefaultFontSize;
            if (SettingsTerminalFontCombo?.SelectedItem is ComboBoxItem fontItem
                && double.TryParse(fontItem.Content?.ToString(), out var parsed))
            {
                fontSize = parsed;
            }

            var foreground = WorkspacePreferencesStore.DefaultForeground;
            if (SettingsTerminalColorCombo?.SelectedItem is ComboBoxItem colorItem
                && colorItem.Tag is string tag
                && !string.IsNullOrWhiteSpace(tag))
            {
                foreground = tag;
            }

            WorkspacePreferencesStore.SaveAppearance(fontSize, foreground);
        }

        private void RefreshUpdateStatus(ConfigurationService.GlobalConfig? globalConfig = null)
        {
            globalConfig ??= _configService.LoadGlobalConfig();
            if (UpdateVersionText != null)
            {
                UpdateVersionText.Text = $"Current version: {new AppUpdateService().GetCurrentVersion()}";
            }

            if (UpdateLastCheckText != null)
            {
                UpdateLastCheckText.Text = globalConfig.LastUpdateCheckUtc.HasValue
                    ? $"Last automatic check: {globalConfig.LastUpdateCheckUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}"
                    : "Last automatic check: never";
            }
        }

        private async void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e)
        {
            CheckForUpdatesButton.IsEnabled = false;
            try
            {
                var owner = Window.GetWindow(this);
                await AppUpdateCoordinator.RunManualCheckAsync(owner);
                RefreshUpdateStatus();
            }
            finally
            {
                CheckForUpdatesButton.IsEnabled = true;
            }
        }

        private async Task ReloadSettingsForPath(string path)
        {
            LocalPathTextBox.Text = path;
            var projectConfig = _configService.LoadProjectConfig(path);
            LoadFtpAssignmentDraft(projectConfig);
            LoadSshDefaultDraft(projectConfig);

            AutoInitGitCheckBox.IsChecked = projectConfig.AutoInitGit;
            AutoCommitCheckBox.IsChecked = projectConfig.AutoCommit;
            AutoPushCheckBox.IsChecked = projectConfig.AutoPush;
            SelectProjectKind(projectConfig.ProjectKind);
            
            var gitIgnoreLines = LoadOrCreateGitIgnoreLines(path);
            ExcludePatternsTextBox.Text = string.Join(Environment.NewLine, gitIgnoreLines);
            RefreshIgnorePatternList();
            
            GitService.SetWorkingDirectory(path);
            await LoadGitInfo(projectConfig);
            UpdateDangerZoneUi(path);
            TerminalSuggestionsPanel?.Reload(path);
            TelegramTerminalCommandsPanel?.Reload(path);
            TelegramGroupRulesPanel?.Reload();
        }

        private void UpdateDangerZoneUi(string? path)
        {
            if (DangerProjectPathText == null || RemoveProjectFromAppButton == null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                DangerProjectPathText.Text = "No project selected.";
                RemoveProjectFromAppButton.IsEnabled = false;
                return;
            }

            DangerProjectPathText.Text = path;
            RemoveProjectFromAppButton.IsEnabled = true;
        }

        private void RemoveProjectFromAppButton_Click(object sender, RoutedEventArgs e)
        {
            var path = (LocalPathTextBox?.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(path))
            {
                ModernMessageBox.Show("No project is selected.", "Danger Zone", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var confirm = ModernMessageBox.Show(
                $"Remove this project from GitDeploy Pro?\n\n{path}\n\nFiles on disk will NOT be deleted. You can open the folder again later.",
                "Remove project from app",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (!confirm)
            {
                return;
            }

            try
            {
                var nextPath = _configService.RemoveRecentProject(path);
                if (System.Windows.Application.Current.MainWindow is MainWindow mainWindow)
                {
                    mainWindow.ApplyProjectListChange(nextPath);
                }

                if (!string.IsNullOrWhiteSpace(nextPath) && Directory.Exists(nextPath))
                {
                    _ = ReloadSettingsForPath(nextPath);
                }
                else
                {
                    LocalPathTextBox.Text = string.Empty;
                    UpdateDangerZoneUi(null);
                    ClearFtpAssignmentDraft();
                }

                ModernMessageBox.Show(
                    "Project removed from the app. Disk files were kept.",
                    "Danger Zone",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Could not remove project:\n{ex.Message}", "Danger Zone", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task LoadGitInfo(ProjectConfig config)
        {
            try
            {
                if (_gitService.IsGitRepository())
                {
                    string remoteUrl = await _gitService.GetRemoteUrlAsync();
                    if (string.IsNullOrWhiteSpace(remoteUrl))
                    {
                        remoteUrl = config.GitRemoteUrl?.Trim() ?? string.Empty;
                    }
                    RemoteUrlTextBox.Text = remoteUrl;

                    var branches = await _gitService.GetBranchesAsync();
                    DefaultSourceBranchComboBox.ItemsSource = branches;
                    DefaultTargetBranchComboBox.ItemsSource = branches;

                    if (branches.Contains(config.DefaultSourceBranch))
                        DefaultSourceBranchComboBox.SelectedItem = config.DefaultSourceBranch;
                    else if (branches.Any())
                        DefaultSourceBranchComboBox.SelectedIndex = 0;

                    var selectedSource = DefaultSourceBranchComboBox.SelectedItem as string ?? config.DefaultSourceBranch;
                    var targetCandidate = ResolveDistinctTargetBranch(selectedSource, config.DefaultTargetBranch, branches);
                    if (branches.Contains(targetCandidate))
                    {
                        DefaultTargetBranchComboBox.SelectedItem = targetCandidate;
                    }
                    else
                    {
                        var firstDistinct = branches.FirstOrDefault(b => !string.Equals(b, selectedSource, StringComparison.OrdinalIgnoreCase));
                        DefaultTargetBranchComboBox.SelectedItem = firstDistinct;
                    }

                    var branchStatus = await _gitService.GetBranchStatusAsync();
                    UpdateGitPushStatusBadge(branchStatus);
                }
                else
                {
                    DefaultSourceBranchComboBox.ItemsSource = null;
                    DefaultTargetBranchComboBox.ItemsSource = null;
                    RemoteUrlTextBox.Text = config.GitRemoteUrl?.Trim() ?? string.Empty;
                    UpdateGitPushStatusBadge(new BranchStatusInfo());
                }
            }
            catch { }
        }

        private void LoadSshDefaultDraft(ProjectConfig projectConfig)
        {
            _sshTerminalProfiles = _configService.LoadConnections()
                .Where(ConnectionProfileFilters.IsSshTerminalProfile)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _draftDefaultSshId = string.IsNullOrWhiteSpace(projectConfig.DefaultSshProfileId)
                ? ProjectSshAssignments.GetDefaultId(projectConfig, _sshTerminalProfiles)
                : projectConfig.DefaultSshProfileId.Trim();

            if (DefaultSshProfileComboBox == null)
            {
                return;
            }

            DefaultSshProfileComboBox.ItemsSource = _sshTerminalProfiles;
            DefaultSshProfileComboBox.SelectedItem = _sshTerminalProfiles.FirstOrDefault(p =>
                string.Equals(p.Id, _draftDefaultSshId, StringComparison.OrdinalIgnoreCase));
        }

        private void DefaultSshProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DefaultSshProfileComboBox?.SelectedItem is ConnectionProfile profile)
            {
                _draftDefaultSshId = profile.Id;
            }
        }

        private void LoadFtpAssignmentDraft(ProjectConfig projectConfig)
        {
            _remoteFtpProfiles = _configService.LoadConnections()
                .Where(ConnectionProfileFilters.IsRemoteFileProfile)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _draftAssignedFtpIds.Clear();
            _draftAssignedFtpIds.AddRange(ProjectFtpAssignments.GetAssignedIds(projectConfig));
            _draftAssignedFtpIds.RemoveAll(id => !_remoteFtpProfiles.Any(p =>
                string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)));
            _draftDefaultFtpId = ProjectFtpAssignments.GetDefaultId(projectConfig);
            if (!_draftAssignedFtpIds.Any(id => string.Equals(id, _draftDefaultFtpId, StringComparison.OrdinalIgnoreCase)))
            {
                _draftDefaultFtpId = _draftAssignedFtpIds.FirstOrDefault() ?? string.Empty;
            }

            _draftFtpConfirmed = _draftAssignedFtpIds.Count <= 1 || projectConfig.FtpSyncTargetConfirmed;
            RefreshAssignedFtpUi();
        }

        private string ResolveServerBackupPassword()
        {
            var fromBox = ServerBackupPasswordBox?.Password?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(fromBox))
            {
                return fromBox;
            }

            return EncryptionService.Decrypt(_configService.LoadGlobalConfig().ServerBackupPassword ?? string.Empty);
        }

        private void ExportServerConfigButton_Click(object sender, RoutedEventArgs e)
        {
            var password = ResolveServerBackupPassword();
            if (string.IsNullOrWhiteSpace(password))
            {
                ModernMessageBox.Show(
                    "Set a server backup password above, click Save, then export again.",
                    "Server backup",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export server config",
                Filter = "GitDeployPro backup (*.gdpbackup)|*.gdpbackup|JSON (*.json)|*.json",
                FileName = $"GitDeployPro-server-{DateTime.Now:yyyyMMdd-HHmm}.gdpbackup"
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                var projectPath = LocalPathTextBox?.Text?.Trim();
                new ServerConfigBackupService().ExportToFile(dialog.FileName, password, projectPath);
                ModernMessageBox.Show("Server config exported.", "Server backup", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ImportServerConfigButton_Click(object sender, RoutedEventArgs e)
        {
            var password = ResolveServerBackupPassword();
            if (string.IsNullOrWhiteSpace(password))
            {
                ModernMessageBox.Show(
                    "Set the backup password above (same as export), click Save, then import again.",
                    "Server backup",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Import server config",
                Filter = "GitDeployPro backup (*.gdpbackup)|*.gdpbackup|JSON (*.json)|*.json"
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            var merge = ModernMessageBox.ShowWithResult(
                "Merge imported connection profiles with existing ones?\n\nYes = merge by id\nNo = replace all connections",
                "Import server config",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);
            if (merge == MessageBoxResult.Cancel)
            {
                return;
            }

            try
            {
                var service = new ServerConfigBackupService();
                var payload = service.ImportFromFile(dialog.FileName, password);
                var projectPath = LocalPathTextBox?.Text?.Trim();
                service.ApplyImport(payload, mergeConnections: merge == MessageBoxResult.Yes, projectPath);
                if (!string.IsNullOrWhiteSpace(projectPath))
                {
                    _ = ReloadSettingsForPath(projectPath);
                }

                ModernMessageBox.Show("Server config imported.", "Server backup", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(ex.Message, "Import failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ClearFtpAssignmentDraft()
        {
            _draftAssignedFtpIds.Clear();
            _draftDefaultFtpId = string.Empty;
            _draftFtpConfirmed = true;
            _draftDefaultSshId = string.Empty;
            _sshTerminalProfiles.Clear();
            if (DefaultSshProfileComboBox != null)
            {
                DefaultSshProfileComboBox.ItemsSource = null;
            }
            _remoteFtpProfiles = _configService.LoadConnections()
                .Where(ConnectionProfileFilters.IsRemoteFileProfile)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            RefreshAssignedFtpUi();
            ClearPreview();
        }

        private ProjectConfig BuildFtpDraftConfig()
        {
            return new ProjectConfig
            {
                ConnectionProfileId = _draftDefaultFtpId,
                ConnectionProfileIds = _draftAssignedFtpIds.ToList(),
                FtpSyncTargetConfirmed = _draftFtpConfirmed
            };
        }

        private void RefreshAssignedFtpUi(string? selectId = null)
        {
            var items = _draftAssignedFtpIds
                .Select(id => _remoteFtpProfiles.FirstOrDefault(p =>
                    string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)))
                .Where(p => p != null)
                .Select(p => new AssignedFtpItem(p!, string.Equals(p!.Id, _draftDefaultFtpId, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (AssignedFtpProfilesList != null)
            {
                AssignedFtpProfilesList.ItemsSource = items;
                var keepId = selectId ?? _draftDefaultFtpId;
                var selected = items.FirstOrDefault(i =>
                    string.Equals(i.Profile.Id, keepId, StringComparison.OrdinalIgnoreCase));
                AssignedFtpProfilesList.SelectedItem = selected ?? items.FirstOrDefault();
            }

            if (AssignedFtpEmptyText != null)
            {
                AssignedFtpEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (AddFtpProfileComboBox != null)
            {
                var available = _remoteFtpProfiles
                    .Where(p => !_draftAssignedFtpIds.Any(id =>
                        string.Equals(id, p.Id, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                AddFtpProfileComboBox.ItemsSource = available;
                AddFtpProfileComboBox.SelectedItem = available.FirstOrDefault();
                if (AddFtpProfileButton != null)
                {
                    AddFtpProfileButton.IsEnabled = available.Count > 0;
                }
            }

            var preview = (AssignedFtpProfilesList?.SelectedItem as AssignedFtpItem)?.Profile
                          ?? items.FirstOrDefault()?.Profile;
            if (preview != null)
            {
                UpdatePreview(preview);
            }
            else
            {
                ClearPreview();
            }
        }

        private void AssignedFtpProfilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AssignedFtpProfilesList.SelectedItem is AssignedFtpItem item)
            {
                UpdatePreview(item.Profile);
            }
        }

        private void AddFtpProfileButton_Click(object sender, RoutedEventArgs e)
        {
            if (AddFtpProfileComboBox.SelectedItem is not ConnectionProfile profile)
            {
                return;
            }

            var draft = BuildFtpDraftConfig();
            ProjectFtpAssignments.Add(draft, profile.Id);
            _draftAssignedFtpIds.Clear();
            _draftAssignedFtpIds.AddRange(ProjectFtpAssignments.GetAssignedIds(draft));
            _draftDefaultFtpId = ProjectFtpAssignments.GetDefaultId(draft);
            _draftFtpConfirmed = draft.FtpSyncTargetConfirmed;
            RefreshAssignedFtpUi(profile.Id);
        }

        private void SetDefaultFtpButton_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not System.Windows.Controls.Button { DataContext: AssignedFtpItem item })
            {
                return;
            }

            var draft = BuildFtpDraftConfig();
            ProjectFtpAssignments.SetDefault(draft, item.Profile.Id, confirmed: true);
            _draftAssignedFtpIds.Clear();
            _draftAssignedFtpIds.AddRange(ProjectFtpAssignments.GetAssignedIds(draft));
            _draftDefaultFtpId = ProjectFtpAssignments.GetDefaultId(draft);
            _draftFtpConfirmed = draft.FtpSyncTargetConfirmed;
            RefreshAssignedFtpUi(item.Profile.Id);
        }

        private void RemoveAssignedFtpButton_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is not System.Windows.Controls.Button { DataContext: AssignedFtpItem item })
            {
                return;
            }

            var draft = BuildFtpDraftConfig();
            ProjectFtpAssignments.Remove(draft, item.Profile.Id);
            _draftAssignedFtpIds.Clear();
            _draftAssignedFtpIds.AddRange(ProjectFtpAssignments.GetAssignedIds(draft));
            _draftDefaultFtpId = ProjectFtpAssignments.GetDefaultId(draft);
            _draftFtpConfirmed = draft.FtpSyncTargetConfirmed;
            RefreshAssignedFtpUi();
        }

        private void ClearPreview()
        {
            PreviewHostText.Text = "-";
            PreviewProtocolText.Text = "-";
            PreviewUserText.Text = "-";
            PreviewPathText.Text = "-";
        }

        private void UpdatePreview(ConnectionProfile p)
        {
            PreviewHostText.Text = $"{p.Host}:{p.Port}";
            PreviewProtocolText.Text = p.UseSSH ? "SFTP (SSH)" : "FTP";
            PreviewUserText.Text = p.Username;
            PreviewPathText.Text = p.RemotePath;
        }

        private void ManageConnectionsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var manager = new ConnectionManagerWindow(_draftDefaultFtpId);
                WindowOwnerService.ShowDialogOwned(manager, this);

                var previousSelectedId = (AssignedFtpProfilesList.SelectedItem as AssignedFtpItem)?.Profile.Id;
                _remoteFtpProfiles = _configService.LoadConnections()
                    .Where(ConnectionProfileFilters.IsRemoteFileProfile)
                    .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                _draftAssignedFtpIds.RemoveAll(id => !_remoteFtpProfiles.Any(p =>
                    string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)));
                if (!_draftAssignedFtpIds.Any(id => string.Equals(id, _draftDefaultFtpId, StringComparison.OrdinalIgnoreCase)))
                {
                    _draftDefaultFtpId = _draftAssignedFtpIds.FirstOrDefault() ?? string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(manager.SelectedProfile?.Id)
                    && ConnectionProfileFilters.IsRemoteFileProfile(manager.SelectedProfile)
                    && !_draftAssignedFtpIds.Any(id =>
                        string.Equals(id, manager.SelectedProfile.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    var draft = BuildFtpDraftConfig();
                    ProjectFtpAssignments.Add(draft, manager.SelectedProfile.Id);
                    _draftAssignedFtpIds.Clear();
                    _draftAssignedFtpIds.AddRange(ProjectFtpAssignments.GetAssignedIds(draft));
                    _draftDefaultFtpId = ProjectFtpAssignments.GetDefaultId(draft);
                    _draftFtpConfirmed = draft.FtpSyncTargetConfirmed;
                    previousSelectedId = manager.SelectedProfile.Id;
                }

                RefreshAssignedFtpUi(previousSelectedId);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Failed to open Connection Manager:\n{ex.ToString()}", "Critical Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void BrowseLocalButton_Click(object sender, RoutedEventArgs e)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
            {
                dialog.Description = "Select Local Project Folder (Git Repository)";
                dialog.ShowNewFolderButton = true;
                
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    await ReloadSettingsForPath(dialog.SelectedPath);
                }
            }
        }

        private void RefreshBranchesButton_Click(object sender, RoutedEventArgs e)
        {
            _ = LoadGitInfo(new ProjectConfig { 
                DefaultSourceBranch = DefaultSourceBranchComboBox.SelectedItem as string ?? "",
                DefaultTargetBranch = DefaultTargetBranchComboBox.SelectedItem as string ?? ""
            });
        }

        private void BrowseSshKeyButton_Click(object sender, RoutedEventArgs e)
        {
            var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select SSH private key",
                CheckFileExists = true,
                Filter = "SSH private key|id_*;*.pem;*.key|All files|*.*"
            };
            if (Directory.Exists(sshDir))
            {
                dialog.InitialDirectory = sshDir;
            }

            if (dialog.ShowDialog() == true)
            {
                SshKeyPathTextBox.Text = dialog.FileName;
                new SshAgentService().RememberKeyPath(dialog.FileName);
            }
        }

        private async void TestSshKeyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var remoteUrl = RemoteUrlTextBox?.Text?.Trim() ?? string.Empty;
                var keyPath = SshKeyPathTextBox?.Text?.Trim() ?? string.Empty;
                var ssh = new SshAgentService();
                if (!string.IsNullOrWhiteSpace(keyPath))
                {
                    ssh.RememberKeyPath(keyPath);
                }

                var host = SshAgentService.ResolveSshHost(remoteUrl);
                var result = await ssh.TestHostAsync(host, keyPath);
                if (result.IsReady)
                {
                    ModernMessageBox.Show(result.Message, "SSH test", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var detail = string.IsNullOrWhiteSpace(result.Details) ? result.Message : $"{result.Message}\n\n{result.Details}";
                ModernMessageBox.Show(detail, "SSH test", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(ex.Message, "SSH test", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void OpenSshKeyHelperButton_Click(object sender, RoutedEventArgs e)
        {
            var remoteUrl = RemoteUrlTextBox?.Text?.Trim() ?? string.Empty;
            if (SshKeySetupWindow.ShowForRemote(this, remoteUrl))
            {
                var config = _configService.LoadGlobalConfig();
                SshKeyPathTextBox.Text = config.DefaultSshKeyPath ?? string.Empty;
            }
        }

        private async Task InitializeGitWithSshHelpAsync(List<string> branches, string remoteUrl)
        {
            if (SshAgentService.LooksLikeSshRemote(remoteUrl))
            {
                var status = await _gitService.PrepareSshForRemoteAsync(remoteUrl);
                if (!status.IsReady && !SshKeySetupWindow.ShowForRemote(this, remoteUrl))
                {
                    throw new InvalidOperationException(status.Message);
                }
            }

            try
            {
                await _gitService.InitRepoAsync(branches, remoteUrl);
            }
            catch (Exception ex) when (IsSshSetupException(ex))
            {
                if (!SshKeySetupWindow.ShowForRemote(this, remoteUrl))
                {
                    throw;
                }

                await _gitService.PushAsync();
            }
        }

        private async Task PushWithSshHelpAsync(string remoteUrl)
        {
            try
            {
                await _gitService.PushAsync();
            }
            catch (Exception ex) when (IsSshSetupException(ex))
            {
                if (!SshKeySetupWindow.ShowForRemote(this, remoteUrl))
                {
                    throw;
                }

                await _gitService.PushAsync();
            }
        }

        private static bool IsSshSetupException(Exception ex)
        {
            if (ex is GitSshSetupRequiredException)
            {
                return true;
            }

            if (ex is GitCommandException gitEx)
            {
                return SshAgentService.LooksLikeSshAuthFailure(gitEx.GetDetailedMessage());
            }

            return false;
        }

        private async void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string projectPath = LocalPathTextBox.Text;
                if (string.IsNullOrWhiteSpace(projectPath))
                {
                    ModernMessageBox.Show("Please select a valid Local Project Path.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (!Directory.Exists(projectPath))
                {
                     ModernMessageBox.Show("Local Project Path does not exist.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                     return;
                }

                var selectedProfile = _remoteFtpProfiles.FirstOrDefault(p =>
                    string.Equals(p.Id, _draftDefaultFtpId, StringComparison.OrdinalIgnoreCase));
                var ignoreEntries = GetIgnoreEntriesFromTextBox();
                string sourceBranch = DefaultSourceBranchComboBox.SelectedItem as string ?? "master";
                var availableBranches = DefaultSourceBranchComboBox.Items.OfType<string>().ToList();
                if (availableBranches.Count == 0)
                {
                    availableBranches = DefaultTargetBranchComboBox.Items.OfType<string>().ToList();
                }

                string requestedTarget = DefaultTargetBranchComboBox.SelectedItem as string ?? "";
                string targetBranch = ResolveDistinctTargetBranch(sourceBranch, requestedTarget, availableBranches);

                var projectConfig = _configService.LoadProjectConfig(projectPath);
                projectConfig.LocalProjectPath = projectPath;
                projectConfig.ConnectionProfileId = selectedProfile?.Id ?? "";
                projectConfig.ConnectionProfileIds = _draftAssignedFtpIds.ToList();
                projectConfig.FtpSyncTargetConfirmed = _draftAssignedFtpIds.Count <= 1 || _draftFtpConfirmed;
                projectConfig.DefaultSshProfileId = _draftDefaultSshId ?? string.Empty;
                projectConfig.FtpHost = selectedProfile?.Host ?? "";
                projectConfig.FtpPort = selectedProfile?.Port ?? 21;
                projectConfig.FtpUsername = selectedProfile?.Username ?? "";
                projectConfig.FtpPassword = selectedProfile?.Password ?? "";
                projectConfig.UseSSH = selectedProfile?.UseSSH ?? false;
                projectConfig.RemotePath = selectedProfile?.RemotePath ?? "/";
                projectConfig.DefaultSourceBranch = sourceBranch;
                projectConfig.DefaultTargetBranch = targetBranch;
                projectConfig.GitRemoteUrl = RemoteUrlTextBox.Text?.Trim() ?? string.Empty;
                projectConfig.AutoInitGit = AutoInitGitCheckBox.IsChecked ?? true;
                projectConfig.AutoCommit = AutoCommitCheckBox.IsChecked ?? true;
                projectConfig.AutoPush = AutoPushCheckBox.IsChecked ?? false;
                projectConfig.DeployMode = selectedProfile != null ? DeployMode.FtpDeploy : DeployMode.GitHubOnly;
                projectConfig.ProjectKind = ReadProjectKindFromCombo();
                projectConfig.ExcludePatterns = ignoreEntries.ToArray();

                _configService.SaveProjectConfig(projectConfig);
                ReplaceGitIgnoreFile(projectPath, ignoreEntries);
                RefreshIgnorePatternList();

                if (!string.Equals(requestedTarget, targetBranch, StringComparison.OrdinalIgnoreCase))
                {
                    DefaultTargetBranchComboBox.SelectedItem = targetBranch;
                    ModernMessageBox.Show(
                        $"Target branch was auto-adjusted to '{targetBranch}' because source and target cannot be the same.",
                        "Branch Auto-Fix",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }

                bool launchOnStartup = LaunchOnStartupCheckBox.IsChecked == true;
                bool showBackupLocalhostWarning = ShowBackupLocalhostWarningCheckBox.IsChecked != false;
                bool minimizeToTray = MinimizeToTrayCheckBox.IsChecked != false;
                var deployWorkers = 8;
                if (DeployDefaultWorkersTextBox != null
                    && int.TryParse((DeployDefaultWorkersTextBox.Text ?? string.Empty).Trim(), out var parsedWorkers))
                {
                    deployWorkers = parsedWorkers;
                }

                deployWorkers = Math.Clamp(deployWorkers, 1, 8);

                _configService.UpdateGlobalConfig(cfg =>
                {
                    cfg.LastProjectPath = projectPath;
                    cfg.LaunchOnStartup = launchOnStartup;
                    cfg.ShowBackupSchedulerLocalhostWarning = showBackupLocalhostWarning;
                    cfg.MinimizeToTray = minimizeToTray;
                    cfg.DefaultSshKeyPath = SshKeyPathTextBox?.Text?.Trim() ?? string.Empty;
                    cfg.DeployDefaultWorkers = deployWorkers;
                    if (ServerBackupPasswordBox != null)
                    {
                        var backupPassword = ServerBackupPasswordBox.Password ?? string.Empty;
                        cfg.ServerBackupPassword = string.IsNullOrWhiteSpace(backupPassword)
                            ? string.Empty
                            : EncryptionService.Encrypt(backupPassword);
                    }

                    PersistTelegramFields(cfg);
                    PersistCursorFields(cfg);
                    PersistClaudeFields(cfg);
                    PersistGoogleFields(cfg);
                });

                if (DeployDefaultWorkersTextBox != null)
                {
                    DeployDefaultWorkersTextBox.Text = deployWorkers.ToString();
                }

                _autoStartService.SetAutoStart(launchOnStartup);
                RefreshStartupAudit();
                GitDeployPro.Services.Telegram.TelegramPoller.Instance.Restart();
                
                GitService.SetWorkingDirectory(projectPath);

                if (!_gitService.IsGitRepository())
                {
                    var initWindow = new InitGitWindow(RemoteUrlTextBox.Text);
                    WindowOwnerService.ShowDialogOwned(initWindow, this);

                    if (initWindow.Confirmed)
                    {
                        try
                        {
                            await InitializeGitWithSshHelpAsync(initWindow.SelectedBranches, initWindow.RemoteUrl);
                            ModernMessageBox.Show("Git repository initialized successfully!", "Git Init", MessageBoxButton.OK, MessageBoxImage.Information);
                            await LoadGitInfo(projectConfig);
                        }
                        catch (Exception ex)
                        {
                            ModernMessageBox.Show($"Failed to initialize Git: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                        }
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(RemoteUrlTextBox.Text))
                    {
                        string currentRemote = await _gitService.GetRemoteUrlAsync();
                        string newRemote = RemoteUrlTextBox.Text.Trim();

                        if (currentRemote != newRemote)
                        {
                            await _gitService.SetRemoteAsync(newRemote);
                            
                            var result = ModernMessageBox.Show(
                                "Remote URL updated! Do you want to push current branch to new remote?", 
                                "Remote Updated", 
                                MessageBoxButton.YesNo, 
                                MessageBoxImage.Question);

                            if (result)
                            {
                                try 
                                {
                                    await PushWithSshHelpAsync(newRemote);
                                    ModernMessageBox.Show("Successfully pushed to new remote!", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
                                }
                                catch (Exception pushEx)
                                {
                                    ModernMessageBox.Show($"Push failed: {pushEx.Message}\nMake sure you have permissions and internet connection.", "Push Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                                }
                            }
                        }
                    }
                }

                SetDirty(false);
                UpdateNavBadges();
                ModernMessageBox.Show("Settings saved successfully!", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Error saving settings: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private string[] LoadOrCreateGitIgnoreLines(string projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath)) return DefaultIgnorePatterns;

            try
            {
                string gitignorePath = Path.Combine(projectPath, ".gitignore");
                if (!File.Exists(gitignorePath))
                {
                    File.WriteAllLines(gitignorePath, DefaultIgnorePatterns);
                    return DefaultIgnorePatterns;
                }

                var lines = File.ReadAllLines(gitignorePath)
                                .Select(l => l.Trim())
                                .Where(l => !string.IsNullOrWhiteSpace(l))
                                .ToList();

                return lines.ToArray();
            }
            catch
            {
                return DefaultIgnorePatterns;
            }
        }

        private List<string> GetIgnoreEntriesFromTextBox()
        {
            return (ExcludePatternsTextBox?.Text ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .ToList();
        }

        private void RefreshGitIgnoreFromDisk()
        {
            var path = LocalPathTextBox?.Text?.Trim();
            if (string.IsNullOrWhiteSpace(path) || ExcludePatternsTextBox == null)
            {
                RefreshIgnorePatternList();
                return;
            }

            ExcludePatternsTextBox.Text = string.Join(Environment.NewLine, LoadOrCreateGitIgnoreLines(path));
            RefreshIgnorePatternList();
        }

        private void RefreshIgnorePatternList()
        {
            if (IgnorePatternItemsControl == null)
            {
                return;
            }

            var lines = GetIgnoreEntriesFromTextBox();
            IgnorePatternItemsControl.ItemsSource = lines;
            if (IgnorePatternEmptyText != null)
            {
                IgnorePatternEmptyText.Visibility = lines.Count == 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        private void ExcludePatternsTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            RefreshIgnorePatternList();
        }

        private void RemoveIgnorePattern_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Button button)
            {
                return;
            }

            var target = (button.Tag as string)?.Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                return;
            }

            var remaining = GetIgnoreEntriesFromTextBox()
                .Where(line => !string.Equals(line, target, StringComparison.OrdinalIgnoreCase))
                .ToList();
            ExcludePatternsTextBox.Text = string.Join(Environment.NewLine, remaining);
            RefreshIgnorePatternList();

            var projectPath = LocalPathTextBox?.Text?.Trim();
            if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            {
                return;
            }

            try
            {
                ReplaceGitIgnoreFile(projectPath, remaining);
                var config = _configService.LoadProjectConfig(projectPath);
                config.ExcludePatterns = remaining.ToArray();
                _configService.SaveProjectConfig(config);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Failed to update .gitignore:\n{ex.Message}", "Git ignore", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void WriteGitIgnoreFile(string projectPath, IEnumerable<string> entries)
        {
            if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath)) return;

            try
            {
                string gitignorePath = Path.Combine(projectPath, ".gitignore");
                var output = File.Exists(gitignorePath)
                    ? File.ReadAllLines(gitignorePath).ToList()
                    : new List<string>();
                var seen = new HashSet<string>(
                    output.Select(l => l.Trim()).Where(l => !string.IsNullOrWhiteSpace(l)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var entry in entries)
                {
                    if (string.IsNullOrWhiteSpace(entry)) continue;
                    var trimmed = entry.Trim();
                    if (seen.Add(trimmed))
                    {
                        output.Add(trimmed);
                    }
                }

                File.WriteAllLines(gitignorePath, output);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to update .gitignore: {ex.Message}");
            }
        }

        private void ReplaceGitIgnoreFile(string projectPath, IEnumerable<string> entries)
        {
            if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            {
                return;
            }

            string gitignorePath = Path.Combine(projectPath, ".gitignore");
            var output = (entries ?? Enumerable.Empty<string>())
                .Select(line => line?.Trim() ?? string.Empty)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .ToList();
            File.WriteAllLines(gitignorePath, output);
        }

        private async Task ApplyGitIgnoreRemovals(string projectPath, IEnumerable<string> entries)
        {
            if (!_gitService.IsGitRepository()) return;

            foreach (var entry in entries)
            {
                var trimmed = entry?.Trim();
                if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("#")) continue;

                bool looksLikeFolder = trimmed.EndsWith("/") || trimmed.EndsWith("\\");
                if (!looksLikeFolder)
                {
                    var pathGuess = trimmed.Replace("/", "\\");
                    var fullPath = Path.Combine(projectPath, pathGuess);
                    looksLikeFolder = Directory.Exists(fullPath);
                }

                if (!looksLikeFolder) continue;

                var normalized = trimmed.TrimEnd('/', '\\');
                if (string.IsNullOrWhiteSpace(normalized)) continue;

                await _gitService.RemovePathFromIndexAsync(normalized);
            }
        }

        private async void AddGitIgnore_Click(object sender, RoutedEventArgs e)
        {
             string projectPath = LocalPathTextBox.Text;
             if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
             {
                 ModernMessageBox.Show("Please select a valid Local Project Path first.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                 return;
             }

             var existing = LoadOrCreateGitIgnoreLines(projectPath);
             var entries = new List<string>();
             if (!existing.Any(e => string.Equals(e, ".gitdeploy.config", StringComparison.OrdinalIgnoreCase)))
             {
                 entries.Add(".gitdeploy.config");
             }

             if (!existing.Any(e => string.Equals(e, ".gitdeploy.history", StringComparison.OrdinalIgnoreCase)))
             {
                 entries.Add(".gitdeploy.history");
             }

             if (entries.Count == 0)
             {
                 ModernMessageBox.Show("Config files are already in .gitignore.", "Git ignore", MessageBoxButton.OK, MessageBoxImage.Information);
                 return;
             }

             WriteGitIgnoreFile(projectPath, entries);
             ExcludePatternsTextBox.Text = string.Join(Environment.NewLine, LoadOrCreateGitIgnoreLines(projectPath));
             RefreshIgnorePatternList();
             await ApplyGitIgnoreRemovals(projectPath, entries);
             ModernMessageBox.Show(".gitignore updated with app entries!", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void RefreshStartupAuditButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshStartupAudit();
        }

        private void UseCurrentStartupButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _autoStartService.SetAutoStart(true);

                var entries = _autoStartService.GetGitDeployStartupEntries();
                var extraValueNames = entries
                    .Where(x => !string.Equals(x.ValueName, _autoStartService.PrimaryValueName, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.ValueName)
                    .ToList();
                var removedDuplicates = _autoStartService.RemoveStartupEntries(extraValueNames);

                LaunchOnStartupCheckBox.IsChecked = true;
                _configService.UpdateGlobalConfig(cfg => cfg.LaunchOnStartup = true);
                RefreshStartupAudit();

                var duplicateHint = removedDuplicates > 0
                    ? $" Removed {removedDuplicates} duplicate startup entr{(removedDuplicates == 1 ? "y" : "ies")}."
                    : string.Empty;
                ModernMessageBox.Show(
                    $"Startup now points to this running version.{duplicateHint}",
                    "Startup Updated",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Failed to update startup entry: {ex.Message}", "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RemoveStartupEntriesButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var entries = _autoStartService.GetGitDeployStartupEntries();
                if (entries.Count == 0)
                {
                    RefreshStartupAudit();
                    ModernMessageBox.Show("No GitDeploy startup entries were found.", "Startup", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var confirm = ModernMessageBox.ShowWithResult(
                    $"Remove all detected GitDeploy startup entries? ({entries.Count})",
                    "Confirm Startup Cleanup",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    "Remove",
                    "Cancel");
                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }

                var removed = _autoStartService.RemoveStartupEntries(entries.Select(x => x.ValueName));
                LaunchOnStartupCheckBox.IsChecked = false;
                _configService.UpdateGlobalConfig(cfg => cfg.LaunchOnStartup = false);
                RefreshStartupAudit();

                ModernMessageBox.Show(
                    $"Removed {removed} startup entr{(removed == 1 ? "y" : "ies")}.",
                    "Startup Cleaned",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Failed to remove startup entries: {ex.Message}", "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RefreshStartupAudit()
        {
            try
            {
                var currentExe = _autoStartService.GetCurrentExecutablePath();
                var primaryEntry = _autoStartService.GetPrimaryStartupEntry();
                var entries = _autoStartService.GetGitDeployStartupEntries();

                var hasAny = entries.Count > 0;
                var hasCurrent = entries.Any(x => ArePathsEqual(x.ExecutablePath, currentExe));
                var hasDuplicates = entries.Count > 1;

                var summary = !hasAny
                    ? "No GitDeploy startup entry found."
                    : hasCurrent && hasDuplicates
                        ? "Startup has multiple GitDeploy entries. Current version is detected, but cleanup is recommended."
                        : hasCurrent
                            ? "Startup is correctly pointing to this current version."
                            : "Startup points to another executable (likely an older portable release).";

                LaunchOnStartupCheckBox.IsChecked = hasAny;
                StartupAuditSummaryText.Text = summary;
                StartupCurrentExeText.Text = $"Current exe: {FormatPathWithVersion(currentExe)}";
                StartupPrimaryEntryText.Text = primaryEntry == null
                    ? $"Primary startup value ({_autoStartService.PrimaryValueName}): not found"
                    : $"Primary startup value ({primaryEntry.ValueName}): {FormatPathWithVersion(primaryEntry.ExecutablePath)}";

                StartupEntriesTextBox.Text = entries.Count == 0
                    ? "(none)"
                    : string.Join(Environment.NewLine, entries.Select(FormatStartupEntryLine));

                UseCurrentStartupButton.IsEnabled = !string.IsNullOrWhiteSpace(currentExe);
                RemoveStartupEntriesButton.IsEnabled = hasAny;
            }
            catch (Exception ex)
            {
                StartupAuditSummaryText.Text = $"Startup audit failed: {ex.Message}";
                StartupCurrentExeText.Text = "Current exe: -";
                StartupPrimaryEntryText.Text = "Primary startup value: -";
                StartupEntriesTextBox.Text = "(error)";
            }
        }

        private static bool ArePathsEqual(string? left, string? right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return false;
            }

            try
            {
                var a = Path.GetFullPath(left).TrimEnd('\\', '/');
                var b = Path.GetFullPath(right).TrimEnd('\\', '/');
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        private static string FormatPathValue(string? path)
        {
            return string.IsNullOrWhiteSpace(path) ? "-" : path.Trim();
        }

        private static string FormatPathWithVersion(string? executablePath)
        {
            var path = FormatPathValue(executablePath);
            var version = ResolveExecutableVersion(executablePath);
            return $"{path} (v{version})";
        }

        private static string FormatStartupEntryLine(AutoStartService.StartupEntryInfo entry)
        {
            if (entry == null)
            {
                return "-";
            }

            return $"{entry.ValueName} => {FormatPathWithVersion(entry.ExecutablePath)}";
        }

        private static string ResolveExecutableVersion(string? executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            {
                return "unknown";
            }

            try
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(executablePath);
                var version = !string.IsNullOrWhiteSpace(info.ProductVersion)
                    ? info.ProductVersion
                    : info.FileVersion;
                if (string.IsNullOrWhiteSpace(version))
                {
                    return "unknown";
                }

                var plusIndex = version.IndexOf('+');
                return plusIndex > 0 ? version[..plusIndex] : version;
            }
            catch
            {
                return "unknown";
            }
        }

        private void UpdateGitPushStatusBadge(BranchStatusInfo status)
        {
            if (GitPushStatusBadge == null || GitPushStatusText == null) return;

            if (status.HasRemote && status.AheadCount > 0)
            {
                GitPushStatusBadge.Visibility = Visibility.Visible;
                GitPushStatusText.Text = $"Push pending: {status.AheadCount} commit(s)";
            }
            else
            {
                GitPushStatusBadge.Visibility = Visibility.Collapsed;
            }
        }

        private static string ResolveDistinctTargetBranch(string sourceBranch, string requestedTarget, List<string> availableBranches)
        {
            string source = (sourceBranch ?? string.Empty).Trim();
            string target = (requestedTarget ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(target) && !string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            {
                return target;
            }

            foreach (var preferred in new[] { "production", "master", "main", "release" })
            {
                if (!string.Equals(source, preferred, StringComparison.OrdinalIgnoreCase) &&
                    availableBranches.Any(branch => string.Equals(branch, preferred, StringComparison.OrdinalIgnoreCase)))
                {
                    return preferred;
                }
            }

            var firstDistinct = availableBranches.FirstOrDefault(branch => !string.Equals(branch, source, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(firstDistinct))
            {
                return firstDistinct;
            }

            return string.IsNullOrWhiteSpace(source) ? "production" : $"{source}-deploy";
        }

        private async void ReSetupButton_Click(object sender, RoutedEventArgs e)
        {
            string path = LocalPathTextBox.Text;
            if (string.IsNullOrWhiteSpace(path)) return;

            await RunSetupWizardAsync(path);
        }

        private async void ResetAndRunSetupButton_Click(object sender, RoutedEventArgs e)
        {
            string path = LocalPathTextBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                ModernMessageBox.Show("Please select a valid project folder first.", "Reset Setup", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool removeGit = ResetGitInSettingsCheckBox.IsChecked == true;
            bool removeConfig = ResetConfigInSettingsCheckBox.IsChecked == true;
            if (!removeGit && !removeConfig)
            {
                ModernMessageBox.Show("Select at least one reset option before running cleanup.", "Reset Setup", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ProjectSetupResetPreview preview;
            try
            {
                preview = _setupResetService.BuildPreview(path, removeGit, removeConfig);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Unable to prepare reset preview: {ex.Message}", "Reset Setup", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string targetsText = string.Join(Environment.NewLine, preview.Targets.Select(t => $"- {t}"));
            bool firstConfirm = ModernMessageBox.Show(
                $"Project folder:{Environment.NewLine}{preview.ProjectPath}{Environment.NewLine}{Environment.NewLine}Items to remove:{Environment.NewLine}{targetsText}{Environment.NewLine}{Environment.NewLine}Continue?",
                "Reinitialize Setup",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                "Continue",
                "Cancel");

            if (!firstConfirm)
            {
                return;
            }

            bool secondConfirm = ModernMessageBox.Show(
                "This operation can remove local git history (.git). Do you want to continue now?",
                "Final Confirmation",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                "Reset Now",
                "Cancel");

            if (!secondConfirm)
            {
                return;
            }

            if (sender is System.Windows.Controls.Button button)
            {
                button.IsEnabled = false;
                button.Content = "Resetting...";
            }

            try
            {
                var result = _setupResetService.ResetProject(path, removeGit, removeConfig);
                string removedText = result.RemovedPaths.Count == 0
                    ? "No files were removed."
                    : $"Removed:{Environment.NewLine}{string.Join(Environment.NewLine, result.RemovedPaths.Select(p => $"- {p}"))}";
                string skippedText = result.SkippedPaths.Count == 0
                    ? string.Empty
                    : $"{Environment.NewLine}{Environment.NewLine}Skipped (not found):{Environment.NewLine}{string.Join(Environment.NewLine, result.SkippedPaths.Select(p => $"- {p}"))}";

                ModernMessageBox.Show($"{removedText}{skippedText}", "Reset Completed", MessageBoxButton.OK, MessageBoxImage.Information);
                GitService.SetWorkingDirectory(path);
                await RunSetupWizardAsync(path);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Reset failed: {ex.Message}", "Reset Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (sender is System.Windows.Controls.Button restoreButton)
                {
                    restoreButton.IsEnabled = true;
                    restoreButton.Content = "♻ Reset And Run Wizard";
                }
            }
        }

        private async Task RunSetupWizardAsync(string path)
        {
            GitService.SetWorkingDirectory(path);
            var gitService = new GitService();
            bool allowSkip = gitService.IsGitRepository() && !_configService.HasProjectConfigFile(path);
            var wizard = new ProjectSetupWizard(path, allowSkip);

            if (WindowOwnerService.ShowDialogOwned(wizard, this) == true)
            {
                ModernMessageBox.Show("Project configuration re-setup successfully! 🔄", "Setup Completed", MessageBoxButton.OK, MessageBoxImage.Information);
                await ReloadSettingsForPath(path);
            }
        }

        private void LoadTelegramSettings(ConfigurationService.GlobalConfig globalConfig)
        {
            _telegramTokenDirty = false;
            if (TelegramEnabledCheckBox != null)
            {
                TelegramEnabledCheckBox.IsChecked = globalConfig.TelegramEnabled;
            }

            if (TelegramAllowedIdsTextBox != null)
            {
                TelegramAllowedIdsTextBox.Text = globalConfig.TelegramAllowedUserIds ?? string.Empty;
            }

            if (TelegramTokenBox != null)
            {
                TelegramTokenBox.Password = string.Empty;
            }

            if (TelegramTokenHint != null)
            {
                var hasToken = !string.IsNullOrWhiteSpace(globalConfig.TelegramBotToken);
                TelegramTokenHint.Text = hasToken
                    ? Loc.T("telegram.tokenSavedHint")
                    : Loc.T("telegram.tokenHint");
            }

            if (TelegramStatusText != null)
            {
                TelegramStatusText.Text = GitDeployPro.Services.Telegram.TelegramPoller.Instance.StatusText;
            }

            if (CursorAgentEnabledCheckBox != null)
            {
                CursorAgentEnabledCheckBox.IsChecked = globalConfig.CursorAgentEnabled;
            }

            if (CursorAgentPathTextBox != null)
            {
                CursorAgentPathTextBox.Text = globalConfig.CursorAgentPath ?? string.Empty;
            }

            if (CursorAgentModelTextBox != null)
            {
                CursorAgentModelTextBox.Text = globalConfig.CursorAgentModel ?? string.Empty;
            }

            if (CursorAgentTurnTimeoutMinutesTextBox != null)
            {
                var mins = globalConfig.CursorAgentTurnTimeoutMinutes;
                if (mins <= 0)
                {
                    mins = 30;
                }

                CursorAgentTurnTimeoutMinutesTextBox.Text = mins.ToString();
            }

            if (TelegramQuietProgressCheckBox != null)
            {
                TelegramQuietProgressCheckBox.IsChecked = globalConfig.TelegramQuietProgress;
            }

            if (CursorStatusText != null)
            {
                var detected = GitDeployPro.Services.Telegram.CursorAgentBridge.Instance
                    .ResolveAgentExecutable(globalConfig.CursorAgentPath);
                CursorStatusText.Text = string.IsNullOrWhiteSpace(detected)
                    ? Loc.T("cursor.agentMissing")
                    : Loc.T("cursor.agentFound", detected);
            }

            RefreshCursorDiskSummary();
            RefreshCursorChatsList();
            LoadCursorAutoCleanUi(globalConfig);

            if (AgentEngineComboBox != null)
            {
                var engine = (globalConfig.AgentEngine ?? "cursor").Trim().ToLowerInvariant();
                foreach (ComboBoxItem item in AgentEngineComboBox.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), engine, StringComparison.OrdinalIgnoreCase))
                    {
                        AgentEngineComboBox.SelectedItem = item;
                        break;
                    }
                }
            }

            if (ClaudeAgentEnabledCheckBox != null)
            {
                ClaudeAgentEnabledCheckBox.IsChecked = globalConfig.ClaudeAgentEnabled;
            }

            if (ClaudeCliPathTextBox != null)
            {
                ClaudeCliPathTextBox.Text = globalConfig.ClaudeCliPath ?? string.Empty;
            }

            if (ClaudeAgentModelTextBox != null)
            {
                ClaudeAgentModelTextBox.Text = globalConfig.ClaudeAgentModel ?? string.Empty;
            }

            if (ClaudePermissionModeComboBox != null)
            {
                var mode = string.Equals(globalConfig.ClaudePermissionMode, "acceptEdits", StringComparison.OrdinalIgnoreCase)
                    ? "acceptEdits"
                    : "bypassPermissions";
                foreach (ComboBoxItem item in ClaudePermissionModeComboBox.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
                    {
                        ClaudePermissionModeComboBox.SelectedItem = item;
                        break;
                    }
                }
            }

            if (ClaudeTurnTimeoutTextBox != null)
            {
                ClaudeTurnTimeoutTextBox.Text = Math.Clamp(
                    globalConfig.ClaudeAgentTurnTimeoutMinutes <= 0 ? 30 : globalConfig.ClaudeAgentTurnTimeoutMinutes,
                    5,
                    180).ToString();
            }

            if (ClaudeStatusText != null)
            {
                var detected = GitDeployPro.Services.Telegram.ClaudeAgentBridge.Instance
                    .ResolveClaudeExecutable(globalConfig.ClaudeCliPath);
                ClaudeStatusText.Text = string.IsNullOrWhiteSpace(detected)
                    ? Loc.T("claude.agentMissing")
                    : Loc.T("cursor.agentFound", detected);
            }

            if (GoogleAgentEnabledCheckBox != null)
            {
                GoogleAgentEnabledCheckBox.IsChecked = globalConfig.GoogleAgentEnabled;
            }

            if (GoogleCliPathTextBox != null)
            {
                GoogleCliPathTextBox.Text = globalConfig.GoogleCliPath ?? string.Empty;
            }

            if (GoogleAgentModelTextBox != null)
            {
                GoogleAgentModelTextBox.Text = string.IsNullOrWhiteSpace(globalConfig.GoogleAgentModel)
                    ? GitDeployPro.Services.Telegram.GoogleCliRunner.DefaultModel
                    : globalConfig.GoogleAgentModel;
            }

            if (GoogleAgentEffortComboBox != null)
            {
                var effort = string.IsNullOrWhiteSpace(globalConfig.GoogleAgentEffort)
                    ? GitDeployPro.Services.Telegram.GoogleCliRunner.DefaultEffort
                    : globalConfig.GoogleAgentEffort.Trim().ToLowerInvariant();
                foreach (ComboBoxItem item in GoogleAgentEffortComboBox.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), effort, StringComparison.OrdinalIgnoreCase))
                    {
                        GoogleAgentEffortComboBox.SelectedItem = item;
                        break;
                    }
                }
            }

            if (GooglePermissionModeComboBox != null)
            {
                var gMode = string.IsNullOrWhiteSpace(globalConfig.GooglePermissionMode)
                    ? "bypassPermissions"
                    : globalConfig.GooglePermissionMode.Trim();
                foreach (ComboBoxItem item in GooglePermissionModeComboBox.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), gMode, StringComparison.OrdinalIgnoreCase))
                    {
                        GooglePermissionModeComboBox.SelectedItem = item;
                        break;
                    }
                }
            }

            if (GoogleTurnTimeoutTextBox != null)
            {
                GoogleTurnTimeoutTextBox.Text = Math.Clamp(
                    globalConfig.GoogleAgentTurnTimeoutMinutes <= 0 ? 30 : globalConfig.GoogleAgentTurnTimeoutMinutes,
                    5,
                    180).ToString();
            }

            if (GoogleStatusText != null)
            {
                var detected = GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance
                    .ResolveAgyExecutable(globalConfig.GoogleCliPath);
                GoogleStatusText.Text = string.IsNullOrWhiteSpace(detected)
                    ? Loc.T("google.agentMissing")
                    : Loc.T("cursor.agentFound", detected);
            }
        }

        private void PersistTelegramFields(ConfigurationService.GlobalConfig cfg)
        {
            cfg.TelegramEnabled = TelegramEnabledCheckBox?.IsChecked == true;
            cfg.TelegramAllowedUserIds = TelegramAllowedIdsTextBox?.Text?.Trim() ?? string.Empty;
            if (_telegramTokenDirty && !string.IsNullOrWhiteSpace(TelegramTokenBox?.Password))
            {
                cfg.TelegramBotToken = EncryptionService.Encrypt(TelegramTokenBox.Password.Trim());
            }
        }

        private void TelegramTokenBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            _telegramTokenDirty = !string.IsNullOrWhiteSpace(TelegramTokenBox?.Password);
        }

        private void PersistCursorFields(ConfigurationService.GlobalConfig cfg)
        {
            cfg.CursorAgentEnabled = CursorAgentEnabledCheckBox?.IsChecked == true;
            cfg.CursorAgentPath = CursorAgentPathTextBox?.Text?.Trim() ?? string.Empty;
            cfg.CursorAgentModel = CursorAgentModelTextBox?.Text?.Trim() ?? string.Empty;
            cfg.CursorAgentTurnTimeoutMinutes = ParseCursorTurnTimeoutMinutes();
            PersistCursorAutoCleanFields(cfg);
            PersistSharedAgentFields(cfg);
        }

        private int ParseCursorTurnTimeoutMinutes()
        {
            var raw = CursorAgentTurnTimeoutMinutesTextBox?.Text?.Trim() ?? string.Empty;
            if (!int.TryParse(raw, out var minutes) || minutes <= 0)
            {
                return 30;
            }

            return Math.Clamp(minutes, 5, 180);
        }

        private void PersistCursorAutoCleanFields(ConfigurationService.GlobalConfig cfg)
        {
            if (CursorAutoCleanEnabledCheck == null)
            {
                return;
            }

            cfg.CursorAutoCleanEnabled = CursorAutoCleanEnabledCheck.IsChecked == true;
            cfg.CursorAutoCleanOlderThanDays = GetCursorAutoCleanDays();
            var time = CursorAutoCleanTimeBox?.Text?.Trim() ?? "03:30";
            if (GitDeployPro.Services.Cursor.CursorAutoCleanupRunner.ParseTime(time) == null)
            {
                time = "03:30";
            }

            cfg.CursorAutoCleanTimeLocal = time;
            cfg.CursorAutoCleanPurgeOrphans = CursorAutoCleanOrphansCheck?.IsChecked != false;
            cfg.CursorAutoCleanVacuum = CursorAutoCleanVacuumCheck?.IsChecked != false;
            cfg.CursorAutoCleanDiskCache = CursorAutoCleanDiskCheck?.IsChecked != false;
            cfg.CursorAutoCleanForceQuit = CursorAutoCleanForceQuitCheck?.IsChecked == true;
        }

        private void LoadCursorAutoCleanUi(ConfigurationService.GlobalConfig cfg)
        {
            _cursorAutoCleanUiLoading = true;
            try
            {
                if (CursorAutoCleanEnabledCheck != null)
                {
                    CursorAutoCleanEnabledCheck.IsChecked = cfg.CursorAutoCleanEnabled;
                }

                if (CursorAutoCleanDaysCombo != null)
                {
                    var days = cfg.CursorAutoCleanOlderThanDays <= 0 ? 30 : cfg.CursorAutoCleanOlderThanDays;
                    ComboBoxItem? match = null;
                    foreach (ComboBoxItem item in CursorAutoCleanDaysCombo.Items)
                    {
                        if (int.TryParse(item.Tag?.ToString(), out var d) && d == days)
                        {
                            match = item;
                            break;
                        }
                    }

                    CursorAutoCleanDaysCombo.SelectedItem = match ?? CursorAutoCleanDaysCombo.Items[2];
                }

                if (CursorAutoCleanTimeBox != null)
                {
                    CursorAutoCleanTimeBox.Text = string.IsNullOrWhiteSpace(cfg.CursorAutoCleanTimeLocal)
                        ? "03:30"
                        : cfg.CursorAutoCleanTimeLocal.Trim();
                }

                if (CursorAutoCleanOrphansCheck != null)
                {
                    CursorAutoCleanOrphansCheck.IsChecked = cfg.CursorAutoCleanPurgeOrphans;
                }

                if (CursorAutoCleanVacuumCheck != null)
                {
                    CursorAutoCleanVacuumCheck.IsChecked = cfg.CursorAutoCleanVacuum;
                }

                if (CursorAutoCleanDiskCheck != null)
                {
                    CursorAutoCleanDiskCheck.IsChecked = cfg.CursorAutoCleanDiskCache;
                }

                if (CursorAutoCleanForceQuitCheck != null)
                {
                    CursorAutoCleanForceQuitCheck.IsChecked = cfg.CursorAutoCleanForceQuit;
                }

                RefreshCursorAutoCleanStatus(cfg);
            }
            finally
            {
                _cursorAutoCleanUiLoading = false;
            }
        }

        private void RefreshCursorAutoCleanStatus(ConfigurationService.GlobalConfig? cfg = null)
        {
            if (CursorAutoCleanStatusText == null)
            {
                return;
            }

            cfg ??= _configService.LoadGlobalConfig();
            if (!cfg.CursorAutoCleanEnabled)
            {
                CursorAutoCleanStatusText.Text = Loc.T("cursor.autoOff");
                return;
            }

            var next = GitDeployPro.Services.Cursor.CursorAutoCleanupRunner.GetNextRunLocal(cfg);
            var last = cfg.CursorAutoCleanLastRunUtc is DateTime utc
                ? utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "—";
            var result = string.IsNullOrWhiteSpace(cfg.CursorAutoCleanLastResult)
                ? ""
                : " · " + cfg.CursorAutoCleanLastResult;
            CursorAutoCleanStatusText.Text = Loc.T(
                "cursor.autoStatus",
                next.ToString("yyyy-MM-dd HH:mm"),
                last) + result;
        }

        private bool _cursorAutoCleanUiLoading;

        private void CursorAutoClean_Changed(object sender, RoutedEventArgs e)
        {
            if (_cursorAutoCleanUiLoading)
            {
                return;
            }

            try
            {
                _configService.UpdateGlobalConfig(PersistCursorAutoCleanFields);
                RefreshCursorAutoCleanStatus();
                // Do NOT ForceCheck — that used to run cleanup immediately after 03:30 with no LastRun.
                GitDeployPro.Services.Cursor.CursorAutoCleanupRunner.Instance.NudgeTimer();
            }
            catch (Exception ex)
            {
                if (CursorAutoCleanStatusText != null)
                {
                    CursorAutoCleanStatusText.Text = ex.Message;
                }
            }
        }

        private async void CursorAutoCleanRunNow_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistCursorAutoCleanFields);
                if (CursorAutoCleanStatusText != null)
                {
                    CursorAutoCleanStatusText.Text = Loc.T("cursor.autoRunning");
                }

                if (CursorAutoCleanRunNowBtn != null)
                {
                    CursorAutoCleanRunNowBtn.IsEnabled = false;
                }

                var force = CursorAutoCleanForceQuitCheck?.IsChecked == true;
                var (ok, message) = await GitDeployPro.Services.Cursor.CursorAutoCleanupRunner.Instance
                    .RunNowAsync(force)
                    .ConfigureAwait(true);

                if (CursorAutoCleanStatusText != null)
                {
                    CursorAutoCleanStatusText.Foreground = (System.Windows.Media.Brush)FindResource(
                        ok ? "Status.Success" : "Status.Error");
                    CursorAutoCleanStatusText.Text = message;
                }

                RefreshCursorChatsList();
                RefreshCursorDiskSummary();
            }
            catch (Exception ex)
            {
                if (CursorAutoCleanStatusText != null)
                {
                    CursorAutoCleanStatusText.Foreground = (System.Windows.Media.Brush)FindResource("Status.Error");
                    CursorAutoCleanStatusText.Text = ex.Message;
                }
            }
            finally
            {
                if (CursorAutoCleanRunNowBtn != null)
                {
                    CursorAutoCleanRunNowBtn.IsEnabled = true;
                }
            }
        }

        private int GetCursorAutoCleanDays()
        {
            if (CursorAutoCleanDaysCombo?.SelectedItem is ComboBoxItem item
                && int.TryParse(item.Tag?.ToString(), out var days))
            {
                return days;
            }

            return 30;
        }

        private void PersistSharedAgentFields(ConfigurationService.GlobalConfig cfg)
        {
            var quiet = TelegramQuietProgressCheckBox?.IsChecked == true;
            cfg.TelegramQuietProgress = quiet;
            cfg.CursorTelegramQuietProgress = quiet; // legacy mirror
            if (AgentEngineComboBox?.SelectedItem is ComboBoxItem engineItem
                && engineItem.Tag is string engineTag
                && !string.IsNullOrWhiteSpace(engineTag))
            {
                cfg.AgentEngine = engineTag.Trim().ToLowerInvariant();
            }
        }

        private void PersistClaudeFields(ConfigurationService.GlobalConfig cfg)
        {
            cfg.ClaudeAgentEnabled = ClaudeAgentEnabledCheckBox?.IsChecked == true;
            cfg.ClaudeCliPath = ClaudeCliPathTextBox?.Text?.Trim() ?? string.Empty;
            cfg.ClaudeAgentModel = ClaudeAgentModelTextBox?.Text?.Trim() ?? string.Empty;
            if (ClaudePermissionModeComboBox?.SelectedItem is ComboBoxItem modeItem
                && modeItem.Tag is string modeTag
                && !string.IsNullOrWhiteSpace(modeTag))
            {
                cfg.ClaudePermissionMode = modeTag.Trim();
            }

            if (int.TryParse(ClaudeTurnTimeoutTextBox?.Text?.Trim(), out var minutes))
            {
                cfg.ClaudeAgentTurnTimeoutMinutes = Math.Clamp(minutes, 5, 180);
            }

            PersistSharedAgentFields(cfg);
        }

        private void PersistGoogleFields(ConfigurationService.GlobalConfig cfg)
        {
            cfg.GoogleAgentEnabled = GoogleAgentEnabledCheckBox?.IsChecked == true;
            cfg.GoogleCliPath = GoogleCliPathTextBox?.Text?.Trim() ?? string.Empty;
            var model = GoogleAgentModelTextBox?.Text?.Trim() ?? string.Empty;
            cfg.GoogleAgentModel = string.IsNullOrWhiteSpace(model)
                ? GitDeployPro.Services.Telegram.GoogleCliRunner.DefaultModel
                : model;
            if (GoogleAgentEffortComboBox?.SelectedItem is ComboBoxItem effortItem
                && effortItem.Tag is string effortTag
                && !string.IsNullOrWhiteSpace(effortTag))
            {
                cfg.GoogleAgentEffort = effortTag.Trim().ToLowerInvariant();
            }

            if (GooglePermissionModeComboBox?.SelectedItem is ComboBoxItem gModeItem
                && gModeItem.Tag is string gModeTag
                && !string.IsNullOrWhiteSpace(gModeTag))
            {
                cfg.GooglePermissionMode = gModeTag.Trim();
            }

            if (int.TryParse(GoogleTurnTimeoutTextBox?.Text?.Trim(), out var gMinutes))
            {
                cfg.GoogleAgentTurnTimeoutMinutes = Math.Clamp(gMinutes, 5, 180);
            }

            PersistSharedAgentFields(cfg);
        }

        private void SetGoogleStatus(string text, string brushKey)
        {
            if (GoogleStatusText == null)
            {
                return;
            }

            GoogleStatusText.Foreground = (System.Windows.Media.Brush)FindResource(brushKey);
            GoogleStatusText.Text = text;
        }

        private void GoogleDetectButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshProcessPathFromSystem();
            GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance.InvalidatePathCache();
            var detected = GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance
                .ResolveAgyExecutable(GoogleCliPathTextBox?.Text?.Trim());
            SetGoogleStatus(
                string.IsNullOrWhiteSpace(detected) ? Loc.T("google.agentMissing") : Loc.T("cursor.agentFound", detected),
                string.IsNullOrWhiteSpace(detected) ? "Status.Error" : "Status.Success");

            if (!string.IsNullOrWhiteSpace(detected)
                && GoogleCliPathTextBox != null
                && string.IsNullOrWhiteSpace(GoogleCliPathTextBox.Text))
            {
                GoogleCliPathTextBox.Text = detected;
            }
        }

        private void GoogleSaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistGoogleFields);
                var cfg = _configService.LoadGlobalConfig();
                GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance.InvalidatePathCache();
                var exe = GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance.ResolveAgyExecutable(cfg.GoogleCliPath);
                SetGoogleStatus(
                    string.IsNullOrWhiteSpace(exe) ? Loc.T("google.settingsSavedMissing") : Loc.T("google.settingsSaved"),
                    string.IsNullOrWhiteSpace(exe) ? "Status.Error" : "Status.Success");
                GitDeployPro.Services.Telegram.AgentFacade.InvalidateAfterSettingsSave(cfg.TelegramActiveProjectPath);
            }
            catch (Exception ex)
            {
                SetGoogleStatus(Loc.T("google.failed", ex.Message), "Status.Error");
            }
        }

        private void GoogleLoginButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                RefreshProcessPathFromSystem();
                GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance.InvalidatePathCache();
                GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance.OpenLoginTerminal(GoogleCliPathTextBox?.Text?.Trim());
                SetGoogleStatus(Loc.T("google.loginOpened"), "Text.Muted");
            }
            catch (Exception ex)
            {
                SetGoogleStatus(Loc.T("google.failed", ex.Message), "Status.Error");
            }
        }

        private async void GoogleTestButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                RefreshProcessPathFromSystem();
                SetGoogleStatus("Testing Google Antigravity CLI…", "Text.Muted");
                var result = await GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance
                    .TestConnectionAsync(GoogleCliPathTextBox?.Text?.Trim());
                SetGoogleStatus(
                    result.Message,
                    result.Ok ? "Status.Success" : (result.NeedsLogin ? "Status.Warning" : "Status.Error"));
            }
            catch (Exception ex)
            {
                SetGoogleStatus(Loc.T("google.testFail", ex.Message), "Status.Error");
            }
        }

        private void GoogleInstallButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var exe = GitDeployPro.Services.Telegram.GoogleAgentBridge.Instance
                    .ResolveAgyExecutable(GoogleCliPathTextBox?.Text?.Trim());
                var script = !string.IsNullOrWhiteSpace(exe)
                    ? $"& '{exe.Replace("'", "''")}' update"
                    : "irm https://antigravity.google/cli/install.ps1 | iex";
                var inner = string.Join("; ", new[]
                {
                    "Write-Host '=== GitDeploy: Google Antigravity CLI ===' -ForegroundColor Cyan",
                    script,
                    "Write-Host ''",
                    "Write-Host 'Run agy once to sign in with Google, then click Detect in GitDeploy.' -ForegroundColor Yellow",
                    "pause"
                });

                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoExit -NoProfile -ExecutionPolicy Bypass -Command \"" + inner.Replace("\"", "\\\"") + "\"",
                    UseShellExecute = true,
                    WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                });
                SetGoogleStatus(Loc.T("google.installTerminalOpened"), "Text.Muted");
            }
            catch (Exception ex)
            {
                SetGoogleStatus(Loc.T("google.installFailed", ex.Message), "Status.Error");
            }
        }

        private void SetClaudeStatus(string text, string brushKey)
        {
            if (ClaudeStatusText == null)
            {
                return;
            }

            ClaudeStatusText.Foreground = (System.Windows.Media.Brush)FindResource(brushKey);
            ClaudeStatusText.Text = text;
        }

        private void ClaudeDetectButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshProcessPathFromSystem();
            GitDeployPro.Services.Telegram.ClaudeAgentBridge.Instance.InvalidatePathCache();
            var detected = GitDeployPro.Services.Telegram.ClaudeAgentBridge.Instance
                .ResolveClaudeExecutable(ClaudeCliPathTextBox?.Text?.Trim());
            SetClaudeStatus(
                string.IsNullOrWhiteSpace(detected) ? Loc.T("claude.agentMissing") : Loc.T("cursor.agentFound", detected),
                string.IsNullOrWhiteSpace(detected) ? "Status.Error" : "Status.Success");

            if (!string.IsNullOrWhiteSpace(detected)
                && ClaudeCliPathTextBox != null
                && string.IsNullOrWhiteSpace(ClaudeCliPathTextBox.Text))
            {
                ClaudeCliPathTextBox.Text = detected;
            }
        }

        private void ClaudeSaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistClaudeFields);
                var cfg = _configService.LoadGlobalConfig();
                GitDeployPro.Services.Telegram.ClaudeAgentBridge.Instance.InvalidatePathCache();
                var exe = GitDeployPro.Services.Telegram.ClaudeAgentBridge.Instance.ResolveClaudeExecutable(cfg.ClaudeCliPath);
                SetClaudeStatus(
                    string.IsNullOrWhiteSpace(exe) ? Loc.T("claude.settingsSavedMissing") : Loc.T("claude.settingsSaved"),
                    string.IsNullOrWhiteSpace(exe) ? "Status.Error" : "Status.Success");
                GitDeployPro.Services.Telegram.AgentFacade.InvalidateAfterSettingsSave(cfg.TelegramActiveProjectPath);
            }
            catch (Exception ex)
            {
                SetClaudeStatus(Loc.T("claude.failed", ex.Message), "Status.Error");
            }
        }

        private void ClaudeHelpButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                RefreshProcessPathFromSystem();
                var window = new ClaudeCliHelpWindow(ClaudeCliPathTextBox?.Text?.Trim())
                {
                    Owner = Window.GetWindow(this)
                };
                window.ShowDialog();
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(ex.Message, Loc.T("common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ClaudeInstallButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                OpenClaudeCliInstallTerminal();
                SetClaudeStatus(Loc.T("claude.installTerminalOpened"), "Text.Muted");
            }
            catch (Exception ex)
            {
                SetClaudeStatus(Loc.T("claude.installFailed", ex.Message), "Status.Error");
            }
        }

        private static void OpenClaudeCliInstallTerminal()
        {
            // Visible terminal so the operator can watch npm progress and run `claude` once to log in.
            const string installScript = "npm install -g @anthropic-ai/claude-code";
            var inner = string.Join("; ", new[]
            {
                "Write-Host '=== GitDeploy: Installing Claude Code CLI ===' -ForegroundColor Cyan",
                "Write-Host 'Command: " + installScript + "' -ForegroundColor DarkGray",
                "Write-Host ''",
                installScript,
                "Write-Host ''",
                "Write-Host '=== Install finished ===' -ForegroundColor Green",
                "Write-Host 'Now run: claude   (log in once), then close this window and click Detect in GitDeploy.' -ForegroundColor Yellow",
                "Write-Host ''",
                "pause"
            });

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoExit -NoProfile -ExecutionPolicy Bypass -Command \"" + inner.Replace("\"", "\\\"") + "\"",
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            });
        }

        private void CursorSaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistCursorFields);
                if (CursorStatusText != null)
                {
                    var path = CursorAgentPathTextBox?.Text?.Trim();
                    var detected = GitDeployPro.Services.Telegram.CursorAgentBridge.Instance
                        .ResolveAgentExecutable(path);
                    CursorStatusText.Foreground = (System.Windows.Media.Brush)FindResource(
                        string.IsNullOrWhiteSpace(detected) ? "Status.Error" : "Status.Success");
                    CursorStatusText.Text = string.IsNullOrWhiteSpace(detected)
                        ? Loc.T("cursor.settingsSavedMissing")
                        : Loc.T("cursor.settingsSaved", detected);
                }

                var projectPath = _configService.LoadGlobalConfig().LastProjectPath;
                GitDeployPro.Services.Telegram.AgentFacade.InvalidateAfterSettingsSave(projectPath);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(ex.Message, Loc.T("common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CursorDetectButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshProcessPathFromSystem();
            var typed = CursorAgentPathTextBox?.Text?.Trim();
            var detected = GitDeployPro.Services.Telegram.CursorAgentBridge.Instance
                .ResolveAgentExecutable(typed);
            if (CursorStatusText != null)
            {
                CursorStatusText.Foreground = (System.Windows.Media.Brush)FindResource(
                    string.IsNullOrWhiteSpace(detected) ? "Status.Error" : "Status.Success");
                CursorStatusText.Text = string.IsNullOrWhiteSpace(detected)
                    ? Loc.T("cursor.agentMissing")
                    : Loc.T("cursor.agentFound", detected);
            }

            if (!string.IsNullOrWhiteSpace(detected)
                && CursorAgentPathTextBox != null
                && string.IsNullOrWhiteSpace(CursorAgentPathTextBox.Text))
            {
                CursorAgentPathTextBox.Text = detected;
            }
        }

        private void CursorDiskRefresh_Click(object sender, RoutedEventArgs e)
            => RefreshCursorDiskSummary();

        private async void CursorDiskSafeClear_Click(object sender, RoutedEventArgs e)
            => await RunCursorDiskClearAsync(GitDeployPro.Services.Cursor.CursorCleanupProfile.Safe)
                .ConfigureAwait(true);

        private async void CursorDiskAggressiveClear_Click(object sender, RoutedEventArgs e)
        {
            var confirm = ModernMessageBox.Show(
                Loc.T("cursor.diskAggressiveConfirm"),
                Loc.T("cursor.diskTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (!confirm)
            {
                return;
            }

            await RunCursorDiskClearAsync(GitDeployPro.Services.Cursor.CursorCleanupProfile.Aggressive)
                .ConfigureAwait(true);
        }

        private void CursorChatsRefresh_Click(object sender, RoutedEventArgs e)
            => RefreshCursorChatsList();

        private void CursorChatsDaysCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CursorChatsList == null)
            {
                return;
            }

            RefreshCursorChatsList();
        }

        private void CursorChatsSelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (CursorChatsList?.ItemsSource is not System.Collections.IEnumerable items)
            {
                return;
            }

            var on = CursorChatsSelectAll?.IsChecked == true;
            foreach (var item in items)
            {
                if (item is CursorChatProjectVm vm)
                {
                    vm.IsSelected = on;
                }
            }
        }

        private async void CursorChatsDeleteOld_Click(object sender, RoutedEventArgs e)
        {
            var days = GetCursorChatsDaysFilter();
            var selected = (CursorChatsList?.ItemsSource as IEnumerable<CursorChatProjectVm>)
                ?.Where(x => x.IsSelected)
                .Select(x => x.WorkspaceId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList() ?? new List<string>();

            if (selected.Count == 0)
            {
                ModernMessageBox.Show(
                    Loc.T("cursor.chatsNoneSelected"),
                    Loc.T("cursor.chatsTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var vacuum = CursorChatsVacuumCheck?.IsChecked == true;
            var purgeOrphans = CursorChatsPurgeOrphansCheck?.IsChecked != false;
            var confirm = ModernMessageBox.Show(
                Loc.T("cursor.chatsDeleteConfirm", days, selected.Count),
                Loc.T("cursor.chatsTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (!confirm)
            {
                return;
            }

            var scan = GitDeployPro.Services.Cursor.CursorChatCleanupService.Scan(days);
            var force = false;
            if (scan.CursorRunning)
            {
                var quit = ModernMessageBox.Show(
                    Loc.T("cursor.diskNeedQuit"),
                    Loc.T("cursor.chatsTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (!quit)
                {
                    if (CursorChatsResultText != null)
                    {
                        CursorChatsResultText.Text = Loc.T("cursor.diskCancelled");
                    }

                    return;
                }

                force = true;
            }

            SetCursorChatsBusy(true);
            if (CursorChatsResultText != null)
            {
                CursorChatsResultText.Foreground = (System.Windows.Media.Brush)FindResource("Text.Muted");
                CursorChatsResultText.Text = Loc.T("cursor.chatsWorking");
            }

            var progress = new Progress<GitDeployPro.Services.Cursor.CursorChatDeleteProgress>(p =>
            {
                UpdateCursorChatsProgress(p);
            });

            try
            {
                var result = await GitDeployPro.Services.Cursor.CursorChatCleanupService
                    .DeleteOlderAsync(days, selected, vacuum, force, purgeOrphans, progress)
                    .ConfigureAwait(true);

                if (CursorChatsResultText != null)
                {
                    CursorChatsResultText.Foreground = (System.Windows.Media.Brush)FindResource(
                        result.Ok ? "Status.Success" : "Status.Error");
                    CursorChatsResultText.Text = result.Message;
                }
            }
            finally
            {
                SetCursorChatsBusy(false);
            }

            RefreshCursorChatsList();
            RefreshCursorDiskSummary();
        }

        private void SetCursorChatsBusy(bool busy)
        {
            if (CursorChatsDeleteBtn != null)
            {
                CursorChatsDeleteBtn.IsEnabled = !busy;
            }

            if (CursorChatsRefreshBtn != null)
            {
                CursorChatsRefreshBtn.IsEnabled = !busy;
            }

            if (CursorChatsDaysCombo != null)
            {
                CursorChatsDaysCombo.IsEnabled = !busy;
            }

            if (CursorChatsVacuumCheck != null)
            {
                CursorChatsVacuumCheck.IsEnabled = !busy;
            }

            if (CursorChatsPurgeOrphansCheck != null)
            {
                CursorChatsPurgeOrphansCheck.IsEnabled = !busy;
            }

            if (CursorChatsList != null)
            {
                CursorChatsList.IsEnabled = !busy;
            }

            if (CursorChatsProgress != null)
            {
                CursorChatsProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                if (busy)
                {
                    CursorChatsProgress.IsIndeterminate = true;
                    CursorChatsProgress.Value = 0;
                }
                else
                {
                    CursorChatsProgress.IsIndeterminate = false;
                    CursorChatsProgress.Value = 0;
                }
            }

            if (CursorChatsProgressText != null)
            {
                CursorChatsProgressText.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                if (busy)
                {
                    CursorChatsProgressText.Text = Loc.T("cursor.chatsWorking");
                }
            }
        }

        private void UpdateCursorChatsProgress(GitDeployPro.Services.Cursor.CursorChatDeleteProgress p)
        {
            if (CursorChatsProgress == null || CursorChatsProgressText == null)
            {
                return;
            }

            var total = Math.Max(1, p.Total);
            var current = Math.Max(0, p.Current);
            if (p.Phase is "scan" or "vacuum" || total <= 1 && current == 0)
            {
                CursorChatsProgress.IsIndeterminate = p.Phase is "backup" or "quit" or "collect" or "auth"
                    || (p.Phase == "scan" && current == 0);
                if (!CursorChatsProgress.IsIndeterminate)
                {
                    CursorChatsProgress.Maximum = total;
                    CursorChatsProgress.Value = Math.Min(current, total);
                }
            }
            else
            {
                CursorChatsProgress.IsIndeterminate = false;
                CursorChatsProgress.Maximum = total;
                CursorChatsProgress.Value = Math.Min(current, total);
            }

            var elapsed = FormatCursorChatsElapsed(p.Elapsed);
            string text;
            if (current > 0 && p.Elapsed.TotalSeconds >= 2 && current < total)
            {
                var rate = current / p.Elapsed.TotalSeconds;
                var remainSec = rate > 0.01 ? (total - current) / rate : 0;
                var eta = FormatCursorChatsElapsed(TimeSpan.FromSeconds(Math.Max(0, remainSec)));
                text = Loc.T(
                    "cursor.chatsProgressEta",
                    string.IsNullOrWhiteSpace(p.Detail) ? p.Phase : p.Detail,
                    current,
                    total,
                    elapsed,
                    eta,
                    p.DeletedKvRows);
            }
            else
            {
                text = Loc.T(
                    "cursor.chatsProgress",
                    string.IsNullOrWhiteSpace(p.Detail) ? p.Phase : p.Detail,
                    current,
                    total,
                    elapsed,
                    p.DeletedKvRows);
            }

            CursorChatsProgressText.Text = text;
            if (CursorChatsResultText != null)
            {
                CursorChatsResultText.Text = text;
            }
        }

        private static string FormatCursorChatsElapsed(TimeSpan t)
        {
            if (t.TotalHours >= 1)
            {
                return $"{(int)t.TotalHours}h {t.Minutes:D2}m";
            }

            if (t.TotalMinutes >= 1)
            {
                return $"{(int)t.TotalMinutes}m {t.Seconds:D2}s";
            }

            return $"{t.TotalSeconds:0.0}s";
        }

        private void RefreshCursorChatsList()
        {
            if (CursorChatsList == null)
            {
                return;
            }

            var days = GetCursorChatsDaysFilter();
            try
            {
                var scan = GitDeployPro.Services.Cursor.CursorChatCleanupService.Scan(days);
                if (CursorChatsSummaryText != null)
                {
                    if (!scan.Ok)
                    {
                        CursorChatsSummaryText.Text = scan.Error;
                    }
                    else
                    {
                        var fmt = GitDeployPro.Services.Cursor.CursorDiskCleanupService.FormatBytes;
                        CursorChatsSummaryText.Text = Loc.T(
                            "cursor.chatsSummary",
                            scan.TotalChats,
                            scan.OlderThanDaysTotal,
                            days,
                            fmt(scan.DatabaseBytes),
                            fmt(scan.LiveBytes),
                            fmt(scan.FreelistBytes),
                            scan.AgentBlobCount);
                        CursorChatsSummaryText.Text += "\n" + Loc.T("cursor.chatsSizeHint");
                        if (scan.CursorRunning)
                        {
                            CursorChatsSummaryText.Text += "\n" + Loc.T("cursor.chatsRunningHint");
                        }
                    }
                }

                var vms = scan.Projects.Select(p => new CursorChatProjectVm(p)).ToList();
                CursorChatsList.ItemsSource = vms;
                if (CursorChatsSelectAll != null)
                {
                    CursorChatsSelectAll.IsChecked = vms.Count > 0 && vms.All(v => v.IsSelected);
                }
            }
            catch (Exception ex)
            {
                if (CursorChatsSummaryText != null)
                {
                    CursorChatsSummaryText.Text = ex.Message;
                }

                CursorChatsList.ItemsSource = null;
            }
        }

        private int GetCursorChatsDaysFilter()
        {
            if (CursorChatsDaysCombo?.SelectedItem is ComboBoxItem item
                && int.TryParse(item.Tag?.ToString(), out var days))
            {
                return days;
            }

            return 7;
        }

        private void RefreshCursorDiskSummary()
        {
            if (CursorDiskSummaryText == null)
            {
                return;
            }

            try
            {
                var scan = GitDeployPro.Services.Cursor.CursorDiskCleanupService.Scan();
                var fmt = GitDeployPro.Services.Cursor.CursorDiskCleanupService.FormatBytes;
                CursorDiskSummaryText.Text = Loc.T(
                    "cursor.diskSummary",
                    fmt(scan.TotalCursorBytes),
                    fmt(scan.StateDbBytes),
                    fmt(scan.StateBackupBytes),
                    fmt(scan.SafeReclaimableBytes));
                if (scan.CursorRunning)
                {
                    CursorDiskSummaryText.Text += "\n" + Loc.T(
                        "cursor.diskRunning",
                        string.Join(", ", scan.RunningProcessNames));
                }
            }
            catch (Exception ex)
            {
                CursorDiskSummaryText.Text = ex.Message;
            }
        }

        private async Task RunCursorDiskClearAsync(GitDeployPro.Services.Cursor.CursorCleanupProfile profile)
        {
            if (CursorDiskResultText != null)
            {
                CursorDiskResultText.Foreground = (System.Windows.Media.Brush)FindResource("Text.Muted");
                CursorDiskResultText.Text = Loc.T("cursor.diskWorking");
            }

            var scan = GitDeployPro.Services.Cursor.CursorDiskCleanupService.Scan();
            var force = false;
            if (scan.CursorRunning)
            {
                var quit = ModernMessageBox.Show(
                    Loc.T("cursor.diskNeedQuit"),
                    Loc.T("cursor.diskTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (!quit)
                {
                    if (CursorDiskResultText != null)
                    {
                        CursorDiskResultText.Text = Loc.T("cursor.diskCancelled");
                    }

                    return;
                }

                force = true;
            }

            var result = await GitDeployPro.Services.Cursor.CursorDiskCleanupService
                .ClearAsync(profile, force)
                .ConfigureAwait(true);

            if (CursorDiskResultText != null)
            {
                CursorDiskResultText.Foreground = (System.Windows.Media.Brush)FindResource(
                    result.Ok ? "Status.Success" : "Status.Error");
                CursorDiskResultText.Text = result.Message;
            }

            RefreshCursorDiskSummary();
        }

        private void CursorDocsLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = e.Uri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(ex.Message, Loc.T("common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }

            e.Handled = true;
        }

        private static void RefreshProcessPathFromSystem()
        {
            try
            {
                var machine = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? string.Empty;
                var user = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? string.Empty;
                Environment.SetEnvironmentVariable(
                    "PATH",
                    machine + Path.PathSeparator + user,
                    EnvironmentVariableTarget.Process);
            }
            catch
            {
            }
        }

        private void CursorHelpButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var window = new CursorCliHelpWindow
                {
                    Owner = Window.GetWindow(this)
                };
                window.ShowDialog();
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(ex.Message, Loc.T("common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CursorInstallButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                OpenCursorCliInstallTerminal();
                if (CursorStatusText != null)
                {
                    CursorStatusText.Foreground = (System.Windows.Media.Brush)FindResource("Text.Muted");
                    CursorStatusText.Text = Loc.T("cursor.installTerminalOpened");
                }
            }
            catch (Exception ex)
            {
                if (CursorStatusText != null)
                {
                    CursorStatusText.Foreground = (System.Windows.Media.Brush)FindResource("Status.Error");
                    CursorStatusText.Text = Loc.T("cursor.installFailed", ex.Message);
                }
            }
        }

        private static void OpenCursorCliInstallTerminal()
        {
            // Official Windows install — visible terminal so the operator can watch progress.
            // https://cursor.com/docs/cli/overview
            const string installScript = "irm 'https://cursor.com/install?win32=true' | iex";
            var inner = string.Join("; ", new[]
            {
                "Write-Host '=== GitDeploy: Installing Cursor CLI ===' -ForegroundColor Cyan",
                "Write-Host 'Command: " + installScript + "' -ForegroundColor DarkGray",
                "Write-Host ''",
                installScript,
                "Write-Host ''",
                "Write-Host '=== Install finished ===' -ForegroundColor Green",
                "Write-Host 'Close this window, then in GitDeploy click Detect agent.' -ForegroundColor Yellow",
                "Write-Host ''",
                "pause"
            });

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoExit -NoProfile -ExecutionPolicy Bypass -Command \"" + inner.Replace("\"", "\\\"") + "\"",
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            });
        }

        private void TelegramSaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistTelegramFields);
                _telegramTokenDirty = false;
                if (TelegramTokenBox != null)
                {
                    TelegramTokenBox.Password = string.Empty;
                }

                if (TelegramTokenHint != null)
                {
                    TelegramTokenHint.Text = Loc.T("telegram.tokenSavedHint");
                }

                GitDeployPro.Services.Telegram.TelegramPoller.Instance.Restart();
                if (TelegramStatusText != null)
                {
                    TelegramStatusText.Text = Loc.T("telegram.settingsSaved");
                }
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(ex.Message, Loc.T("common.error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void TelegramTestButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var typed = TelegramTokenBox?.Password;
                var result = await GitDeployPro.Services.Telegram.TelegramPoller.Instance
                    .TestConnectionAsync(typed, System.Threading.CancellationToken.None);
                if (TelegramStatusText != null)
                {
                    TelegramStatusText.Foreground = result.Ok
                        ? (System.Windows.Media.Brush)FindResource("Status.Success")
                        : (System.Windows.Media.Brush)FindResource("Status.Error");
                    TelegramStatusText.Text = result.Message;
                }
            }
            catch (Exception ex)
            {
                if (TelegramStatusText != null)
                {
                    TelegramStatusText.Foreground = (System.Windows.Media.Brush)FindResource("Status.Error");
                    TelegramStatusText.Text = ex.Message;
                }
            }
        }

        private void LoadVpnSettings(ConfigurationService.GlobalConfig globalConfig)
        {
            if (!_vpnStatusHooked)
            {
                VpnKeepAliveService.Instance.StatusChanged += VpnKeepAlive_StatusChanged;
                _vpnStatusHooked = true;
            }

            if (VpnEnabledCheckBox != null)
            {
                VpnEnabledCheckBox.IsChecked = globalConfig.VpnEnabled;
            }

            SelectVpnProviderCombo(VpnProviderFactory.NormalizeProviderId(globalConfig.VpnProvider));
            ApplyVpnProviderUiHints();

            if (VpnGuiPathTextBox != null)
            {
                VpnGuiPathTextBox.Text = VpnProviderFactory.ResolveConfiguredPath(globalConfig);
            }

            if (VpnConnectOnStartupCheckBox != null)
            {
                VpnConnectOnStartupCheckBox.IsChecked = globalConfig.VpnConnectOnStartup;
            }

            if (VpnAutoReconnectCheckBox != null)
            {
                VpnAutoReconnectCheckBox.IsChecked = globalConfig.VpnAutoReconnect;
            }

            if (VpnHealthIntervalTextBox != null)
            {
                VpnHealthIntervalTextBox.Text = (globalConfig.VpnHealthIntervalSeconds > 0
                    ? globalConfig.VpnHealthIntervalSeconds
                    : 30).ToString();
            }

            if (VpnMaxAttemptsTextBox != null)
            {
                VpnMaxAttemptsTextBox.Text = Math.Max(0, globalConfig.VpnMaxReconnectAttempts).ToString();
            }

            if (VpnProbeHostTextBox != null)
            {
                VpnProbeHostTextBox.Text = globalConfig.VpnHealthProbeHost ?? string.Empty;
            }

            if (VpnRequireWanCheckBox != null)
            {
                VpnRequireWanCheckBox.IsChecked = globalConfig.VpnRequireWanForReconnect;
            }

            if (VpnWanHostsTextBox != null)
            {
                var hosts = globalConfig.VpnWanProbeHosts?.Trim() ?? string.Empty;
                // Migrate old international-only default so wartime blocks don't look like dead WAN.
                if (string.IsNullOrWhiteSpace(hosts)
                    || string.Equals(hosts, "1.1.1.1,8.8.8.8", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(hosts, "8.8.8.8,1.1.1.1", StringComparison.OrdinalIgnoreCase))
                {
                    hosts = "178.22.122.100,185.51.200.2,1.1.1.1,8.8.8.8";
                }

                VpnWanHostsTextBox.Text = hosts;
            }

            RefreshVpnProfiles(globalConfig.VpnProfileName);
            ApplyVpnStatusUi(VpnKeepAliveService.Instance.State, VpnKeepAliveService.Instance.StatusMessage);
        }

        private void PersistVpnFields(ConfigurationService.GlobalConfig cfg)
        {
            cfg.VpnEnabled = VpnEnabledCheckBox?.IsChecked == true;
            cfg.VpnProvider = VpnProviderFactory.NormalizeProviderId(GetSelectedVpnProviderId());
            var exePath = VpnGuiPathTextBox?.Text?.Trim() ?? string.Empty;
            if (cfg.VpnProvider == VpnProviderFactory.OpenVpnGui)
            {
                cfg.VpnOpenVpnGuiPath = exePath;
            }
            else
            {
                cfg.VpnOpenVpnConnectPath = exePath;
            }

            cfg.VpnProfileName = (VpnProfileCombo?.SelectedItem as VpnProfileInfo)?.Name
                                 ?? VpnProfileCombo?.SelectedValue as string
                                 ?? cfg.VpnProfileName
                                 ?? string.Empty;
            cfg.VpnConnectOnStartup = VpnConnectOnStartupCheckBox?.IsChecked == true;
            cfg.VpnAutoReconnect = VpnAutoReconnectCheckBox?.IsChecked == true;
            if (!int.TryParse(VpnHealthIntervalTextBox?.Text?.Trim(), out var interval) || interval <= 0)
            {
                interval = 30;
            }

            cfg.VpnHealthIntervalSeconds = Math.Clamp(interval, 10, 600);
            if (!int.TryParse(VpnMaxAttemptsTextBox?.Text?.Trim(), out var maxAttempts) || maxAttempts < 0)
            {
                maxAttempts = 0;
            }

            cfg.VpnMaxReconnectAttempts = maxAttempts;
            cfg.VpnHealthProbeHost = VpnProbeHostTextBox?.Text?.Trim() ?? string.Empty;
            cfg.VpnRequireWanForReconnect = VpnRequireWanCheckBox?.IsChecked != false;
            cfg.VpnWanProbeHosts = string.IsNullOrWhiteSpace(VpnWanHostsTextBox?.Text)
                ? "178.22.122.100,185.51.200.2,1.1.1.1,8.8.8.8"
                : VpnWanHostsTextBox!.Text.Trim();
        }

        private string GetSelectedVpnProviderId()
        {
            if (VpnProviderCombo?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                return tag;
            }

            return VpnProviderFactory.OpenVpnConnect;
        }

        private void SelectVpnProviderCombo(string providerId)
        {
            if (VpnProviderCombo == null)
            {
                return;
            }

            _suppressVpnProviderChange = true;
            try
            {
                for (var i = 0; i < VpnProviderCombo.Items.Count; i++)
                {
                    if (VpnProviderCombo.Items[i] is ComboBoxItem item
                        && item.Tag is string tag
                        && string.Equals(tag, providerId, StringComparison.OrdinalIgnoreCase))
                    {
                        VpnProviderCombo.SelectedIndex = i;
                        return;
                    }
                }

                VpnProviderCombo.SelectedIndex = 0;
            }
            finally
            {
                _suppressVpnProviderChange = false;
            }
        }

        private void ApplyVpnProviderUiHints()
        {
            var providerId = GetSelectedVpnProviderId();
            if (VpnGuiPathTextBox != null)
            {
                MahApps.Metro.Controls.TextBoxHelper.SetWatermark(
                    VpnGuiPathTextBox,
                    providerId == VpnProviderFactory.OpenVpnGui
                        ? @"C:\Program Files\OpenVPN\bin\openvpn-gui.exe"
                        : @"C:\Program Files\OpenVPN Connect\OpenVPNConnect.exe");
            }
        }

        private void VpnProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressVpnProviderChange)
            {
                return;
            }

            ApplyVpnProviderUiHints();
            var cfg = _configService.LoadGlobalConfig();
            var providerId = GetSelectedVpnProviderId();
            if (VpnGuiPathTextBox != null)
            {
                VpnGuiPathTextBox.Text = providerId == VpnProviderFactory.OpenVpnGui
                    ? (cfg.VpnOpenVpnGuiPath ?? string.Empty)
                    : (string.IsNullOrWhiteSpace(cfg.VpnOpenVpnConnectPath)
                        ? (cfg.VpnOpenVpnGuiPath ?? string.Empty)
                        : cfg.VpnOpenVpnConnectPath);
            }

            RefreshVpnProfiles(cfg.VpnProfileName);
        }

        private IVpnProvider GetSelectedVpnProvider() =>
            VpnProviderFactory.Create(GetSelectedVpnProviderId());

        private void RefreshVpnProfiles(string? selectedName)
        {
            if (VpnProfileCombo == null)
            {
                return;
            }

            var exePath = VpnGuiPathTextBox?.Text?.Trim();
            var profiles = GetSelectedVpnProvider().ListProfiles(exePath);
            VpnProfileCombo.ItemsSource = profiles;
            if (!string.IsNullOrWhiteSpace(selectedName))
            {
                var match = profiles.FirstOrDefault(p =>
                    string.Equals(p.Name, selectedName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Name, Path.GetFileNameWithoutExtension(selectedName), StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    VpnProfileCombo.SelectedItem = match;
                    return;
                }
            }

            if (profiles.Count > 0 && VpnProfileCombo.SelectedItem == null)
            {
                VpnProfileCombo.SelectedIndex = 0;
            }
        }

        private void VpnKeepAlive_StatusChanged(object? sender, VpnStatusChangedEventArgs e)
        {
            Dispatcher.InvokeAsync(() => ApplyVpnStatusUi(e.State, e.Message));
        }

        private void ApplyVpnStatusUi(VpnConnectionState state, string message)
        {
            if (VpnStatusText == null)
            {
                return;
            }

            var brushKey = state switch
            {
                VpnConnectionState.Connected => "Status.Success",
                VpnConnectionState.Connecting or VpnConnectionState.Reconnecting => "Status.Warning",
                VpnConnectionState.Error or VpnConnectionState.Down => "Status.Error",
                _ => "Text.Muted"
            };

            try
            {
                VpnStatusText.Foreground = (System.Windows.Media.Brush)FindResource(brushKey);
            }
            catch
            {
            }

            VpnStatusText.Text = string.IsNullOrWhiteSpace(message)
                ? Loc.T("vpn.statusIdle")
                : Loc.T("vpn.statusLine", state.ToString(), message);
        }

        private void VpnDetectButton_Click(object sender, RoutedEventArgs e)
        {
            var found = GetSelectedVpnProvider().ResolveExecutablePath(VpnGuiPathTextBox?.Text);
            if (string.IsNullOrWhiteSpace(found))
            {
                ApplyVpnStatusUi(VpnConnectionState.Error, Loc.T("vpn.detectFail"));
                return;
            }

            if (VpnGuiPathTextBox != null)
            {
                VpnGuiPathTextBox.Text = found;
            }

            RefreshVpnProfiles(VpnProfileCombo?.SelectedValue as string);
            ApplyVpnStatusUi(VpnConnectionState.Idle, Loc.T("vpn.detectOk", found));
        }

        private void VpnRefreshProfilesButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = VpnProfileCombo?.SelectedValue as string
                           ?? (VpnProfileCombo?.SelectedItem as VpnProfileInfo)?.Name;
            RefreshVpnProfiles(selected);
            if (VpnProfileCombo?.Items.Count == 0)
            {
                ApplyVpnStatusUi(VpnConnectionState.Idle, Loc.T("vpn.noProfiles"));
            }
        }

        private void LoadModemSettings(ConfigurationService.GlobalConfig cfg)
        {
            if (ModemDriverCombo == null)
            {
                return;
            }

            _suppressModemDriverChange = true;
            try
            {
                var driver = GitDeployPro.Services.Modem.ModemDriverFactory.Create(cfg.ModemDriver);
                ModemDriverCombo.ItemsSource = GitDeployPro.Services.Modem.ModemDriverFactory.All;
                ModemDriverCombo.SelectedValue = driver.DriverId;
                ModemEnabledCheckBox.IsChecked = cfg.ModemEnabled;
                MahApps.Metro.Controls.TextBoxHelper.SetWatermark(ModemUrlTextBox, driver.DefaultBaseUrl);
                ModemUrlTextBox.Text = string.IsNullOrWhiteSpace(cfg.ModemBaseUrl) ? driver.DefaultBaseUrl : cfg.ModemBaseUrl;
            }
            finally
            {
                _suppressModemDriverChange = false;
            }
            ModemUserTextBox.Text = cfg.ModemUsername ?? string.Empty;
            ModemPasswordBox.Password = string.Empty;
            ModemPlanTextBox.Text = cfg.ModemPlanGb > 0
                ? cfg.ModemPlanGb.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : string.Empty;
            ModemPollTextBox.Text = (cfg.ModemPollSeconds > 0 ? cfg.ModemPollSeconds : 60).ToString();
            ModemThresholdsTextBox.Text = cfg.ModemAlertThresholds ?? string.Empty;
            ModemAlertTelegramCheckBox.IsChecked = cfg.ModemAlertTelegram;
            ModemAlertToastCheckBox.IsChecked = cfg.ModemAlertToast;
            ModemCountUploadCheckBox.IsChecked = cfg.ModemCountUpload;
            ModemReadSmsCheckBox.IsChecked = cfg.ModemReadSms;
            if (ModemAutoRebootCheckBox != null)
            {
                ModemAutoRebootCheckBox.IsChecked = cfg.ModemAutoRebootEnabled;
            }

            if (ModemWanFailsTextBox != null)
            {
                ModemWanFailsTextBox.Text = Math.Clamp(
                    cfg.ModemWanFailBeforeReboot <= 0 ? 5 : cfg.ModemWanFailBeforeReboot,
                    2,
                    30).ToString();
            }

            if (ModemRebootHourTextBox != null)
            {
                ModemRebootHourTextBox.Text = Math.Clamp(
                    cfg.ModemAutoRebootMaxPerHour <= 0 ? 1 : cfg.ModemAutoRebootMaxPerHour,
                    1,
                    5).ToString();
            }

            if (ModemRebootDayTextBox != null)
            {
                ModemRebootDayTextBox.Text = Math.Clamp(
                    cfg.ModemAutoRebootMaxPerDay <= 0 ? 3 : cfg.ModemAutoRebootMaxPerDay,
                    1,
                    12).ToString();
            }
        }

        private void ModemDriverCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressModemDriverChange || ModemUrlTextBox == null)
            {
                return;
            }

            if (ModemDriverCombo?.SelectedItem is not GitDeployPro.Services.Modem.IModemDriver driver)
            {
                return;
            }

            MahApps.Metro.Controls.TextBoxHelper.SetWatermark(ModemUrlTextBox, driver.DefaultBaseUrl);
            var current = (ModemUrlTextBox.Text ?? string.Empty).Trim().TrimEnd('/');
            var isKnownDefault = string.IsNullOrEmpty(current) ||
                GitDeployPro.Services.Modem.ModemDriverFactory.All.Any(d =>
                    string.Equals(d.DefaultBaseUrl.TrimEnd('/'), current, StringComparison.OrdinalIgnoreCase));
            if (isKnownDefault)
            {
                ModemUrlTextBox.Text = driver.DefaultBaseUrl;
            }
        }

        private void PersistModemFields(ConfigurationService.GlobalConfig cfg)
        {
            cfg.ModemEnabled = ModemEnabledCheckBox?.IsChecked == true;
            cfg.ModemDriver = ModemDriverCombo?.SelectedValue as string ?? GitDeployPro.Services.Modem.ModemDriverFactory.HuaweiHiLink;
            cfg.ModemBaseUrl = ModemUrlTextBox?.Text?.Trim() ?? string.Empty;
            cfg.ModemUsername = ModemUserTextBox?.Text?.Trim() ?? string.Empty;
            var pw = ModemPasswordBox?.Password ?? string.Empty;
            if (pw.Length > 0)
            {
                cfg.ModemPassword = EncryptionService.Encrypt(pw);
            }

            cfg.ModemPlanGb = double.TryParse(
                (ModemPlanTextBox?.Text ?? string.Empty).Trim().Replace(',', '.'),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var gb) && gb > 0 ? gb : 0;
            cfg.ModemPollSeconds = int.TryParse(ModemPollTextBox?.Text?.Trim(), out var poll) && poll > 0
                ? Math.Clamp(poll, 15, 3600)
                : 60;
            cfg.ModemAlertThresholds = ModemThresholdsTextBox?.Text?.Trim() ?? string.Empty;
            cfg.ModemAlertTelegram = ModemAlertTelegramCheckBox?.IsChecked == true;
            cfg.ModemAlertToast = ModemAlertToastCheckBox?.IsChecked == true;
            cfg.ModemCountUpload = ModemCountUploadCheckBox?.IsChecked == true;
            cfg.ModemReadSms = ModemReadSmsCheckBox?.IsChecked == true;
            cfg.ModemAutoRebootEnabled = ModemAutoRebootCheckBox?.IsChecked == true;
            cfg.ModemWanFailBeforeReboot = int.TryParse(ModemWanFailsTextBox?.Text?.Trim(), out var fails) && fails > 0
                ? Math.Clamp(fails, 2, 30)
                : 5;
            cfg.ModemAutoRebootMaxPerHour = int.TryParse(ModemRebootHourTextBox?.Text?.Trim(), out var perHour) && perHour > 0
                ? Math.Clamp(perHour, 1, 5)
                : 1;
            cfg.ModemAutoRebootMaxPerDay = int.TryParse(ModemRebootDayTextBox?.Text?.Trim(), out var perDay) && perDay > 0
                ? Math.Clamp(perDay, 1, 12)
                : 3;
        }

        private void ModemSaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistModemFields);
                GitDeployPro.Services.Modem.ModemUsageMonitorService.Instance.StartFromConfig();
                ModemStatusText.Text = Loc.T("modem.saved");
            }
            catch (Exception ex)
            {
                ModemStatusText.Text = ex.Message;
            }
        }

        private void ModemShowSmsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistModemFields);
                GitDeployPro.Services.Modem.ModemUsageMonitorService.Instance.StartFromConfig();
                NavigationService?.Navigate(new ModemSmsPage());
            }
            catch (Exception ex)
            {
                ModemStatusText.Text = ex.Message;
            }
        }

        private async void ModemTestButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistModemFields);
                ModemStatusText.Text = Loc.T("modem.testing");
                var snap = await GitDeployPro.Services.Modem.ModemUsageMonitorService.Instance.PollNowAsync().ConfigureAwait(true);
                if (!snap.HasData || !string.IsNullOrEmpty(snap.Error))
                {
                    ModemStatusText.Text = Loc.T("modem.testFail", snap.Error);
                    return;
                }

                var fmt = GitDeployPro.Services.Modem.ModemUsageMonitorService.FormatBytes;
                ModemStatusText.Text = Loc.T(
                    "modem.testOk",
                    fmt(snap.UsedBytes),
                    snap.PlanBytes > 0 ? fmt(snap.PlanBytes) : "—");
            }
            catch (Exception ex)
            {
                ModemStatusText.Text = ex.Message;
            }
        }

        // ---- Agent API ----

        private void LoadAgentApiSettings(ConfigurationService.GlobalConfig cfg)
        {
            if (AgentEnabledCheck == null)
            {
                return;
            }

            AgentEnabledCheck.IsChecked = cfg.AgentApiEnabled;
            AgentPortBox.Text = (cfg.AgentApiPort > 1024 ? cfg.AgentApiPort : GitDeployPro.Services.AgentApi.AgentApiServer.DefaultPort).ToString();
            RefreshAgentKeys();
            RefreshAgentStatus();
        }

        private void RefreshAgentKeys()
        {
            var keys = GitDeployPro.Services.AgentApi.AgentApiKeyStore.Instance.List();
            AgentKeysList.ItemsSource = null;
            AgentKeysList.ItemsSource = keys;
            AgentNoKeysText.Visibility = keys.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshAgentStatus()
        {
            var server = GitDeployPro.Services.AgentApi.AgentApiServer.Instance;
            var port = server.IsRunning ? server.Port : (int.TryParse(AgentPortBox.Text, out var p) ? p : GitDeployPro.Services.AgentApi.AgentApiServer.DefaultPort);
            AgentStatusText.Text = server.IsRunning
                ? Loc.T("agent.statusOn", port)
                : string.IsNullOrEmpty(server.LastError) ? Loc.T("agent.statusOff") : Loc.T("agent.statusError", server.LastError);

            AgentMcpCommandBox.Text = $"claude mcp add --transport http gitdeploy http://127.0.0.1:{port}/mcp --header \"Authorization: Bearer YOUR_KEY\"";
            AgentCurlBox.Text = $"curl -H \"Authorization: Bearer YOUR_KEY\" http://127.0.0.1:{port}/v1/projects";
        }

        private void AgentSaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var port = int.TryParse(AgentPortBox.Text?.Trim(), out var p) && p is > 1024 and < 65535
                    ? p
                    : GitDeployPro.Services.AgentApi.AgentApiServer.DefaultPort;
                AgentPortBox.Text = port.ToString();
                _configService.UpdateGlobalConfig(c =>
                {
                    c.AgentApiEnabled = AgentEnabledCheck.IsChecked == true;
                    c.AgentApiPort = port;
                });
                GitDeployPro.Services.AgentApi.AgentApiServer.Instance.StartFromConfig();
                RefreshAgentStatus();
            }
            catch (Exception ex)
            {
                AgentStatusText.Text = ex.Message;
            }
        }

        private void AgentDocsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://github.com/rmscms/gitdeploy/blob/main/docs/AGENT_API.md") { UseShellExecute = true });
            }
            catch
            {
            }
        }

        private void AgentCreateKey_Click(object sender, RoutedEventArgs e)
        {
            var scopes = new List<string>();
            if (AgentScopeRead.IsChecked == true) scopes.Add("read");
            if (AgentScopeDeploy.IsChecked == true) scopes.Add("deploy");
            if (AgentScopeUpload.IsChecked == true) scopes.Add("upload");
            if (AgentScopeTerminal.IsChecked == true) scopes.Add("terminal");
            if (scopes.Count == 0)
            {
                AgentStatusText.Text = Loc.T("agent.needScope");
                return;
            }

            var approval = (AgentApprovalCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "ask";
            var projects = (AgentProjectsBox.Text ?? string.Empty).Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var key = GitDeployPro.Services.AgentApi.AgentApiKeyStore.Instance.Create(AgentKeyNameBox.Text, scopes, projects, approval);
            AgentNewKeyBox.Text = key;
            AgentNewKeyPanel.Visibility = Visibility.Visible;
            AgentKeyNameBox.Text = string.Empty;
            RefreshAgentKeys();
        }

        private int CurrentAgentPort()
        {
            var server = GitDeployPro.Services.AgentApi.AgentApiServer.Instance;
            if (server.IsRunning)
            {
                return server.Port;
            }

            return int.TryParse(AgentPortBox.Text?.Trim(), out var p) && p is > 1024 and < 65535
                ? p
                : GitDeployPro.Services.AgentApi.AgentApiServer.DefaultPort;
        }

        /// <summary>Text to paste to an agent: includes the live port so a changed port never confuses it.</summary>
        private string BuildAgentPrompt(string key)
        {
            var port = CurrentAgentPort();
            var url = $"http://127.0.0.1:{port}";
            return string.Join("\n", new[]
            {
                "You can control my GitDeploy Pro desktop app through its local Agent API.",
                "",
                $"Base URL: {url}",
                $"Auth header: Authorization: Bearer {key}",
                $"MCP (preferred): claude mcp add --transport http gitdeploy {url}/mcp --header \"Authorization: Bearer {key}\"",
                $"REST spec: GET {url}/v1/openapi.json   |   Guide: https://github.com/rmscms/gitdeploy/blob/main/docs/AGENT_API.md",
                "",
                "Workflow: list_projects -> get_changes -> deploy (or upload specific paths). deploy/upload/terminal_connect are async jobs: poll get_job until state is done/failed/denied.",
                "A human may have to approve in the app; if a job is 'denied', stop and tell me - never retry in a loop.",
                "Terminal: terminal_connect first (wait for the job), then terminal_run one-line commands, then terminal_close.",
                "If the connection fails the port may have changed - ask me for the current port (GitDeploy -> Settings -> Agent API).",
            });
        }

        private void CopyToClipboardSafe(string text)
        {
            try
            {
                System.Windows.Clipboard.SetText(text);
                AgentStatusText.Text = Loc.T("agent.copied", CurrentAgentPort());
            }
            catch
            {
            }
        }

        private void AgentCopyPrompt_Click(object sender, RoutedEventArgs e) => CopyToClipboardSafe(BuildAgentPrompt("YOUR_KEY"));

        private void AgentCopyPromptWithKey_Click(object sender, RoutedEventArgs e)
        {
            var key = (AgentNewKeyBox.Text ?? string.Empty).Trim();
            CopyToClipboardSafe(BuildAgentPrompt(key.Length > 0 ? key : "YOUR_KEY"));
        }

        private void AgentCopyKey_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Windows.Clipboard.SetText(AgentNewKeyBox.Text);
            }
            catch
            {
            }
        }

        private void AgentRevokeKey_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is GitDeployPro.Services.AgentApi.AgentApiKey key
                && System.Windows.MessageBox.Show(Loc.T("agent.confirmRevoke", key.Name), Loc.T("agent.nav"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            {
                GitDeployPro.Services.AgentApi.AgentApiKeyStore.Instance.Revoke(key.Id);
                AgentNewKeyPanel.Visibility = Visibility.Collapsed;
                RefreshAgentKeys();
            }
        }

        private void VpnSaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistVpnFields);
                VpnKeepAliveService.Instance.ApplyConfigAndRestart();
                ApplyVpnStatusUi(VpnKeepAliveService.Instance.State, Loc.T("vpn.saved"));
            }
            catch (Exception ex)
            {
                ApplyVpnStatusUi(VpnConnectionState.Error, ex.Message);
            }
        }

        private async void VpnConnectButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistVpnFields);
                var profile = _configService.LoadGlobalConfig().VpnProfileName;
                if (string.IsNullOrWhiteSpace(profile))
                {
                    ApplyVpnStatusUi(VpnConnectionState.Error, Loc.T("vpn.needProfile"));
                    return;
                }

                await VpnKeepAliveService.Instance.ConnectNowAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                ApplyVpnStatusUi(VpnConnectionState.Error, ex.Message);
            }
        }

        private async void VpnDisconnectButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistVpnFields);
                await VpnKeepAliveService.Instance.DisconnectNowAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                ApplyVpnStatusUi(VpnConnectionState.Error, ex.Message);
            }
        }

        private async void VpnReconnectButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _configService.UpdateGlobalConfig(PersistVpnFields);
                await VpnKeepAliveService.Instance.ReconnectNowAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                ApplyVpnStatusUi(VpnConnectionState.Error, ex.Message);
            }
        }

        private sealed class AssignedFtpItem
        {
            public AssignedFtpItem(ConnectionProfile profile, bool isDefault)
            {
                Profile = profile;
                IsDefault = isDefault;
            }

            public ConnectionProfile Profile { get; }
            public bool IsDefault { get; }
            public bool CanSetDefault => !IsDefault;
            public string Name => Profile.Name;
            public string Host => Profile.Host;
            public Visibility DefaultBadgeVisibility => IsDefault ? Visibility.Visible : Visibility.Collapsed;
        }

        private sealed class CursorChatProjectVm : System.ComponentModel.INotifyPropertyChanged
        {
            private bool _isSelected;

            public CursorChatProjectVm(GitDeployPro.Services.Cursor.CursorChatProjectRow row)
            {
                WorkspaceId = row.WorkspaceId ?? string.Empty;
                DisplayName = string.IsNullOrWhiteSpace(row.DisplayName) ? "(unknown)" : row.DisplayName;
                ChatCount = row.ChatCount;
                OlderThanDaysCount = row.OlderThanDaysCount;
                NewestLocal = row.NewestUtc.HasValue
                    ? row.NewestUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                    : "—";
                _isSelected = row.IsSelected;
            }

            public string WorkspaceId { get; }
            public string DisplayName { get; }
            public int ChatCount { get; }
            public int OlderThanDaysCount { get; }
            public string NewestLocal { get; }

            public bool IsSelected
            {
                get => _isSelected;
                set
                {
                    if (_isSelected == value)
                    {
                        return;
                    }

                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }

            public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        }
    }
}