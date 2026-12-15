using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GitDeployPro.Controls;
using GitDeployPro.Models;
using GitDeployPro.Services;
using Newtonsoft.Json.Linq;

namespace GitDeployPro.Windows
{
    public partial class TelegramGroupRuleDialog : MahApps.Metro.Controls.MetroWindow
    {
        private readonly TelegramGroupRule? _existing;
        private string _existingAuthTokenEncrypted = string.Empty;
        private bool _authTokenDirty;

        public TelegramGroupRule? Result { get; private set; }

        public TelegramGroupRuleDialog(TelegramGroupRule? existing = null, TelegramGroupRule? prefill = null)
        {
            InitializeComponent();
            _existing = existing != null ? TelegramGroupRuleStore.Clone(existing) : null;
            Title = _existing == null ? "Add Telegram group rule" : "Edit Telegram group rule";

            var initial = _existing ?? (prefill != null ? TelegramGroupRuleStore.Clone(prefill) : new TelegramGroupRule());
            LoadRule(initial);
            UpdateDynamicVisibility();
            Loaded += (_, _) =>
            {
                if (_existing == null && prefill != null && !string.IsNullOrWhiteSpace(TitleTextBox.Text))
                {
                    ChatIdTextBox.Focus();
                }
                else
                {
                    TitleTextBox.Focus();
                }
            };
        }

        private void LoadRule(TelegramGroupRule rule)
        {
            EnabledCheckBox.IsChecked = rule.Enabled;
            TitleTextBox.Text = rule.Title;
            ChatIdTextBox.Text = rule.ChatId != 0 ? rule.ChatId.ToString() : string.Empty;
            TopicIdTextBox.Text = rule.MessageThreadId is > 0 ? rule.MessageThreadId.Value.ToString() : string.Empty;
            AllowedUsersTextBox.Text = rule.AllowedUserIds;

            SelectComboByTag(RoleModeComboBox, rule.RoleMode.ToString());
            SelectComboByTag(ExecutionModeComboBox, rule.ExecutionMode.ToString());
            SelectComboByTag(TriggerModeComboBox, rule.TriggerMode.ToString());

            StatelessCheckBox.IsChecked = rule.StatelessPerMessage;
            ReplyToTriggerCheckBox.IsChecked = rule.ReplyToTriggerMessage;
            WorkingNoticeCheckBox.IsChecked = rule.SendWorkingNotice;
            AllowCodingCommandsCheckBox.IsChecked = rule.AllowCodingCommands;

            ProjectPathTextBox.Text = rule.ProjectPath;
            SelectComboByTag(EngineOverrideComboBox, rule.EngineOverride ?? string.Empty);
            ModelOverrideTextBox.Text = rule.ModelOverride;

            InstructionsFileTextBox.Text = rule.InstructionsFilePath;
            SystemPromptTextBox.Text = rule.SystemPrompt;
            ApplyAutoPromptDirection(rule.SystemPrompt);

            WebhookUrlTextBox.Text = rule.WebhookUrl;
            WebhookAuthHeaderTextBox.Text = string.IsNullOrWhiteSpace(rule.WebhookAuthHeader)
                ? "Authorization"
                : rule.WebhookAuthHeader;
            _existingAuthTokenEncrypted = rule.WebhookAuthTokenEncrypted ?? string.Empty;
            _authTokenDirty = false;
            WebhookTokenHintText.Text = string.IsNullOrWhiteSpace(_existingAuthTokenEncrypted)
                ? "Optional — e.g. Bearer your-secret-token"
                : "Token saved (leave blank to keep existing, or type a new value to replace).";

            WebhookSendAttachmentCheckBox.IsChecked = rule.WebhookSendAttachment;
            WebhookSkipFieldTextBox.Text = rule.WebhookSkipPredicateField;
            WebhookReplyTemplateTextBox.Text = rule.WebhookSuccessReplyTemplate;
            WebhookStaticJsonTextBox.Text = rule.WebhookStaticFieldsJson;
        }

