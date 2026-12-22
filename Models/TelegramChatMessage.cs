using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace GitDeployPro.Models
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum TelegramMessageDirection
    {
        Incoming,
        Outgoing,
        System
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum TelegramMessageStatus
    {
        Received,
        Sent,
        Failed
    }

    public class TelegramChatMessage
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public TelegramMessageDirection Direction { get; set; } = TelegramMessageDirection.Incoming;
        public TelegramMessageStatus Status { get; set; } = TelegramMessageStatus.Received;
        public string Text { get; set; } = "";
        public string PhotoPath { get; set; } = "";
        /// <summary>Local path for an attached document (txt/md/…), separate from PhotoPath.</summary>
        public string AttachmentPath { get; set; } = "";
        public string AttachmentName { get; set; } = "";
        public string TelegramFileId { get; set; } = "";
        public long TelegramMessageId { get; set; }
        public long ChatId { get; set; }
        public long UserId { get; set; }
        public string SenderName { get; set; } = "";
        public DateTime Utc { get; set; } = DateTime.UtcNow;
    }

    public class TelegramThread
    {
        public string ProjectPath { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public DateTime? LastReadUtc { get; set; }
        /// <summary>Legacy / CLI --resume session id.</summary>
        public string CursorSessionId { get; set; } = "";
        /// <summary>Warm ACP session id (not valid for agent -p --resume).</summary>
        public string CursorAcpSessionId { get; set; } = "";
        /// <summary>One-shot CLI --resume session id.</summary>
        public string CursorCliSessionId { get; set; } = "";
        /// <summary>Claude Code --resume session id.</summary>
        public string ClaudeSessionId { get; set; } = "";
        /// <summary>Google Antigravity CLI (agy) --conversation session id.</summary>
        public string GoogleSessionId { get; set; } = "";
        /// <summary>Cursor ACP/CLI mode for this project: agent | plan.</summary>
        public string CursorAgentMode { get; set; } = "agent";
        /// <summary>Absolute path of the latest plan .md for this project (survives app restart).</summary>
        public string LastPlanPath { get; set; } = "";
        /// <summary>Short id → absolute plan path for durable Telegram Get MD / Build buttons.</summary>
        public Dictionary<string, string> PlanCallbackMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Short id → failed turn payload for Telegram Resume after capacity errors.</summary>
        public Dictionary<string, TelegramTurnRetryEntry> TurnRetryMap { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Last turn token usage (Cursor), if reported.</summary>
        public long LastUsageInputTokens { get; set; }
        public long LastUsageOutputTokens { get; set; }
        public long LastUsageCacheReadTokens { get; set; }
        public long LastUsageCacheWriteTokens { get; set; }
        public string LastUsageSource { get; set; } = "";
        public DateTime? LastUsageUtc { get; set; }
        /// <summary>Session totals since last Clear chat (or mode restart).</summary>
        public long SessionUsageInputTokens { get; set; }
        public long SessionUsageOutputTokens { get; set; }
        public long SessionUsageCacheReadTokens { get; set; }
        public long SessionUsageCacheWriteTokens { get; set; }
        /// <summary>Bot-sent Telegram message ids (for wipe), newest last.</summary>
        public List<long> TrackedBotMessageIds { get; set; } = new();
        public List<TelegramChatMessage> Messages { get; set; } = new();
    }

    public class TelegramRuntimeState
    {
        public long LastUpdateId { get; set; }
        public string ActiveProjectPath { get; set; } = "";
        public long LastChatId { get; set; }
    }

    public sealed class TelegramTurnRetryEntry
    {
        public string Text { get; set; } = "";
        public string PhotoPath { get; set; } = "";
        public string ModelAtFailure { get; set; } = "";
        public List<string> AltModels { get; set; } = new();
        public DateTime Utc { get; set; }
    }

    public class TelegramThreadSummary
    {
        public string ProjectPath { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string LastPreview { get; set; } = "";
        public DateTime? LastMessageUtc { get; set; }
        public int UnreadCount { get; set; }
        public bool HasThreadFile { get; set; }
    }

    public sealed class TelegramIncomingUpdate
    {
        public long UpdateId { get; init; }
        public long MessageId { get; init; }
        public long ChatId { get; init; }
        public string ChatType { get; init; } = "";
        public long? MessageThreadId { get; init; }
        public string MediaGroupId { get; init; } = "";
        public long? ReplyToMessageId { get; init; }
        public long? ReplyToUserId { get; init; }
        public bool ReplyToUserIsBot { get; init; }
        public string ReplyToUsername { get; init; } = "";
        public long UserId { get; init; }
        public string UserName { get; init; } = "";
        public string Text { get; init; } = "";
        public string Caption { get; init; } = "";
        public string PhotoFileId { get; init; } = "";
        public string DocumentFileId { get; init; } = "";
        public string DocumentFileName { get; init; } = "";
        public string DocumentMimeType { get; init; } = "";
        public bool IsCallback { get; init; }
        public string CallbackQueryId { get; init; } = "";
        public string CallbackData { get; init; } = "";

        public bool IsGroupChat =>
            string.Equals(ChatType, "group", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ChatType, "supergroup", StringComparison.OrdinalIgnoreCase);

        public bool IsPrivateChat =>
            string.IsNullOrWhiteSpace(ChatType)
            || string.Equals(ChatType, "private", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class TelegramMessageEventArgs : EventArgs
    {
        public string ProjectPath { get; init; } = "";
        public TelegramChatMessage Message { get; init; } = new();
    }
}
