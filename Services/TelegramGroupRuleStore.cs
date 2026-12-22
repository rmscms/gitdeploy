using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GitDeployPro.Models;

namespace GitDeployPro.Services
{
    /// <summary>
    /// Persists and resolves generic <see cref="TelegramGroupRule"/> entries from GlobalConfig.
    /// </summary>
    public static class TelegramGroupRuleStore
    {
        public static List<TelegramGroupRule> LoadAll()
        {
            try
            {
                var config = new ConfigurationService().LoadGlobalConfig();
                var list = config.TelegramGroupRules ?? new List<TelegramGroupRule>();
                return list.Select(Clone).ToList();
            }
            catch
            {
                return new List<TelegramGroupRule>();
            }
        }

        public static void SaveAll(IEnumerable<TelegramGroupRule> rules)
        {
            var snapshot = (rules ?? Enumerable.Empty<TelegramGroupRule>())
                .Select(NormalizeAndClone)
                .ToList();
            new ConfigurationService().UpdateGlobalConfig(cfg => cfg.TelegramGroupRules = snapshot);
        }

        public static TelegramGroupRule? FindById(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return LoadAll().FirstOrDefault(r =>
                string.Equals(r.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public static List<TelegramGroupRule> FindByProjectPath(string? projectPath)
        {
            var normalized = NormalizeProjectPath(projectPath);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return new List<TelegramGroupRule>();
            }

            return LoadAll()
                .Where(r => string.Equals(NormalizeProjectPath(r.ProjectPath), normalized, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// Finds the best enabled rule matching (chatId, messageThreadId).
        /// Exact topic match takes precedence over a group-wide rule (MessageThreadId == null).
        /// </summary>
        public static TelegramGroupRule? FindMatchingRule(long chatId, long? messageThreadId)
        {
            if (chatId == 0)
            {
                return null;
            }

            var enabled = LoadAll()
                .Where(r => r.Enabled && r.ChatId == chatId)
                .ToList();
            if (enabled.Count == 0)
            {
                return null;
            }

            if (messageThreadId is > 0)
            {
                var exactTopic = enabled.FirstOrDefault(r => r.MessageThreadId == messageThreadId.Value);
                if (exactTopic != null)
                {
                    return exactTopic;
                }
            }

            return enabled.FirstOrDefault(r => r.MessageThreadId == null || r.MessageThreadId <= 0);
        }

        public static bool IsUserAllowed(TelegramGroupRule rule, long userId)
        {
            if (rule == null || userId == 0)
            {
                return false;
            }

            var raw = (rule.AllowedUserIds ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                // Empty list = allow any member of this configured group.
                return true;
            }

            var parts = raw.Split(new[] { ',', ';', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                if (long.TryParse(part.Trim(), out var allowed) && allowed == userId)
                {
                    return true;
                }
            }

            return false;
        }

        public static string NormalizeProjectPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path.Trim()).TrimEnd('\\', '/');
            }
            catch
            {
                return path.Trim().TrimEnd('\\', '/');
            }
        }

        public static TelegramGroupRule Clone(TelegramGroupRule source)
        {
            if (source == null)
            {
                return new TelegramGroupRule();
            }

            return new TelegramGroupRule
            {
                Id = string.IsNullOrWhiteSpace(source.Id) ? Guid.NewGuid().ToString("N") : source.Id.Trim(),
                Enabled = source.Enabled,
                Title = source.Title ?? string.Empty,
                ChatId = source.ChatId,
                MessageThreadId = source.MessageThreadId is > 0 ? source.MessageThreadId : null,
                ProjectPath = source.ProjectPath ?? string.Empty,
                AllowedUserIds = source.AllowedUserIds ?? string.Empty,
                RoleMode = source.RoleMode,
                ExecutionMode = source.ExecutionMode,
                TriggerMode = source.TriggerMode,
                StatelessPerMessage = source.StatelessPerMessage,
                EngineOverride = source.EngineOverride ?? string.Empty,
                ModelOverride = source.ModelOverride ?? string.Empty,
                SystemPrompt = source.SystemPrompt ?? string.Empty,
                InstructionsFilePath = source.InstructionsFilePath ?? string.Empty,
                ReplyToTriggerMessage = source.ReplyToTriggerMessage,
                SendWorkingNotice = source.SendWorkingNotice,
                AllowCodingCommands = source.AllowCodingCommands,
                WebhookUrl = source.WebhookUrl ?? string.Empty,
                WebhookAuthHeader = string.IsNullOrWhiteSpace(source.WebhookAuthHeader)
                    ? "Authorization"
                    : source.WebhookAuthHeader.Trim(),
                WebhookAuthTokenEncrypted = source.WebhookAuthTokenEncrypted ?? string.Empty,
                WebhookSendAttachment = source.WebhookSendAttachment,
                WebhookStaticFieldsJson = source.WebhookStaticFieldsJson ?? string.Empty,
                WebhookSkipPredicateField = source.WebhookSkipPredicateField ?? string.Empty,
                WebhookSuccessReplyTemplate = source.WebhookSuccessReplyTemplate ?? string.Empty,
                BotTokenOverrideEncrypted = source.BotTokenOverrideEncrypted ?? string.Empty
            };
        }

        private static TelegramGroupRule NormalizeAndClone(TelegramGroupRule source)
        {
            var copy = Clone(source);
            copy.Title = copy.Title.Trim();
            copy.ProjectPath = NormalizeProjectPath(copy.ProjectPath);
            copy.AllowedUserIds = copy.AllowedUserIds.Trim();
            copy.EngineOverride = copy.EngineOverride.Trim().ToLowerInvariant();
            if (copy.EngineOverride is "gemini" or "agy")
            {
                copy.EngineOverride = "google";
            }

            if (copy.EngineOverride is not ("cursor" or "claude" or "google"))
            {
                copy.EngineOverride = string.Empty;
            }

            copy.ModelOverride = copy.ModelOverride.Trim();
            copy.InstructionsFilePath = copy.InstructionsFilePath.Trim();
            copy.WebhookUrl = copy.WebhookUrl.Trim();
            copy.WebhookStaticFieldsJson = copy.WebhookStaticFieldsJson.Trim();
            copy.WebhookSkipPredicateField = copy.WebhookSkipPredicateField.Trim();
            copy.WebhookSuccessReplyTemplate = copy.WebhookSuccessReplyTemplate.Trim();
            return copy;
        }
    }
}