        private void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded)
            {
                return;
            }

            UpdateDynamicVisibility();
        }

        private void UpdateDynamicVisibility()
        {
            var isOps = string.Equals(GetSelectedTag(RoleModeComboBox), nameof(TelegramGroupRoleMode.OpsAgent), StringComparison.OrdinalIgnoreCase);
            var isWebhook = isOps && string.Equals(GetSelectedTag(ExecutionModeComboBox), nameof(TelegramGroupExecutionMode.StructuredJsonWebhook), StringComparison.OrdinalIgnoreCase);

            ExecutionModeComboBox.IsEnabled = isOps;
            StatelessCheckBox.IsEnabled = isOps;
            WorkingNoticeCheckBox.IsEnabled = isOps;
            AllowCodingCommandsCheckBox.Visibility = isOps ? Visibility.Collapsed : Visibility.Visible;
            OpsInstructionsPanel.Visibility = isOps ? Visibility.Visible : Visibility.Collapsed;
            WebhookSectionBorder.Visibility = isWebhook ? Visibility.Visible : Visibility.Collapsed;
        }

        private void WebhookAuthTokenBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            _authTokenDirty = true;
        }

        private void BrowseProjectButton_Click(object sender, RoutedEventArgs e)
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Select project folder for this Telegram group rule"
            };
            if (!string.IsNullOrWhiteSpace(ProjectPathTextBox.Text) && Directory.Exists(ProjectPathTextBox.Text))
            {
                dialog.SelectedPath = ProjectPathTextBox.Text.Trim();
            }

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                ProjectPathTextBox.Text = dialog.SelectedPath;
            }
        }

        private void BrowseInstructionsButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select instructions markdown file",
                Filter = "Markdown / Rules (*.md;*.mdc;*.txt)|*.md;*.mdc;*.txt|All files (*.*)|*.*"
            };
            if (!string.IsNullOrWhiteSpace(ProjectPathTextBox.Text) && Directory.Exists(ProjectPathTextBox.Text))
            {
                dialog.InitialDirectory = ProjectPathTextBox.Text.Trim();
            }

            if (dialog.ShowDialog(this) == true)
            {
                InstructionsFileTextBox.Text = dialog.FileName;
            }
        }

        private void ToggleDirectionButton_Click(object sender, RoutedEventArgs e)
        {
            var next = SystemPromptTextBox.FlowDirection == System.Windows.FlowDirection.RightToLeft
                ? System.Windows.FlowDirection.LeftToRight
                : System.Windows.FlowDirection.RightToLeft;
            SetPromptDirection(next);
        }

        private void ExpandPromptButton_Click(object sender, RoutedEventArgs e)
        {
            var editor = new MahApps.Metro.Controls.MetroWindow
            {
                Title = string.IsNullOrWhiteSpace(TitleTextBox.Text)
                    ? "Group rules editor"
                    : $"Group rules — {TitleTextBox.Text.Trim()}",
                Width = 860,
                Height = 620,
                MinWidth = 600,
                MinHeight = 420,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.CanResizeWithGrip,
                Owner = this,
                Background = Background,
                Foreground = Foreground,
                WindowTitleBrush = WindowTitleBrush,
                NonActiveWindowTitleBrush = NonActiveWindowTitleBrush
            };

            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var topBar = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 10)
            };
            var dirBtn = new System.Windows.Controls.Button
            {
                Content = "RTL / LTR",
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                Style = (Style)FindResource("App.Button.Ghost")
            };
            var hint = new TextBlock
            {
                Text = "Write clear, short rules in Persian or English.",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
                Foreground = (System.Windows.Media.Brush)FindResource("Text.Muted"),
                FontSize = 11
            };
            topBar.Children.Add(dirBtn);
            topBar.Children.Add(hint);
            Grid.SetRow(topBar, 0);
            root.Children.Add(topBar);

            var box = new System.Windows.Controls.TextBox
            {
                Text = SystemPromptTextBox.Text ?? string.Empty,
                AcceptsReturn = true,
                AcceptsTab = true,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                Padding = new Thickness(12, 10, 12, 10),
                VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FlowDirection = SystemPromptTextBox.FlowDirection,
                Style = (Style)FindResource("App.InputTextBox.Multiline")
            };
            Grid.SetRow(box, 1);
            root.Children.Add(box);

            dirBtn.Click += (_, _) =>
            {
                box.FlowDirection = box.FlowDirection == System.Windows.FlowDirection.RightToLeft
                    ? System.Windows.FlowDirection.LeftToRight
                    : System.Windows.FlowDirection.RightToLeft;
            };

            var bottom = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };
            var applyBtn = new System.Windows.Controls.Button
            {
                Content = "Apply",
                Width = 96,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0),
                Style = (Style)FindResource("App.Button.Primary")
            };
            var cancelBtn = new System.Windows.Controls.Button
            {
                Content = "Cancel",
                Width = 88,
                Height = 32,
                IsCancel = true,
                Style = (Style)FindResource("App.Button.Ghost")
            };
            applyBtn.Click += (_, _) =>
            {
                SystemPromptTextBox.Text = box.Text ?? string.Empty;
                SetPromptDirection(box.FlowDirection);
                editor.DialogResult = true;
                editor.Close();
            };
            cancelBtn.Click += (_, _) =>
            {
                editor.DialogResult = false;
                editor.Close();
            };
            bottom.Children.Add(applyBtn);
            bottom.Children.Add(cancelBtn);
            Grid.SetRow(bottom, 2);
            root.Children.Add(bottom);

            editor.Content = root;
            editor.Loaded += (_, _) => box.Focus();
            editor.ShowDialog();
        }

        private void ApplyAutoPromptDirection(string? text)
        {
            var hasRtl = !string.IsNullOrEmpty(text) && text.Any(ch => ch >= '\u0600' && ch <= '\u06FF');
            SetPromptDirection(hasRtl
                ? System.Windows.FlowDirection.RightToLeft
                : System.Windows.FlowDirection.LeftToRight);
        }

        private void SetPromptDirection(System.Windows.FlowDirection dir)
        {
            SystemPromptTextBox.FlowDirection = dir;
            ToggleDirectionButton.Content = dir == System.Windows.FlowDirection.RightToLeft
                ? "RTL (فارسی)"
                : "LTR (EN)";
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            var title = (TitleTextBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                Warn("Rule title is required.");
                TitleTextBox.Focus();
                return;
            }

            if (!long.TryParse((ChatIdTextBox.Text ?? string.Empty).Trim(), out var chatId) || chatId == 0)
            {
                Warn("Valid numeric Telegram Chat ID is required (use /chatid in the group).");
                ChatIdTextBox.Focus();
                return;
            }

            long? topicId = null;
            var rawTopic = (TopicIdTextBox.Text ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(rawTopic))
            {
                if (!long.TryParse(rawTopic, out var parsedTopic) || parsedTopic <= 0)
                {
                    Warn("Topic ID must be a positive integer or blank.");
                    TopicIdTextBox.Focus();
                    return;
                }

                topicId = parsedTopic;
            }

            var roleMode = Enum.TryParse<TelegramGroupRoleMode>(GetSelectedTag(RoleModeComboBox), out var parsedRole)
                ? parsedRole
                : TelegramGroupRoleMode.OpsAgent;
            var execMode = Enum.TryParse<TelegramGroupExecutionMode>(GetSelectedTag(ExecutionModeComboBox), out var parsedExec)
                ? parsedExec
                : TelegramGroupExecutionMode.AgentDirect;
            var triggerMode = Enum.TryParse<TelegramGroupTriggerMode>(GetSelectedTag(TriggerModeComboBox), out var parsedTrigger)
                ? parsedTrigger
                : TelegramGroupTriggerMode.AllMessages;

            var projectPath = (ProjectPathTextBox.Text ?? string.Empty).Trim();
            if (roleMode == TelegramGroupRoleMode.CodingProject && string.IsNullOrWhiteSpace(projectPath))
            {
                Warn("Project folder is required when Role mode is Coding Project.");
                ProjectPathTextBox.Focus();
                return;
            }

            var webhookUrl = (WebhookUrlTextBox.Text ?? string.Empty).Trim();
            var staticJson = (WebhookStaticJsonTextBox.Text ?? string.Empty).Trim();
            if (roleMode == TelegramGroupRoleMode.OpsAgent && execMode == TelegramGroupExecutionMode.StructuredJsonWebhook)
            {
                if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    Warn("Valid http:// or https:// Webhook URL is required for Structured JSON → Webhook mode.");
                    WebhookUrlTextBox.Focus();
                    return;
                }

                if (!string.IsNullOrWhiteSpace(staticJson))
                {
                    try
                    {
                        JToken.Parse(staticJson);
                    }
                    catch (Exception ex)
                    {
                        Warn($"Static metadata JSON is invalid: {ex.Message}");
                        WebhookStaticJsonTextBox.Focus();
                        return;
                    }
                }
            }

            var encryptedAuth = _existingAuthTokenEncrypted;
            if (_authTokenDirty)
            {
                var plain = (WebhookAuthTokenBox.Password ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    encryptedAuth = EncryptionService.Encrypt(plain);
                }
            }

            Result = new TelegramGroupRule
            {
                Id = _existing?.Id ?? Guid.NewGuid().ToString("N"),
                Enabled = EnabledCheckBox.IsChecked == true,
                Title = title,
                ChatId = chatId,
                MessageThreadId = topicId,
                ProjectPath = TelegramGroupRuleStore.NormalizeProjectPath(projectPath),
                AllowedUserIds = (AllowedUsersTextBox.Text ?? string.Empty).Trim(),
                RoleMode = roleMode,
                ExecutionMode = execMode,
                TriggerMode = triggerMode,
                StatelessPerMessage = StatelessCheckBox.IsChecked == true,
                EngineOverride = GetSelectedTag(EngineOverrideComboBox),
                ModelOverride = (ModelOverrideTextBox.Text ?? string.Empty).Trim(),
                InstructionsFilePath = (InstructionsFileTextBox.Text ?? string.Empty).Trim(),
                SystemPrompt = SystemPromptTextBox.Text ?? string.Empty,
                ReplyToTriggerMessage = ReplyToTriggerCheckBox.IsChecked == true,
                SendWorkingNotice = WorkingNoticeCheckBox.IsChecked == true,
                AllowCodingCommands = AllowCodingCommandsCheckBox.IsChecked == true,
                WebhookUrl = webhookUrl,
                WebhookAuthHeader = string.IsNullOrWhiteSpace(WebhookAuthHeaderTextBox.Text)
                    ? "Authorization"
                    : WebhookAuthHeaderTextBox.Text.Trim(),
                WebhookAuthTokenEncrypted = encryptedAuth,
                WebhookSendAttachment = WebhookSendAttachmentCheckBox.IsChecked == true,
                WebhookSkipPredicateField = (WebhookSkipFieldTextBox.Text ?? string.Empty).Trim(),
                WebhookSuccessReplyTemplate = (WebhookReplyTemplateTextBox.Text ?? string.Empty).Trim(),
                WebhookStaticFieldsJson = staticJson,
                BotTokenOverrideEncrypted = _existing?.BotTokenOverrideEncrypted ?? string.Empty
            };

            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void Warn(string message)
        {
            ModernMessageBox.Show(
                message,
                "Telegram group rule",
                MessageBoxButton.OK,
                MessageBoxImage.Warning,
                owner: this);
        }

        private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
        {
            var match = combo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag?.ToString() ?? string.Empty, tag ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            combo.SelectedItem = match ?? combo.Items.OfType<ComboBoxItem>().FirstOrDefault();
        }

        private static string GetSelectedTag(System.Windows.Controls.ComboBox combo)
            => (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
    }
}
