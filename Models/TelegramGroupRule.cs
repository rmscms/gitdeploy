using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace GitDeployPro.Models
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum TelegramGroupRoleMode
    {
        /// <summary>Operational group: isolated queue/session, no admin/deploy/terminal commands.</summary>
        OpsAgent,
        /// <summary>Coding group pinned to a fixed project path without altering global active project.</summary>
        CodingProject
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum TelegramGroupExecutionMode
    {
        /// <summary>AI runs directly with rule instructions/project tools and replies to the group.</summary>
        AgentDirect,
        /// <summary>AI returns strict JSON only; GitDeployPro validates and posts JSON + file to WebhookUrl.</summary>
        StructuredJsonWebhook
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum TelegramGroupTriggerMode
    {
        /// <summary>Process only messages containing a photo or document.</summary>
        PhotoOrDocumentOnly,
        /// <summary>Process all text, photo, and document messages.</summary>
        AllMessages,
        /// <summary>Process only when @bot is mentioned or the message replies to the bot.</summary>
        MentionOrReplyOnly
    }

    /// <summary>
    /// Generic multi-group / topic routing rule for Telegram Ops or fixed-project chats.
    /// </summary>
    public sealed class TelegramGroupRule
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public bool Enabled { get; set; } = true;
        public string Title { get; set; } = "";

        /// <summary>Telegram group/supergroup chat id (typically negative, e.g. -1001234567890).</summary>
        public long ChatId { get; set; }

        /// <summary>Optional Forum Topic id (message_thread_id). Null matches any topic in the group.</summary>
        public long? MessageThreadId { get; set; }

        /// <summary>Optional fixed project folder path for this rule (independent of global active project).</summary>
        public string ProjectPath { get; set; } = "";

        /// <summary>Comma-separated allowed Telegram user ids for this group. Empty allows any member in this group.</summary>
        public string AllowedUserIds { get; set; } = "";

        public TelegramGroupRoleMode RoleMode { get; set; } = TelegramGroupRoleMode.OpsAgent;
        public TelegramGroupExecutionMode ExecutionMode { get; set; } = TelegramGroupExecutionMode.AgentDirect;
        public TelegramGroupTriggerMode TriggerMode { get; set; } = TelegramGroupTriggerMode.AllMessages;

        /// <summary>When true, every incoming message runs as an independent one-shot turn without --resume.</summary>
        public bool StatelessPerMessage { get; set; } = true;

        /// <summary>Engine override: "" (use global default) | "cursor" | "claude".</summary>
        public string EngineOverride { get; set; } = "";

        /// <summary>Optional model id override for this rule.</summary>
        public string ModelOverride { get; set; } = "";

        /// <summary>Inline instructions / system prompt for this rule.</summary>
        public string SystemPrompt { get; set; } = "";

        /// <summary>Optional path to an instructions .md file (absolute or relative to ProjectPath).</summary>
        public string InstructionsFilePath { get; set; } = "";

        /// <summary>Reply directly to the triggering message in the group.</summary>
        public bool ReplyToTriggerMessage { get; set; } = true;

        /// <summary>Send a short "working..." notice in the group while AI processes the message.</summary>
        public bool SendWorkingNotice { get; set; }

        /// <summary>
        /// When RoleMode is CodingProject, allow global admins in this group to use
        /// Preview, Deploy, Terminal, Status, Plan/Agent, Stop, Model buttons &amp; commands
        /// scoped strictly to this rule's ProjectPath.
        /// </summary>
        public bool AllowCodingCommands { get; set; } = true;

        // --- StructuredJsonWebhook settings ---

        /// <summary>HTTP POST endpoint called by GitDeployPro after validating AI JSON output.</summary>
        public string WebhookUrl { get; set; } = "";

        /// <summary>Header name used for WebhookAuthTokenEncrypted (e.g. Authorization or X-Bot-Token).</summary>
        public string WebhookAuthHeader { get; set; } = "Authorization";

        /// <summary>DPAPI-encrypted auth header value (e.g. "Bearer xxx" or raw token).</summary>
        public string WebhookAuthTokenEncrypted { get; set; } = "";

        /// <summary>When true and a photo/document is attached, POST as multipart/form-data with the file.</summary>
        public bool WebhookSendAttachment { get; set; } = true;

        /// <summary>Optional JSON object of static fields forwarded with every webhook request.</summary>
        public string WebhookStaticFieldsJson { get; set; } = "";

        /// <summary>
        /// Optional boolean field name in AI JSON (e.g. "is_relevant"). When false, webhook is skipped.
        /// </summary>
        public string WebhookSkipPredicateField { get; set; } = "";

        /// <summary>
        /// Optional fallback reply template when webhook returns 2xx without a "reply"/"message" field.
        /// Supports {field} placeholders from AI/response JSON.
        /// </summary>
        public string WebhookSuccessReplyTemplate { get; set; } = "";

        /// <summary>Reserved for future per-rule bot token override (DPAPI-encrypted).</summary>
        public string BotTokenOverrideEncrypted { get; set; } = "";
    }
}
