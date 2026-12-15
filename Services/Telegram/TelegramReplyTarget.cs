using System;

namespace GitDeployPro.Services.Telegram
{
    /// <summary>
    /// Explicit destination for outbound Telegram messages so group/topic replies
    /// never bleed into or read from global LastChatId.
    /// </summary>
    public sealed record TelegramReplyTarget(
        long ChatId,
        long? ReplyToMessageId = null,
        long? MessageThreadId = null,
        bool SuppressDeployKeyboard = false,
        bool IsGroupChat = false)
    {
        public bool IsValid => ChatId != 0;
    }
}
