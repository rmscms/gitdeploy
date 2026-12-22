using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using GitDeployPro.Models;
using GitDeployPro.Services;
using GitDeployPro.Windows;

namespace GitDeployPro.Controls
{
    public partial class TelegramGroupRulesPanel : System.Windows.Controls.UserControl
    {
        private readonly ObservableCollection<TelegramGroupRuleRow> _rows = new();

        public TelegramGroupRulesPanel()
        {
            InitializeComponent();
            RulesListView.ItemsSource = _rows;
        }

        public void Reload()
        {
            _rows.Clear();
            foreach (var rule in TelegramGroupRuleStore.LoadAll())
            {
                _rows.Add(new TelegramGroupRuleRow(rule));
            }
        }

        private TelegramGroupRuleRow? SelectedRow()
            => RulesListView.SelectedItem as TelegramGroupRuleRow;

        private void AddButton_Click(object sender, RoutedEventArgs e)
        {
            OpenDialog(existing: null);
        }

        private void EditButton_Click(object sender, RoutedEventArgs e)
        {
            var row = SelectedRow();
            if (row == null)
            {
                return;
            }

            OpenDialog(row.Rule);
        }

        private void RulesListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            var row = SelectedRow();
            if (row != null)
            {
                OpenDialog(row.Rule);
            }
        }

        private void ToggleButton_Click(object sender, RoutedEventArgs e)
        {
            var row = SelectedRow();
            if (row == null)
            {
                return;
            }

            var all = TelegramGroupRuleStore.LoadAll();
            var idx = all.FindIndex(r => string.Equals(r.Id, row.Rule.Id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return;
            }

            all[idx].Enabled = !all[idx].Enabled;
            TelegramGroupRuleStore.SaveAll(all);
            Reload();
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            var row = SelectedRow();
            if (row == null)
            {
                return;
            }

            var confirm = ModernMessageBox.Show(
                $"Delete group rule \"{row.Rule.Title}\"?",
                "Telegram group rules",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                owner: Window.GetWindow(this));
            if (!confirm)
            {
                return;
            }

            var all = TelegramGroupRuleStore.LoadAll();
            var removed = all.RemoveAll(r =>
                string.Equals(r.Id, row.Rule.Id, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return;
            }

            TelegramGroupRuleStore.SaveAll(all);
            Reload();
        }

        private void OpenDialog(TelegramGroupRule? existing)
        {
            var dialog = new TelegramGroupRuleDialog(existing)
            {
                Owner = Window.GetWindow(this)
            };
            if (dialog.ShowDialog() != true || dialog.Result == null)
            {
                return;
            }

            var all = TelegramGroupRuleStore.LoadAll();
            var index = all.FindIndex(r =>
                string.Equals(r.Id, dialog.Result.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                all[index] = dialog.Result;
            }
            else
            {
                all.Add(dialog.Result);
            }

            TelegramGroupRuleStore.SaveAll(all);
            Reload();
        }

        private sealed class TelegramGroupRuleRow
        {
            public TelegramGroupRuleRow(TelegramGroupRule rule)
            {
                Rule = rule;
            }

            public TelegramGroupRule Rule { get; }

            public string StatusLabel => Rule.Enabled ? "Active" : "Off";

            public string Title => string.IsNullOrWhiteSpace(Rule.Title) ? "(untitled)" : Rule.Title;

            public string ChatLabel => Rule.MessageThreadId is > 0
                ? $"{Rule.ChatId} #{Rule.MessageThreadId.Value}"
                : Rule.ChatId.ToString();

            public string ModeLabel
            {
                get
                {
                    if (Rule.RoleMode == TelegramGroupRoleMode.CodingProject)
                    {
                        return "Coding · Pinned";
                    }

                    return Rule.ExecutionMode == TelegramGroupExecutionMode.StructuredJsonWebhook
                        ? "Ops · Webhook"
                        : "Ops · Direct";
                }
            }

            public string EngineLabel
            {
                get
                {
                    if (string.Equals(Rule.EngineOverride, "cursor", StringComparison.OrdinalIgnoreCase))
                    {
                        return "Cursor";
                    }

                    if (string.Equals(Rule.EngineOverride, "claude", StringComparison.OrdinalIgnoreCase))
                    {
                        return "Claude";
                    }

                    if (string.Equals(Rule.EngineOverride, "google", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Rule.EngineOverride, "gemini", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Rule.EngineOverride, "agy", StringComparison.OrdinalIgnoreCase))
                    {
                        return "Google AI";
                    }

                    return "Default";
                }
            }

            public string ProjectLabel
            {
                get
                {
                    if (string.IsNullOrWhiteSpace(Rule.ProjectPath))
                    {
                        return "(isolated)";
                    }

                    try
                    {
                        var name = Path.GetFileName(Rule.ProjectPath.TrimEnd('\\', '/'));
                        return string.IsNullOrWhiteSpace(name) ? Rule.ProjectPath : name;
                    }
                    catch
                    {
                        return Rule.ProjectPath;
                    }
                }
            }
        }
    }
}
