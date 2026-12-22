using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitDeployPro.Models;
using GitDeployPro.Services.Localization;
using Newtonsoft.Json.Linq;

namespace GitDeployPro.Services.Telegram
{
    public sealed class TelegramRouter
    {
        public const string CallbackProjectPrefix = "p:";
        public const string CallbackMenuProjects = "menu:projects";
        public const string CallbackMenuProjectsSearch = "menu:projects:search";
        public const string CallbackMenuProjectsPagePrefix = "menu:projects:p:";
        public const string CallbackMenuHelp = "menu:help";
        public const string CallbackMenuStatus = "menu:status";
        private const int TelegramProjectsPageSize = 8;
        private static readonly ConcurrentDictionary<long, DateTime> AwaitingProjectSearch =
            new();
        public const string CallbackRestartAsk = "agent:restart:ask";
        public const string CallbackRestartYes = "agent:restart:yes";
        public const string CallbackRestartNo = "agent:restart:no";
        public const string CallbackModelMenu = "agent:model:menu";
        public const string CallbackModelRefresh = "agent:model:refresh";
        public const string CallbackModelPrefix = "agent:model:";
        public const string CallbackModelFamilyPrefix = "agent:mfam:";
        public const string CallbackWorkspaceRoots = "agent:workspace:roots";
        public const string CallbackStopTurn = "agent:stop";
        public const string CallbackEngineMenu = "agent:engine:menu";
        public const string CallbackEngineCursor = "agent:engine:cursor";
        public const string CallbackEngineClaude = "agent:engine:claude";
        public const string CallbackEngineGoogle = "agent:engine:google";
        public const string CallbackTermPrefix = "term:";
        public const string CallbackTermCmdPrefix = "term:cmd:";
        public const string CallbackTermClose = "term:close";
        private const int TrustedTerminalTimeoutSeconds = 180;
        public const string CallbackCursorCache = "cache:menu";
        public const string CallbackCursorCacheSafe = "cache:safe";
        public const string CallbackCursorCacheSafeForce = "cache:safe:force";
        public const string CallbackCursorCacheAgg = "cache:agg";
        public const string CallbackCursorCacheAggForce = "cache:agg:force";

        private readonly TelegramChatStore _store;
        private readonly TelegramBotClient _client;
        private readonly ConfigurationService _config = new();
        private static readonly AsyncLocal<GroupRoutingScope?> ScopedGroupContext = new();

        private sealed record GroupRoutingScope(
            string ProjectPath,
            long? MessageThreadId,
            long? ReplyToMessageId,
            bool AllowCodingCommands);

        public TelegramRouter(TelegramChatStore store, TelegramBotClient client)
        {
            _store = store;
            _client = client;
        }

        public async Task HandleIncomingAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            if (update.ChatId == 0 || update.UserId == 0)
            {
                return;
            }

            var config = _config.LoadGlobalConfig();
            var isGlobalAdmin = IsAllowed(update.UserId, config.TelegramAllowedUserIds);

            // Admin helper command: /chatid works in any group/topic or private chat without mutating LastChatId.
            if (!update.IsCallback && isGlobalAdmin && IsChatIdCommand(update.Text))
            {
                await ReplyChatIdAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            // Route configured group / topic rules BEFORE global user filter and BEFORE SetLastChatId.
            var matchedRule = TelegramGroupRuleStore.FindMatchingRule(update.ChatId, update.MessageThreadId);
            if (matchedRule != null)
            {
                await HandleGroupRuleUpdateAsync(token, update, matchedRule, isGlobalAdmin, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            // Never let unconfigured group/supergroup messages leak into private coding chat or overwrite LastChatId.
            if (update.IsGroupChat)
            {
                return;
            }

            if (!isGlobalAdmin)
            {
                return;
            }

            _store.SetLastChatId(update.ChatId);

            if (update.IsCallback)
            {
                await HandleCallbackAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            var text = (update.Text ?? string.Empty).Trim();
            if (IsTerminalCommand(text))
            {
                await ReplyTerminalFavoritesAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (TelegramSshSessionHub.IsArmed(update.ChatId) && IsTerminalCloseCommand(text))
            {
                await CloseTerminalAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (TelegramSshSessionHub.IsArmed(update.ChatId) && IsLeaveTerminalCommand(text))
            {
                await LeaveTerminalModeAsync(update.ChatId).ConfigureAwait(false);
            }

            if (IsProjectsCommand(text))
            {
                await ReplyProjectsAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsHelpCommand(text) || IsStartCommand(text))
            {
                await ReplyHomeAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsStatusCommand(text))
            {
                await ReplyStatusAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsPlansCommand(text))
            {
                await ReplyPlansAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsPlanModeCommand(text))
            {
                await ReplySetCursorModeAsync(token, update, "plan", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsAgentModeCommand(text))
            {
                await ReplySetCursorModeAsync(token, update, "agent", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsDeployCommand(text))
            {
                await ReplyDeployAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsPreviewCommand(text))
            {
                await ReplyPreviewAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsEngineCommand(text))
            {
                await ReplyEngineMenuAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsClearLocalCommand(text))
            {
                await ReplyClearLocalAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsCursorCacheCommand(text))
            {
                await ReplyCursorCacheAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsWipeTelegramCommand(text))
            {
                await ReplyWipeTelegramAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsRestartAgentCommand(text))
            {
                await ReplyRestartAgentAskAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsStopAgentCommand(text))
            {
                await ReplyStopAgentAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsModelCommand(text) || text.StartsWith("/model", StringComparison.OrdinalIgnoreCase))
            {
                await ReplyModelMenuOrSetAsync(token, update, text, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (text.StartsWith("/project", StringComparison.OrdinalIgnoreCase))
            {
                AwaitingProjectSearch.TryRemove(update.ChatId, out _);
                var name = text["/project".Length..].Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    await ReplyProjectsAsync(token, update, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await SwitchProjectByNameAsync(token, update, name, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (text.StartsWith('/'))
            {
                AwaitingProjectSearch.TryRemove(update.ChatId, out _);
                return;
            }

            if (TryConsumeAwaitingProjectSearch(update.ChatId, out _)
                && !string.IsNullOrWhiteSpace(text))
            {
                await SwitchProjectByNameAsync(token, update, text.Trim(), cancellationToken).ConfigureAwait(false);
                return;
            }

            var body = string.IsNullOrWhiteSpace(text) ? (update.Caption ?? string.Empty).Trim() : text;
            var hasPhoto = !string.IsNullOrWhiteSpace(update.PhotoFileId);
            var hasDocument = !string.IsNullOrWhiteSpace(update.DocumentFileId);
            if (string.IsNullOrWhiteSpace(body) && !hasPhoto && !hasDocument)
            {
                return;
            }

            if (TelegramSshSessionHub.IsArmed(update.ChatId))
            {
                if (!TelegramSshSessionHub.IsOpen(update.ChatId))
                {
                    await ReplyTerminalOfflineAsync(token, update, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (hasPhoto || hasDocument)
                {
                    await SendBotAsync(
                        token,
                        update.ChatId,
                        TelegramMarkup.Html(Loc.T("telegram.termBusyMedia")),
                        TerminalInlineKeyboard(update.ChatId),
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                await RunTerminalCommandAsync(token, update, body, cancellationToken).ConfigureAwait(false);
                return;
            }

            var projectPath = ResolveInboundProjectPath(config);
            var photoPath = string.Empty;
            var attachmentPath = string.Empty;
            var attachmentName = string.Empty;
            var agentText = body;

            if (hasPhoto)
            {
                var dest = Path.Combine(
                    TelegramPaths.MediaFolder(projectPath),
                    $"{update.MessageId}.jpg");
                try
                {
                    photoPath = await _client.DownloadFileAsync(token, update.PhotoFileId, dest, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    photoPath = string.Empty;
                }
            }

            if (hasDocument)
            {
                var fileName = string.IsNullOrWhiteSpace(update.DocumentFileName)
                    ? $"document-{update.MessageId}.bin"
                    : update.DocumentFileName.Trim();
                var isImageDoc = IsAllowedImageDocument(fileName, update.DocumentMimeType);
                var isTextDoc = IsAllowedTextDocument(fileName, update.DocumentMimeType);
                var isBinaryDoc = IsAllowedBinaryDocument(fileName, update.DocumentMimeType);
                if (!isImageDoc && !isTextDoc && !isBinaryDoc)
                {
                    await SendBotAsync(
                        token,
                        update.ChatId,
                        TelegramMarkup.Html(Loc.T("telegram.documentUnsupported")),
                        TelegramDeployCoordinator.BuildReplyKeyboard(projectPath),
                        cancellationToken,
                        projectPath).ConfigureAwait(false);
                    return;
                }

                var safeName = SanitizeFileName(fileName);
                var dest = Path.Combine(
                    TelegramPaths.MediaFolder(projectPath),
                    $"{update.MessageId}-{safeName}");
                try
                {
                    attachmentPath = await _client.DownloadFileAsync(
                            token,
                            update.DocumentFileId,
                            dest,
                            cancellationToken)
                        .ConfigureAwait(false);
                    attachmentName = Path.GetFileName(attachmentPath);

                    if (isImageDoc)
                    {
                        // Send as document = full quality; treat like a photo for the agent/CLI.
                        photoPath = attachmentPath;
                        agentText = body;
                        if (string.IsNullOrWhiteSpace(body))
                        {
                            body = Loc.T("telegram.photoDocument", attachmentName);
                            agentText = string.Empty;
                        }
                    }
                    else if (isTextDoc)
                    {
                        agentText = BuildAgentTextWithDocument(body, attachmentPath, attachmentName);
                        if (string.IsNullOrWhiteSpace(body))
                        {
                            body = Loc.T("telegram.document", attachmentName);
                        }
                    }
                    else
                    {
                        agentText = BuildAgentTextWithBinaryDocument(body, attachmentPath, attachmentName);
                        if (string.IsNullOrWhiteSpace(body))
                        {
                            body = Loc.T("telegram.document", attachmentName);
                        }
                    }
                }
                catch
                {
                    attachmentPath = string.Empty;
                    attachmentName = string.Empty;
                    await SendBotAsync(
                        token,
                        update.ChatId,
                        TelegramMarkup.Html(Loc.T("telegram.documentDownloadFailed")),
                        TelegramDeployCoordinator.BuildReplyKeyboard(projectPath),
                        cancellationToken,
                        projectPath).ConfigureAwait(false);
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(agentText) && string.IsNullOrWhiteSpace(photoPath))
            {
                return;
            }

            var message = new TelegramChatMessage
            {
                Direction = TelegramMessageDirection.Incoming,
                Status = TelegramMessageStatus.Received,
                Text = body,
                PhotoPath = photoPath,
                AttachmentPath = attachmentPath,
                AttachmentName = attachmentName,
                TelegramFileId = !string.IsNullOrWhiteSpace(update.PhotoFileId)
                    ? update.PhotoFileId
                    : (update.DocumentFileId ?? string.Empty),
                TelegramMessageId = update.MessageId,
                ChatId = update.ChatId,
                UserId = update.UserId,
                SenderName = update.UserName ?? string.Empty,
                Utc = DateTime.UtcNow
            };

            _store.Append(projectPath, message);
            TelegramPoller.Instance.RaiseMessage(projectPath, message);
            AgentFacade.EnqueueUserTurn(
                projectPath,
                agentText,
                photoPath,
                new TelegramReplyTarget(update.ChatId));
        }

        private static bool IsChatIdCommand(string? text)
        {
            var trimmed = (text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return false;
            }

            var firstToken = trimmed.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
            if (string.Equals(firstToken, "/chatid", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return firstToken.StartsWith("/chatid@", StringComparison.OrdinalIgnoreCase);
        }

        private async Task ReplyChatIdAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var sb = new StringBuilder();
            sb.AppendLine("🆔 <b>Telegram Chat Info</b>");
            sb.AppendLine($"• <b>Chat ID:</b> <code>{update.ChatId}</code>");
            if (!string.IsNullOrWhiteSpace(update.ChatType))
            {
                sb.AppendLine($"• <b>Chat Type:</b> <code>{System.Net.WebUtility.HtmlEncode(update.ChatType)}</code>");
            }

            if (update.MessageThreadId is > 0)
            {
                sb.AppendLine($"• <b>Topic ID:</b> <code>{update.MessageThreadId.Value}</code>");
            }

            sb.AppendLine($"• <b>Your User ID:</b> <code>{update.UserId}</code>");

            try
            {
                await _client.SendMessageAsync(
                        token,
                        update.ChatId,
                        sb.ToString().TrimEnd(),
                        cancellationToken,
                        replyMarkup: null,
                        parseMode: "HTML",
                        replyToMessageId: update.MessageId > 0 ? update.MessageId : null,
                        messageThreadId: update.MessageThreadId)
                    .ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task HandleGroupRuleUpdateAsync(
            string token,
            TelegramIncomingUpdate update,
            TelegramGroupRule rule,
            bool isGlobalAdmin,
            CancellationToken cancellationToken)
        {
            if (rule.RoleMode == TelegramGroupRoleMode.CodingProject)
            {
                await HandleCodingProjectGroupAsync(token, update, rule, isGlobalAdmin, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            // OpsAgent groups never process admin inline callbacks.
            if (update.IsCallback)
            {
                return;
            }

            if (!TelegramGroupRuleStore.IsUserAllowed(rule, update.UserId))
            {
                return;
            }

            var rawText = (update.Text ?? string.Empty).Trim();
            var caption = (update.Caption ?? string.Empty).Trim();
            var body = string.IsNullOrWhiteSpace(rawText) ? caption : rawText;

            // Ops groups never accept system/admin slash commands (/deploy, /term, /project, /wipe, ...).
            if (rawText.StartsWith('/'))
            {
                return;
            }

            var hasPhoto = !string.IsNullOrWhiteSpace(update.PhotoFileId);
            var hasDocument = !string.IsNullOrWhiteSpace(update.DocumentFileId);
            if (string.IsNullOrWhiteSpace(body) && !hasPhoto && !hasDocument)
            {
                return;
            }

            if (!await MatchesRuleTriggerAsync(token, update, rule, body, hasPhoto, hasDocument, cancellationToken)
                    .ConfigureAwait(false))
            {
                return;
            }

            var mediaFolder = TelegramPaths.RuleMediaFolder(rule.Id);
            var photoPath = string.Empty;
            var attachmentPath = string.Empty;
            var attachmentName = string.Empty;

            if (hasPhoto)
            {
                var dest = Path.Combine(mediaFolder, $"{update.MessageId}.jpg");
                try
                {
                    photoPath = await _client.DownloadFileAsync(token, update.PhotoFileId, dest, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    photoPath = string.Empty;
                }
            }

            if (hasDocument)
            {
                var fileName = string.IsNullOrWhiteSpace(update.DocumentFileName)
                    ? $"document-{update.MessageId}.bin"
                    : update.DocumentFileName.Trim();
                var safeName = SanitizeFileName(fileName);
                var dest = Path.Combine(mediaFolder, $"{update.MessageId}-{safeName}");
                try
                {
                    attachmentPath = await _client.DownloadFileAsync(token, update.DocumentFileId, dest, cancellationToken)
                        .ConfigureAwait(false);
                    attachmentName = Path.GetFileName(attachmentPath);
                    if (IsAllowedImageDocument(fileName, update.DocumentMimeType) && string.IsNullOrWhiteSpace(photoPath))
                    {
                        photoPath = attachmentPath;
                    }
                }
                catch
                {
                    attachmentPath = string.Empty;
                    attachmentName = string.Empty;
                }
            }

            if (string.IsNullOrWhiteSpace(body)
                && string.IsNullOrWhiteSpace(photoPath)
                && string.IsNullOrWhiteSpace(attachmentPath))
            {
                return;
            }

            TelegramGroupOpsRunner.Instance.Enqueue(
                rule,
                token,
                update,
                body,
                photoPath,
                attachmentPath,
                attachmentName);
        }

        private async Task HandleCodingProjectGroupAsync(
            string token,
            TelegramIncomingUpdate update,
            TelegramGroupRule rule,
            bool isGlobalAdmin,
            CancellationToken cancellationToken)
        {
            if (!TelegramGroupRuleStore.IsUserAllowed(rule, update.UserId))
            {
                return;
            }

            var projectPath = (rule.ProjectPath ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            {
                return;
            }

            var canUseCodingCommands = rule.AllowCodingCommands && isGlobalAdmin;
            var threadId = update.MessageThreadId is > 0 ? update.MessageThreadId : rule.MessageThreadId;
            var replyToId = rule.ReplyToTriggerMessage && update.MessageId > 0 ? update.MessageId : (long?)null;

            var previousScope = ScopedGroupContext.Value;
            ScopedGroupContext.Value = new GroupRoutingScope(
                projectPath,
                threadId,
                replyToId,
                canUseCodingCommands);
            try
            {
                if (update.IsCallback)
                {
                    if (!canUseCodingCommands)
                    {
                        return;
                    }

                    // Keep pinned group locked to its project (block global project switcher callbacks).
                    var data = update.CallbackData ?? string.Empty;
                    if (data.StartsWith(CallbackProjectPrefix, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(data, CallbackMenuProjects, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(data, CallbackMenuProjectsSearch, StringComparison.OrdinalIgnoreCase)
                        || data.StartsWith(CallbackMenuProjectsPagePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, "Pinned project group.", cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    await HandleCallbackAsync(token, update, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var text = (update.Text ?? string.Empty).Trim();
                if (canUseCodingCommands)
                {
                    if (IsTerminalCommand(text))
                    {
                        await ReplyTerminalFavoritesAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (TelegramSshSessionHub.IsArmed(update.ChatId) && IsTerminalCloseCommand(text))
                    {
                        await CloseTerminalAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (TelegramSshSessionHub.IsArmed(update.ChatId) && IsLeaveTerminalCommand(text))
                    {
                        await LeaveTerminalModeAsync(update.ChatId).ConfigureAwait(false);
                    }

                    if (IsHelpCommand(text) || IsStartCommand(text))
                    {
                        await ReplyHomeAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsStatusCommand(text))
                    {
                        await ReplyStatusAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsPlansCommand(text))
                    {
                        await ReplyPlansAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsPlanModeCommand(text))
                    {
                        await ReplySetCursorModeAsync(token, update, "plan", cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsAgentModeCommand(text))
                    {
                        await ReplySetCursorModeAsync(token, update, "agent", cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsDeployCommand(text))
                    {
                        await ReplyDeployAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsPreviewCommand(text))
                    {
                        await ReplyPreviewAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsEngineCommand(text))
                    {
                        await ReplyEngineMenuAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsClearLocalCommand(text))
                    {
                        await ReplyClearLocalAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsRestartAgentCommand(text))
                    {
                        await ReplyRestartAgentAskAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsStopAgentCommand(text))
                    {
                        await ReplyStopAgentAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (IsModelCommand(text) || text.StartsWith("/model", StringComparison.OrdinalIgnoreCase))
                    {
                        await ReplyModelMenuOrSetAsync(token, update, text, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (text.StartsWith('/'))
                    {
                        return;
                    }
                }
                else if (text.StartsWith('/'))
                {
                    return;
                }

                var body = string.IsNullOrWhiteSpace(text) ? (update.Caption ?? string.Empty).Trim() : text;
                var hasPhoto = !string.IsNullOrWhiteSpace(update.PhotoFileId);
                var hasDocument = !string.IsNullOrWhiteSpace(update.DocumentFileId);
                if (string.IsNullOrWhiteSpace(body) && !hasPhoto && !hasDocument)
                {
                    return;
                }

                if (canUseCodingCommands && TelegramSshSessionHub.IsArmed(update.ChatId))
                {
                    if (!TelegramSshSessionHub.IsOpen(update.ChatId))
                    {
                        await ReplyTerminalOfflineAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (hasPhoto || hasDocument)
                    {
                        await SendBotAsync(
                            token,
                            update.ChatId,
                            TelegramMarkup.Html(Loc.T("telegram.termBusyMedia")),
                            TerminalInlineKeyboard(update.ChatId),
                            cancellationToken,
                            projectPath).ConfigureAwait(false);
                        return;
                    }

                    await RunTerminalCommandAsync(token, update, body, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (!await MatchesRuleTriggerAsync(token, update, rule, body, hasPhoto, hasDocument, cancellationToken)
                        .ConfigureAwait(false))
                {
                    return;
                }

                var mediaFolder = TelegramPaths.MediaFolder(projectPath);
                var photoPath = string.Empty;
                var attachmentPath = string.Empty;
                var attachmentName = string.Empty;
                var agentText = body;

                if (hasPhoto)
                {
                    var dest = Path.Combine(mediaFolder, $"{update.MessageId}.jpg");
                    try
                    {
                        photoPath = await _client.DownloadFileAsync(token, update.PhotoFileId, dest, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        photoPath = string.Empty;
                    }
                }

                if (hasDocument)
                {
                    var fileName = string.IsNullOrWhiteSpace(update.DocumentFileName)
                        ? $"document-{update.MessageId}.bin"
                        : update.DocumentFileName.Trim();
                    var safeName = SanitizeFileName(fileName);
                    var dest = Path.Combine(mediaFolder, $"{update.MessageId}-{safeName}");
                    try
                    {
                        attachmentPath = await _client.DownloadFileAsync(token, update.DocumentFileId, dest, cancellationToken)
                            .ConfigureAwait(false);
                        attachmentName = Path.GetFileName(attachmentPath);
                        if (IsAllowedImageDocument(fileName, update.DocumentMimeType))
                        {
                            photoPath = attachmentPath;
                        }
                        else if (IsAllowedTextDocument(attachmentName, update.DocumentMimeType))
                        {
                            agentText = BuildAgentTextWithDocument(body, attachmentPath, attachmentName);
                        }
                        else
                        {
                            agentText = BuildAgentTextWithBinaryDocument(body, attachmentPath, attachmentName);
                        }
                    }
                    catch
                    {
                        attachmentPath = string.Empty;
                        attachmentName = string.Empty;
                    }
                }

                if (string.IsNullOrWhiteSpace(agentText) && string.IsNullOrWhiteSpace(photoPath))
                {
                    return;
                }

                var message = new TelegramChatMessage
                {
                    Direction = TelegramMessageDirection.Incoming,
                    Status = TelegramMessageStatus.Received,
                    Text = body,
                    PhotoPath = photoPath,
                    AttachmentPath = attachmentPath,
                    AttachmentName = attachmentName,
                    TelegramFileId = !string.IsNullOrWhiteSpace(update.PhotoFileId)
                        ? update.PhotoFileId
                        : (update.DocumentFileId ?? string.Empty),
                    TelegramMessageId = update.MessageId,
                    ChatId = update.ChatId,
                    UserId = update.UserId,
                    SenderName = update.UserName ?? string.Empty,
                    Utc = DateTime.UtcNow
                };

                _store.Append(projectPath, message);
                TelegramPoller.Instance.RaiseMessage(projectPath, message);

                var replyTarget = new TelegramReplyTarget(
                    update.ChatId,
                    replyToId,
                    threadId,
                    SuppressDeployKeyboard: !canUseCodingCommands,
                    IsGroupChat: true);

                var ov = (rule.EngineOverride ?? string.Empty).Trim();
                if (string.Equals(ov, "cursor", StringComparison.OrdinalIgnoreCase))
                {
                    AgentFacade.EnqueueUserTurnForEngine(AgentEngineKind.Cursor, projectPath, agentText, photoPath, replyTarget);
                }
                else if (string.Equals(ov, "claude", StringComparison.OrdinalIgnoreCase))
                {
                    AgentFacade.EnqueueUserTurnForEngine(AgentEngineKind.Claude, projectPath, agentText, photoPath, replyTarget);
                }
                else if (string.Equals(ov, "google", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(ov, "gemini", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(ov, "agy", StringComparison.OrdinalIgnoreCase))
                {
                    AgentFacade.EnqueueUserTurnForEngine(AgentEngineKind.Google, projectPath, agentText, photoPath, replyTarget);
                }
                else
                {
                    AgentFacade.EnqueueUserTurn(projectPath, agentText, photoPath, replyTarget);
                }
            }
            finally
            {
                ScopedGroupContext.Value = previousScope;
            }
        }

        private async Task<bool> MatchesRuleTriggerAsync(
            string token,
            TelegramIncomingUpdate update,
            TelegramGroupRule rule,
            string body,
            bool hasPhoto,
            bool hasDocument,
            CancellationToken cancellationToken)
        {
            switch (rule.TriggerMode)
            {
                case TelegramGroupTriggerMode.PhotoOrDocumentOnly:
                    return hasPhoto || hasDocument;

                case TelegramGroupTriggerMode.MentionOrReplyOnly:
                    var botUsername = await _client.GetBotUsernameAsync(token, cancellationToken).ConfigureAwait(false);
                    if (update.ReplyToUserIsBot)
                    {
                        if (string.IsNullOrWhiteSpace(botUsername)
                            || string.Equals(update.ReplyToUsername, botUsername, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(botUsername)
                        && !string.IsNullOrWhiteSpace(body)
                        && body.Contains("@" + botUsername, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    return false;

                case TelegramGroupTriggerMode.AllMessages:
                default:
                    return true;
            }
        }

        private static bool IsAllowedTextDocument(string fileName, string? mimeType)
        {
            var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
            if (ext is ".txt" or ".md" or ".markdown" or ".mdc")
            {
                return true;
            }

            var mime = (mimeType ?? string.Empty).Trim().ToLowerInvariant();
            if (mime is "text/plain" or "text/markdown" or "text/x-markdown" or "application/markdown")
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// ZIP/PDF and similar binaries: download locally and let the agent inspect via tools.
        /// </summary>
        private static bool IsAllowedBinaryDocument(string fileName, string? mimeType)
        {
            var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
            if (ext is ".zip" or ".pdf")
            {
                return true;
            }

            var mime = (mimeType ?? string.Empty).Trim().ToLowerInvariant();
            return mime is "application/zip"
                or "application/x-zip-compressed"
                or "application/pdf";
        }

        /// <summary>
        /// Image sent as Telegram "document" (uncompressed) so quality is preserved.
        /// </summary>
        private static bool IsAllowedImageDocument(string fileName, string? mimeType)
        {
            var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".tif" or ".tiff")
            {
                return true;
            }

            var mime = (mimeType ?? string.Empty).Trim().ToLowerInvariant();
            return mime.StartsWith("image/", StringComparison.Ordinal);
        }

        private static string SanitizeFileName(string fileName)
        {
            var name = Path.GetFileName(fileName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                return "document.txt";
            }

            foreach (var c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }

            return name.Length <= 120 ? name : name[..120];
        }

        private static string BuildAgentTextWithDocument(string captionOrText, string filePath, string displayName)
        {
            const int maxChars = 120_000;
            var sb = new StringBuilder();
            var intro = (captionOrText ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(intro))
            {
                sb.AppendLine(intro);
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine($"User attached a text file ({displayName}). Read it and follow the request inside (or report briefly).");
                sb.AppendLine();
            }

            sb.AppendLine($"--- Attached file: {displayName} ---");
            try
            {
                var content = File.ReadAllText(filePath, Encoding.UTF8);
                if (content.Length > maxChars)
                {
                    sb.AppendLine(content[..maxChars]);
                    sb.AppendLine();
                    sb.AppendLine($"--- truncated after {maxChars} characters ---");
                }
                else
                {
                    sb.AppendLine(content);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"(Could not read attached file: {ex.Message})");
                sb.AppendLine($"File path on disk: {filePath}");
            }

            sb.AppendLine("--- end attached file ---");
            sb.AppendLine($"Local copy: {filePath}");
            return sb.ToString().Trim();
        }

        private static string BuildAgentTextWithBinaryDocument(string captionOrText, string filePath, string displayName)
        {
            var sb = new StringBuilder();
            var intro = (captionOrText ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(intro))
            {
                sb.AppendLine(intro);
                sb.AppendLine();
            }

            var ext = Path.GetExtension(displayName ?? filePath).ToLowerInvariant();
            var isZip = ext is ".zip";
            var isPdf = ext is ".pdf";

            if (isZip)
            {
                sb.AppendLine($"User attached a ZIP archive ({displayName}). Extract or inspect it with your tools, then follow the request.");
            }
            else if (isPdf)
            {
                sb.AppendLine($"User attached a PDF ({displayName}). Read or extract its text with your tools, then follow the request.");
            }
            else
            {
                sb.AppendLine($"User attached a binary file ({displayName}). Open or inspect it with your tools, then follow the request.");
            }

            sb.AppendLine();
            sb.AppendLine($"--- Attached file: {displayName} ---");
            sb.AppendLine($"Local copy: {filePath}");

            try
            {
                var info = new FileInfo(filePath);
                if (info.Exists)
                {
                    sb.AppendLine($"Size: {info.Length} bytes");
                }
            }
            catch
            {
                // ignore size probe failures
            }

            if (isZip)
            {
                AppendZipEntryListing(sb, filePath);
            }

            sb.AppendLine("--- end attached file ---");
            sb.AppendLine("Use shell/tools on the local path above; do not ask the user to re-upload.");
            return sb.ToString().Trim();
        }

        private static void AppendZipEntryListing(StringBuilder sb, string zipPath)
        {
            const int maxEntries = 200;
            try
            {
                using var archive = ZipFile.OpenRead(zipPath);
                var entries = archive.Entries;
                sb.AppendLine($"ZIP entries ({Math.Min(entries.Count, maxEntries)} shown):");
                var count = 0;
                foreach (var entry in entries)
                {
                    if (count >= maxEntries)
                    {
                        sb.AppendLine($"... and {entries.Count - maxEntries} more entries");
                        break;
                    }

                    var name = string.IsNullOrWhiteSpace(entry.FullName) ? "(empty)" : entry.FullName;
                    sb.AppendLine($"  - {name} ({entry.Length} bytes)");
                    count++;
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"(Could not list ZIP contents: {ex.Message})");
            }
        }

        private async Task HandleCallbackAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var data = (update.CallbackData ?? string.Empty).Trim();
            try
            {
                if (CursorAskQuestionBroker.Instance.TryAnswer(data, out var askAck))
                {
                    await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, askAck, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (TelegramTurnRetryBroker.Instance.IsRetryCallback(data))
                {
                    var (handled, ack) = await TelegramTurnRetryBroker.Instance
                        .TryHandleAsync(token, update.ChatId, data, cancellationToken)
                        .ConfigureAwait(false);
                    if (handled)
                    {
                        await _client.AnswerCallbackQueryAsync(
                                token,
                                update.CallbackQueryId,
                                ack,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    return;
                }

                if (TelegramPlanMdBroker.Instance.IsPlanMdCallback(data))
                {
                    var (handled, ack) = await TelegramPlanMdBroker.Instance
                        .TryHandleAsync(token, update.ChatId, data, update.Text, cancellationToken)
                        .ConfigureAwait(false);
                    if (handled)
                    {
                        await _client.AnswerCallbackQueryAsync(
                                token,
                                update.CallbackQueryId,
                                ack,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    return;
                }

                if (TelegramPlanMdBroker.Instance.IsBuildCallback(data))
                {
                    var (handled, ack) = await TelegramPlanMdBroker.Instance
                        .TryHandleBuildAsync(token, update.ChatId, data, update.Text, cancellationToken)
                        .ConfigureAwait(false);
                    if (handled)
                    {
                        await _client.AnswerCallbackQueryAsync(
                                token,
                                update.CallbackQueryId,
                                ack,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    return;
                }

                if (TelegramPlanMdBroker.Instance.IsDeleteCallback(data))
                {
                    var (handled, ack) = await TelegramPlanMdBroker.Instance
                        .TryHandleDeleteAsync(token, update.ChatId, data, cancellationToken)
                        .ConfigureAwait(false);
                    if (handled)
                    {
                        await _client.AnswerCallbackQueryAsync(
                                token,
                                update.CallbackQueryId,
                                ack,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    return;
                }

                if (string.Equals(data, CallbackCursorCache, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackCursorCacheSafe, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackCursorCacheSafeForce, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackCursorCacheAgg, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackCursorCacheAggForce, StringComparison.OrdinalIgnoreCase))
                {
                    await HandleCursorCacheCallbackAsync(token, update, data, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (string.Equals(data, CallbackMenuProjects, StringComparison.OrdinalIgnoreCase))
                {
                    await ReplyProjectsAsync(token, update, cancellationToken).ConfigureAwait(false);
                    await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (string.Equals(data, CallbackMenuProjectsSearch, StringComparison.OrdinalIgnoreCase))
                {
                    AwaitingProjectSearch[update.ChatId] = DateTime.UtcNow;
                    await SendBotAsync(
                        token,
                        update.ChatId,
                        TelegramMarkup.Html(Loc.T("telegram.projectsSearchPrompt")),
                        null,
                        cancellationToken).ConfigureAwait(false);
                    await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (data.StartsWith(CallbackMenuProjectsPagePrefix, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(data[CallbackMenuProjectsPagePrefix.Length..], out var page)
                    && page >= 0)
                {
                    await ReplyProjectsAsync(token, update, cancellationToken, page).ConfigureAwait(false);
                    await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (string.Equals(data, CallbackMenuHelp, StringComparison.OrdinalIgnoreCase))
                {
                    await ReplyHomeAsync(token, update, cancellationToken).ConfigureAwait(false);
                    await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (data.StartsWith(CallbackTermPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    await HandleTerminalCallbackAsync(token, update, data, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (string.Equals(data, CallbackMenuStatus, StringComparison.OrdinalIgnoreCase))
                {
                    await ReplyStatusAsync(token, update, cancellationToken).ConfigureAwait(false);
                    await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (string.Equals(data, CallbackRestartAsk, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackRestartYes, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackRestartNo, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackModelMenu, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackModelRefresh, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackWorkspaceRoots, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackStopTurn, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackEngineMenu, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackEngineCursor, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackEngineClaude, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(data, CallbackEngineGoogle, StringComparison.OrdinalIgnoreCase)
                    || data.StartsWith(CallbackModelFamilyPrefix, StringComparison.OrdinalIgnoreCase)
                    || data.StartsWith(CallbackModelPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    await HandleAgentCallbackAsync(token, update, data, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (data.StartsWith(CallbackProjectPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var key = data[CallbackProjectPrefix.Length..];
                    if (!TryResolveProjectByKey(key, out var path))
                    {
                        await _client.AnswerCallbackQueryAsync(
                            token,
                            update.CallbackQueryId,
                            Loc.T("telegram.projectNotFound", key),
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    AwaitingProjectSearch.TryRemove(update.ChatId, out _);
                    await SwitchToProjectAsync(token, update, path, cancellationToken)
                        .ConfigureAwait(false);
                    await _client.AnswerCallbackQueryAsync(
                        token,
                        update.CallbackQueryId,
                        Loc.T("telegram.projectSwitched", TelegramPaths.DisplayName(path)),
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private async Task ReplyHomeAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);
            var name = TelegramPaths.DisplayName(active);
            var pending = await TelegramDeployCoordinator.GetPendingChangeCountAsync(active).ConfigureAwait(false);
            var pendingLine = pending > 0
                ? "\n" + TelegramMarkup.Html(Loc.T("telegram.deployReadyHint", pending))
                : string.Empty;
            var kindLine = "\n" + TelegramMarkup.Html(Loc.T(
                "telegram.projectKindActive",
                TelegramProjectProfile.GetKindLabel(active)));
            var html =
                $"<b>{TelegramMarkup.Html(Loc.T("telegram.homeTitle"))}</b>\n" +
                $"{TelegramMarkup.Html(Loc.T("telegram.homeActive"))} <code>{TelegramMarkup.Html(name)}</code>" +
                kindLine +
                pendingLine + "\n\n" +
                TelegramMarkup.Html(Loc.T("telegram.homeBody"));

            await SendBotAsync(
                token,
                update.ChatId,
                html,
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyPlansAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);
            if (!TelegramPaths.IsUnassigned(active) && Directory.Exists(active))
            {
                CursorPlanFileWriter.EnsurePlansDirectory(active);
            }

            var plans = CursorPlanCatalog.List(active);
            var latest = CursorPlanCatalog.GetLatest(active);

            if (plans.Count == 0)
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.plansEmpty")),
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            var sb = new System.Text.StringBuilder();
            sb.Append("<b>").Append(TelegramMarkup.Html(Loc.T("telegram.plansTitle"))).Append("</b>\n");
            sb.Append(TelegramMarkup.Html(Loc.T("telegram.homeActive"))).Append(" <code>")
                .Append(TelegramMarkup.Html(TelegramPaths.DisplayName(active))).Append("</code>\n\n");

            var rows = new System.Collections.Generic.List<(string Text, string Data)[]>();
            rows.Add(new[]
            {
                (Loc.T("telegram.kbGetPlanMd"), TelegramPlanMdBroker.CallbackPrefix + TelegramPlanMdBroker.LastToken),
                (Loc.T("telegram.kbBuildPlan"), TelegramPlanMdBroker.CallbackBuildPrefix + TelegramPlanMdBroker.LastToken)
            });
            rows.Add(new[]
            {
                (Loc.T("telegram.kbDeleteAllPlans"), TelegramPlanMdBroker.CallbackDeletePrefix + "all")
            });

            for (var i = 0; i < plans.Count && i < 10; i++)
            {
                var path = plans[i];
                var name = Path.GetFileName(path);
                var isLatest = !string.IsNullOrWhiteSpace(latest)
                               && string.Equals(path, latest, StringComparison.OrdinalIgnoreCase);
                var mark = isLatest ? "⭐ " : "• ";
                var when = File.GetLastWriteTime(path).ToString("MM-dd HH:mm");
                sb.Append(mark)
                    .Append("<code>").Append(TelegramMarkup.Html(name)).Append("</code>")
                    .Append(" — ").Append(TelegramMarkup.Html(when))
                    .Append('\n');

                var shortName = name.Length > 22 ? name[..19] + "…" : name;
                rows.Add(new[]
                {
                    ("📄 " + shortName, TelegramPlanMdBroker.CallbackPrefix + "i:" + i),
                    ("🚀", TelegramPlanMdBroker.CallbackBuildPrefix + "i:" + i),
                    ("🗑", TelegramPlanMdBroker.CallbackDeletePrefix + "i:" + i)
                });
            }

            await SendBotAsync(
                token,
                update.ChatId,
                sb.ToString().TrimEnd(),
                TelegramMarkup.Inline(rows.ToArray()),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyStatusAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);
            var engine = AgentFacade.GetActiveEngine();
            var status = AgentFacade.GetAgentStatus(active);
            var pending = await TelegramDeployCoordinator.GetPendingChangeCountAsync(active).ConfigureAwait(false);
            var workspace = CursorWorkspaceRoots.GetRoots(active);

            var stateLabel = !status.Enabled
                ? "🔴 " + Loc.T("telegram.statusDisabled")
                : status.TurnBusy
                    ? "🟡 " + Loc.T("telegram.statusBusy")
                    : status.DaemonAlive
                        ? "🟢 " + Loc.T("telegram.statusAlive")
                        : "🔴 " + Loc.T("telegram.statusDead");

            var lines = new List<string>
            {
                $"<b>📊 {TelegramMarkup.Html(Loc.T("telegram.statusTitle"))}</b>",
                $"{TelegramMarkup.Html(Loc.T("telegram.homeActive"))} <code>{TelegramMarkup.Html(TelegramPaths.DisplayName(active))}</code>",
                $"{TelegramMarkup.Html(Loc.T("telegram.engineActive", AgentFacade.DisplayName(engine)))} · {stateLabel}",
                $"{TelegramMarkup.Html(Loc.T("telegram.statusModel"))}: <code>{TelegramMarkup.Html(status.Model)}</code>"
            };

            if (engine == AgentEngineKind.Cursor && !string.IsNullOrWhiteSpace(status.AgentMode))
            {
                lines.Add($"{TelegramMarkup.Html(Loc.T("telegram.statusMode"))}: <code>{TelegramMarkup.Html(status.AgentMode)}</code>");
            }

            if (status.QueueDepth > 0)
            {
                lines.Add($"{TelegramMarkup.Html(Loc.T("telegram.statusQueue"))}: {status.QueueDepth}");
            }

            if (status.LastActivityUtc.HasValue)
            {
                lines.Add($"{TelegramMarkup.Html(Loc.T("telegram.statusLast"))}: {TelegramMarkup.Html(status.LastActivityUtc.Value.ToLocalTime().ToString("HH:mm:ss"))}");
            }

            // Engine-specific live plan/quota usage
            if (engine == AgentEngineKind.Google)
            {
                var googleUsage = await GoogleAccountUsageService.GetAsync(cancellationToken).ConfigureAwait(false);
                lines.Add(string.Empty);
                lines.Add(FormatGoogleUsageHtml(googleUsage));
            }
            else if (engine == AgentEngineKind.Cursor)
            {
                var cursorUsage = await CursorAccountUsageService.GetAsync(cancellationToken).ConfigureAwait(false);
                lines.Add(string.Empty);
                lines.Add(FormatAccountUsageHtml(cursorUsage));
            }

            // Show turn/session tokens only when actually available
            var tokenLine = FormatCompactUsageStatusHtml(status);
            if (!string.IsNullOrWhiteSpace(tokenLine))
            {
                lines.Add(tokenLine);
            }

            // Show Cursor disk info only when Cursor is active
            if (engine == AgentEngineKind.Cursor)
            {
                lines.Add(FormatCursorDiskStatusHtml());
            }

            if (workspace.HasMultiRoot)
            {
                lines.Add(
                    $"{TelegramMarkup.Html(Loc.T("telegram.statusWorkspace"))}: " +
                    TelegramMarkup.Html(Loc.T("telegram.statusWorkspaceFolders", workspace.Extras.Count)));
            }

            if (pending > 0)
            {
                lines.Add(TelegramMarkup.Html(Loc.T("telegram.deployReadyHint", pending)));
            }

            var html = string.Join("\n", lines);

            var inlineRows = new List<(string Text, string Data)[]>
            {
                new[]
                {
                    (Loc.T("telegram.btnRestartAgent"), CallbackRestartAsk),
                    (Loc.T("telegram.btnModel"), CallbackModelMenu)
                },
                new[]
                {
                    (Loc.T("telegram.btnEngine"), CallbackEngineMenu)
                }
            };
            if (status.TurnBusy)
            {
                inlineRows.Add(new[]
                {
                    (Loc.T("telegram.btnStopAgent"), CallbackStopTurn)
                });
            }

            if (workspace.HasMultiRoot)
            {
                inlineRows.Add(new[]
                {
                    (Loc.T("telegram.btnWorkspaceRoots"), CallbackWorkspaceRoots)
                });
            }

            await SendBotAsync(
                token,
                update.ChatId,
                html,
                TelegramMarkup.Inline(inlineRows.ToArray()),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyWorkspaceRootsAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            var workspace = CursorWorkspaceRoots.GetRoots(active);
            if (!workspace.HasMultiRoot)
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.workspace.noExtras")),
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            var lines = new List<string>
            {
                $"<b>{TelegramMarkup.Html(Loc.T("telegram.workspace.pathsTitle"))}</b>",
                $"{TelegramMarkup.Html(Loc.T("telegram.workspace.primaryLabel"))}: <code>{TelegramMarkup.Html(workspace.Primary)}</code>"
            };
            for (var i = 0; i < workspace.Extras.Count; i++)
            {
                lines.Add($"{i + 1}. <code>{TelegramMarkup.Html(workspace.Extras[i])}</code>");
            }

            await SendBotAsync(
                token,
                update.ChatId,
                string.Join("\n", lines),
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyStopAgentAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            var status = AgentFacade.GetAgentStatus(active);
            if (!status.TurnBusy && status.QueueDepth <= 0)
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.agentNotBusy")),
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            var stopped = AgentFacade.StopTurn(active);
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(
                    stopped
                        ? Loc.T("telegram.agentStopped")
                        : Loc.T("telegram.agentNotBusy")),
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyRestartAgentAskAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.restartConfirm")),
                TelegramMarkup.Inline(
                    new[]
                    {
                        (Loc.T("telegram.restartYes"), CallbackRestartYes),
                        (Loc.T("telegram.restartNo"), CallbackRestartNo)
                    }),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyModelMenuOrSetAsync(
            string token,
            TelegramIncomingUpdate update,
            string text,
            CancellationToken cancellationToken)
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            if (text.StartsWith("/model", StringComparison.OrdinalIgnoreCase))
            {
                var arg = text["/model".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    if (string.Equals(arg, "default", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(arg, "auto", StringComparison.OrdinalIgnoreCase)
                        || arg == "-")
                    {
                        AgentFacade.SetModelAndRestart(active, "auto");
                        await SendBotAsync(
                            token,
                            update.ChatId,
                            TelegramMarkup.Html(Loc.T("cursor.modelSet", "auto")),
                            TelegramDeployCoordinator.BuildReplyKeyboard(active),
                            cancellationToken,
                            active).ConfigureAwait(false);
                        return;
                    }

                    if (AgentFacade.GetActiveEngine() == AgentEngineKind.Claude
                        || AgentFacade.GetActiveEngine() == AgentEngineKind.Google)
                    {
                        var id = arg.Trim();
                        AgentFacade.SetModelAndRestart(active, id);
                        await SendBotAsync(
                            token,
                            update.ChatId,
                            TelegramMarkup.Html(Loc.T("cursor.modelSet", id)),
                            TelegramDeployCoordinator.BuildReplyKeyboard(active),
                            cancellationToken,
                            active).ConfigureAwait(false);
                        return;
                    }

                    var matches = await SearchCursorModelsBoundedAsync(arg, cancellationToken)
                        .ConfigureAwait(false);
                    var exact = matches.FirstOrDefault(m =>
                        string.Equals(m.Id, arg, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrWhiteSpace(exact.Id))
                    {
                        AgentFacade.SetModelAndRestart(active, exact.Id);
                        await SendBotAsync(
                            token,
                            update.ChatId,
                            TelegramMarkup.Html(Loc.T("cursor.modelSet", exact.Id)),
                            TelegramDeployCoordinator.BuildReplyKeyboard(active),
                            cancellationToken,
                            active).ConfigureAwait(false);
                        return;
                    }

                    if (matches.Count == 1)
                    {
                        AgentFacade.SetModelAndRestart(active, matches[0].Id);
                        await SendBotAsync(
                            token,
                            update.ChatId,
                            TelegramMarkup.Html(Loc.T("cursor.modelSet", matches[0].Id)),
                            TelegramDeployCoordinator.BuildReplyKeyboard(active),
                            cancellationToken,
                            active).ConfigureAwait(false);
                        return;
                    }

                    if (matches.Count > 1)
                    {
                        await SendBotAsync(
                            token,
                            update.ChatId,
                            TelegramMarkup.Html(Loc.T("telegram.modelSearchHits", matches.Count, arg)),
                            BuildModelButtons(matches.Take(18).ToList()),
                            cancellationToken,
                            active).ConfigureAwait(false);
                        return;
                    }

                    // Unknown to catalog — still try (CLI may accept it).
                    AgentFacade.SetModelAndRestart(active, arg);
                    await SendBotAsync(
                        token,
                        update.ChatId,
                        TelegramMarkup.Html(Loc.T("cursor.modelSetUnknown", arg)),
                        TelegramDeployCoordinator.BuildReplyKeyboard(active),
                        cancellationToken,
                        active).ConfigureAwait(false);
                    return;
                }
            }

            await SendModelRootMenuAsync(token, update.ChatId, active, forceRefresh: false, cancellationToken)
                .ConfigureAwait(false);
        }

        private static readonly (string Label, string Id)[] ClaudeModelChoices =
        {
            ("Sonnet", "sonnet"),
            ("Opus", "opus"),
            ("Haiku", "haiku"),
            ("Default", "default")
        };

        private static readonly (string Label, string Id)[] GoogleModelChoices =
        {
            ("Helium Medium (Default)", "gemini-helium-medium"),
            ("Helium High", "gemini-helium-high"),
            ("Helium Low", "gemini-helium-low"),
            ("Neon Medium", "gemini-4-neon-medium"),
            ("Carbon Medium", "gemini-4-carbon-medium"),
            ("Hydrogen Medium", "gemini-4-hydrogen-medium")
        };

        private async Task SendModelRootMenuAsync(
            string token,
            long chatId,
            string active,
            bool forceRefresh,
            CancellationToken cancellationToken)
        {
            if (AgentFacade.GetActiveEngine() == AgentEngineKind.Google)
            {
                var rows = GoogleModelChoices
                    .Select(m => new[] { (m.Label, CallbackModelPrefix + m.Id) })
                    .ToArray();

                await SendBotAsync(
                    token,
                    chatId,
                    TelegramMarkup.Html(Loc.T("telegram.modelPickGoogle")),
                    TelegramMarkup.Inline(rows),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            if (AgentFacade.GetActiveEngine() == AgentEngineKind.Claude)
            {
                var rows = ClaudeModelChoices
                    .Select(m => new[] { (m.Label, CallbackModelPrefix + m.Id) })
                    .ToArray();

                await SendBotAsync(
                    token,
                    chatId,
                    TelegramMarkup.Html(Loc.T("telegram.modelPickClaude")),
                    TelegramMarkup.Inline(rows),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            var models = await GetCursorModelsBoundedAsync(forceRefresh, cancellationToken)
                .ConfigureAwait(false);
            var err = CursorModelCatalog.Instance.LastError;
            var body = models.Count == 0
                ? Loc.T("telegram.modelListFailed", err ?? "?")
                : Loc.T("telegram.modelPickLive", models.Count);

            await SendBotAsync(
                token,
                chatId,
                TelegramMarkup.Html(body),
                await BuildModelRootInlineAsync(models, cancellationToken).ConfigureAwait(false),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private static async Task<IReadOnlyList<CursorModelInfo>> GetCursorModelsBoundedAsync(
            bool forceRefresh,
            CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(TimeSpan.FromSeconds(35));
            try
            {
                return await CursorModelCatalog.Instance
                    .GetModelsAsync(forceRefresh, linked.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Array.Empty<CursorModelInfo>();
            }
        }

        private static async Task<IReadOnlyList<CursorModelInfo>> SearchCursorModelsBoundedAsync(
            string query,
            CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(TimeSpan.FromSeconds(35));
            try
            {
                return await CursorModelCatalog.Instance
                    .SearchAsync(query, linked.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Array.Empty<CursorModelInfo>();
            }
        }

        private static string TruncateButton(string text, int max)
        {
            text = (text ?? string.Empty).Trim();
            return text.Length <= max ? text : text[..(max - 1)] + "…";
        }

        private async Task ReplyEngineMenuAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            var engine = AgentFacade.GetActiveEngine();
            var cursorLabel = (engine == AgentEngineKind.Cursor ? "✅ " : "") + "Cursor";
            var googleLabel = (engine == AgentEngineKind.Google ? "✅ " : "") + "Google AI";
            var claudeLabel = (engine == AgentEngineKind.Claude ? "✅ " : "") + "Claude";
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.enginePick", AgentFacade.DisplayName(engine))),
                TelegramMarkup.Inline(
                    new[]
                    {
                        (cursorLabel, CallbackEngineCursor),
                        (googleLabel, CallbackEngineGoogle)
                    },
                    new[]
                    {
                        (claudeLabel, CallbackEngineClaude)
                    }),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyPreviewAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            var html = await TelegramDeployPreview.BuildHtmlAsync(active).ConfigureAwait(false);
            const int maxLen = 3500;
            if (html.Length <= maxLen)
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    html,
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            // Split at </pre> if needed — send truncated list with note.
            var truncated = html[..maxLen] + "…</pre>\n" + TelegramMarkup.Html(Loc.T("telegram.previewTruncated"));
            await SendBotAsync(
                token,
                update.ChatId,
                truncated,
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task HandleAgentCallbackAsync(
            string token,
            TelegramIncomingUpdate update,
            string data,
            CancellationToken cancellationToken)
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            if (string.Equals(data, CallbackRestartAsk, StringComparison.OrdinalIgnoreCase))
            {
                await ReplyRestartAgentAskAsync(token, update, cancellationToken).ConfigureAwait(false);
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (string.Equals(data, CallbackWorkspaceRoots, StringComparison.OrdinalIgnoreCase))
            {
                await ReplyWorkspaceRootsAsync(token, update, cancellationToken).ConfigureAwait(false);
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (string.Equals(data, CallbackStopTurn, StringComparison.OrdinalIgnoreCase))
            {
                await ReplyStopAgentAsync(token, update, cancellationToken).ConfigureAwait(false);
                await _client.AnswerCallbackQueryAsync(
                    token,
                    update.CallbackQueryId,
                    Loc.T("telegram.agentStopping"),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(data, CallbackRestartNo, StringComparison.OrdinalIgnoreCase))
            {
                await _client.AnswerCallbackQueryAsync(
                    token,
                    update.CallbackQueryId,
                    Loc.T("telegram.restartCancelled"),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(data, CallbackRestartYes, StringComparison.OrdinalIgnoreCase))
            {
                AgentFacade.CancelCurrentTurn(active);
                AgentFacade.RestartProjectAgent(active);
                await _client.AnswerCallbackQueryAsync(
                    token,
                    update.CallbackQueryId,
                    Loc.T("cursor.restarted"),
                    cancellationToken).ConfigureAwait(false);
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("cursor.restarted")),
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            if (string.Equals(data, CallbackModelMenu, StringComparison.OrdinalIgnoreCase)
                || string.Equals(data, CallbackModelRefresh, StringComparison.OrdinalIgnoreCase))
            {
                await SendModelRootMenuAsync(
                        token,
                        update.ChatId,
                        active,
                        forceRefresh: string.Equals(data, CallbackModelRefresh, StringComparison.OrdinalIgnoreCase),
                        cancellationToken)
                    .ConfigureAwait(false);
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (string.Equals(data, CallbackEngineMenu, StringComparison.OrdinalIgnoreCase))
            {
                await ReplyEngineMenuAsync(token, update, cancellationToken).ConfigureAwait(false);
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (string.Equals(data, CallbackEngineCursor, StringComparison.OrdinalIgnoreCase)
                || string.Equals(data, CallbackEngineClaude, StringComparison.OrdinalIgnoreCase)
                || string.Equals(data, CallbackEngineGoogle, StringComparison.OrdinalIgnoreCase))
            {
                var next = string.Equals(data, CallbackEngineGoogle, StringComparison.OrdinalIgnoreCase)
                    ? AgentEngineKind.Google
                    : string.Equals(data, CallbackEngineClaude, StringComparison.OrdinalIgnoreCase)
                        ? AgentEngineKind.Claude
                        : AgentEngineKind.Cursor;
                AgentFacade.SwitchEngine(active, next);
                var msg = Loc.T("telegram.engineSwitched", AgentFacade.DisplayName(next));
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, msg, cancellationToken)
                    .ConfigureAwait(false);
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(msg),
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            if (data.StartsWith(CallbackModelFamilyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var family = data[CallbackModelFamilyPrefix.Length..].Trim().ToLowerInvariant();
                var all = await GetCursorModelsBoundedAsync(forceRefresh: false, cancellationToken)
                    .ConfigureAwait(false);
                var subset = CursorModelCatalog.FilterForPicker(all
                        .Where(m => string.Equals(m.Family, family, StringComparison.OrdinalIgnoreCase))
                        .ToList())
                    .Take(24)
                    .ToList();
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.modelFamily", family, subset.Count)),
                    BuildModelButtons(subset),
                    cancellationToken,
                    active).ConfigureAwait(false);
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (data.StartsWith(CallbackModelPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var modelKey = data[CallbackModelPrefix.Length..];
                if (string.Equals(modelKey, "menu", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(modelKey, "refresh", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var model = string.Equals(modelKey, "default", StringComparison.OrdinalIgnoreCase)
                    ? "auto"
                    : modelKey;
                AgentFacade.SetModelAndRestart(active, model);
                var msg = Loc.T("cursor.modelSet", model);
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, msg, cancellationToken)
                    .ConfigureAwait(false);
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(msg),
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
            }
        }

        private static Task<JObject> BuildModelRootInlineAsync(
            IReadOnlyList<CursorModelInfo> models,
            CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            var families = models
                .Select(m => m.Family)
                .Where(f => !string.Equals(f, "auto", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(PreferredFamilyOrder)
                .ToList();

            var rows = new List<(string Text, string Data)[]>
            {
                new[]
                {
                    (Loc.T("telegram.modelDefault"), CallbackModelPrefix + "auto"),
                    (Loc.T("telegram.modelRefresh"), CallbackModelRefresh)
                }
            };

            // Family chips, 3 per row.
            for (var i = 0; i < families.Count; i += 3)
            {
                var chunk = families.Skip(i).Take(3)
                    .Select(f => (FamilyLabel(f), CallbackModelFamilyPrefix + f))
                    .ToArray();
                rows.Add(chunk);
            }

            return Task.FromResult(TelegramMarkup.Inline(rows.ToArray()));
        }

        private static JObject BuildModelButtons(IReadOnlyList<CursorModelInfo> models)
        {
            var rows = new List<(string Text, string Data)[]>();
            var pair = new List<(string Text, string Data)>();
            foreach (var model in models)
            {
                var data = CallbackModelPrefix + model.Id;
                if (data.Length > 64)
                {
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(model.DisplayName) ? model.Id : model.DisplayName;
                if (label.Length > 28)
                {
                    label = label[..25] + "…";
                }

                pair.Add((label, data));
                if (pair.Count == 2)
                {
                    rows.Add(pair.ToArray());
                    pair.Clear();
                }
            }

            if (pair.Count > 0)
            {
                rows.Add(pair.ToArray());
            }

            rows.Add(new[] { (Loc.T("telegram.btnModel"), CallbackModelMenu) });
            return TelegramMarkup.Inline(rows.ToArray());
        }

        private static int PreferredFamilyOrder(string family)
        {
            return family.ToLowerInvariant() switch
            {
                "grok" => 0,
                "composer" => 1,
                "claude" => 2,
                "gpt" => 3,
                "codex" => 4,
                "gemini" => 5,
                _ => 9
            };
        }

        private static string FamilyLabel(string family)
        {
            return family.ToLowerInvariant() switch
            {
                "grok" => "Grok",
                "composer" => "Composer",
                "claude" => "Claude",
                "gpt" => "GPT",
                "codex" => "Codex",
                "gemini" => "Gemini",
                _ => family
            };
        }

        private async Task ReplyDeployAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);
            if (TelegramPaths.IsUnassigned(active))
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.deployNoProject")),
                    await TelegramDeployCoordinator.BuildReplyKeyboardAsync(active).ConfigureAwait(false),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            if (!TelegramProjectProfile.SupportsDeploy(active))
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.deployNotAvailable", TelegramProjectProfile.GetKindLabel(active))),
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            TelegramProjectSync.ApplyToGitDeploy(active);

            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.deployStarting")),
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);

            var result = await TelegramDeployCoordinator.RunAsync(active).ConfigureAwait(false);
            var icon = result.Ok ? "✅" : "❌";
            var html = $"{icon} {TelegramMarkup.Html(result.Summary)}";

            // Mirror into in-app project chat
            var chatMsg = new TelegramChatMessage
            {
                Direction = TelegramMessageDirection.Outgoing,
                Status = TelegramMessageStatus.Sent,
                Text = $"{icon} {result.Summary}",
                Utc = DateTime.UtcNow,
                SenderName = "GitDeploy"
            };
            _store.Append(active, chatMsg);
            TelegramPoller.Instance.RaiseMessage(active, chatMsg);

            await SendBotAsync(
                token,
                update.ChatId,
                html,
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyCursorCacheAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);
            var scan = GitDeployPro.Services.Cursor.CursorDiskCleanupService.Scan();
            var html = BuildCursorCacheHtml(scan);
            var markup = BuildCursorCacheKeyboard(scan.CursorRunning);
            await SendBotAsync(token, update.ChatId, html, markup, cancellationToken, active)
                .ConfigureAwait(false);
        }

        private async Task HandleCursorCacheCallbackAsync(
            string token,
            TelegramIncomingUpdate update,
            string data,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);

            if (string.Equals(data, CallbackCursorCache, StringComparison.OrdinalIgnoreCase))
            {
                await ReplyCursorCacheAsync(token, update, cancellationToken).ConfigureAwait(false);
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var force = data.EndsWith(":force", StringComparison.OrdinalIgnoreCase);
            var aggressive = data.Contains("agg", StringComparison.OrdinalIgnoreCase);
            var profile = aggressive
                ? GitDeployPro.Services.Cursor.CursorCleanupProfile.Aggressive
                : GitDeployPro.Services.Cursor.CursorCleanupProfile.Safe;

            await _client.AnswerCallbackQueryAsync(
                    token,
                    update.CallbackQueryId,
                    Loc.T("telegram.cursorCacheWorking"),
                    cancellationToken)
                .ConfigureAwait(false);

            var result = await GitDeployPro.Services.Cursor.CursorDiskCleanupService
                .ClearAsync(profile, force, cancellationToken)
                .ConfigureAwait(false);

            if (result.AbortedBecauseRunning && !force)
            {
                var warn = TelegramMarkup.Html(Loc.T("telegram.cursorCacheNeedQuit")) + "\n" +
                           TelegramMarkup.Html(result.Message);
                var forceCb = aggressive ? CallbackCursorCacheAggForce : CallbackCursorCacheSafeForce;
                var markup = TelegramMarkup.Inline(
                    new[]
                    {
                        (Loc.T("telegram.kbCursorCacheForceQuit"), forceCb)
                    },
                    new[]
                    {
                        (Loc.T("telegram.kbCursorCacheCancel"), CallbackCursorCache)
                    });
                await SendBotAsync(token, update.ChatId, warn, markup, cancellationToken, active)
                    .ConfigureAwait(false);
                return;
            }

            var done = $"<b>{TelegramMarkup.Html(Loc.T("telegram.cursorCacheDone"))}</b>\n" +
                       TelegramMarkup.Html(result.Message);
            var scan = GitDeployPro.Services.Cursor.CursorDiskCleanupService.Scan();
            done += "\n\n" + BuildCursorCacheHtml(scan);
            await SendBotAsync(
                    token,
                    update.ChatId,
                    done,
                    BuildCursorCacheKeyboard(scan.CursorRunning),
                    cancellationToken,
                    active)
                .ConfigureAwait(false);
        }

        private static string BuildCursorCacheHtml(GitDeployPro.Services.Cursor.CursorDiskScanResult scan)
        {
            var fmt = GitDeployPro.Services.Cursor.CursorDiskCleanupService.FormatBytes;
            var sb = new StringBuilder();
            sb.Append("<b>").Append(TelegramMarkup.Html(Loc.T("telegram.cursorCacheTitle"))).Append("</b>\n");
            sb.Append(TelegramMarkup.Html(Loc.T("telegram.cursorCacheTotal", fmt(scan.TotalCursorBytes)))).Append('\n');
            sb.Append(TelegramMarkup.Html(Loc.T("telegram.cursorCacheState", fmt(scan.StateDbBytes)))).Append('\n');
            sb.Append(TelegramMarkup.Html(Loc.T("telegram.cursorCacheBackup", fmt(scan.StateBackupBytes)))).Append('\n');
            sb.Append(TelegramMarkup.Html(Loc.T("telegram.cursorCacheAgent", fmt(scan.AgentWorkerBytes)))).Append('\n');
            sb.Append(TelegramMarkup.Html(Loc.T("telegram.cursorCacheCaches", fmt(scan.CacheBytes)))).Append('\n');
            sb.Append(TelegramMarkup.Html(Loc.T(
                "telegram.cursorCacheSafeEst",
                fmt(scan.SafeReclaimableBytes)))).Append('\n');
            sb.Append(TelegramMarkup.Html(Loc.T(
                "telegram.cursorCacheAggEst",
                fmt(scan.AggressiveReclaimableBytes)))).Append('\n');
            if (scan.CursorRunning)
            {
                sb.Append("⚠️ ").Append(TelegramMarkup.Html(Loc.T(
                    "telegram.cursorCacheRunning",
                    string.Join(", ", scan.RunningProcessNames)))).Append('\n');
            }

            sb.Append('\n').Append(TelegramMarkup.Html(Loc.T("telegram.cursorCacheHint")));
            return sb.ToString().TrimEnd();
        }

        private static JObject BuildCursorCacheKeyboard(bool cursorRunning)
        {
            if (cursorRunning)
            {
                return TelegramMarkup.Inline(
                    new[]
                    {
                        (Loc.T("telegram.kbCursorCacheSafe"), CallbackCursorCacheSafe),
                        (Loc.T("telegram.kbCursorCacheAgg"), CallbackCursorCacheAgg)
                    },
                    new[]
                    {
                        (Loc.T("telegram.kbCursorCacheForceQuit"), CallbackCursorCacheSafeForce)
                    });
            }

            return TelegramMarkup.Inline(new[]
            {
                (Loc.T("telegram.kbCursorCacheSafe"), CallbackCursorCacheSafe),
                (Loc.T("telegram.kbCursorCacheAgg"), CallbackCursorCacheAgg)
            });
        }

        private static string FormatCursorDiskStatusHtml()
        {
            try
            {
                var scan = GitDeployPro.Services.Cursor.CursorDiskCleanupService.Scan();
                var fmt = GitDeployPro.Services.Cursor.CursorDiskCleanupService.FormatBytes;
                return TelegramMarkup.Html(Loc.T(
                    "telegram.statusCursorDisk",
                    fmt(scan.TotalCursorBytes),
                    fmt(scan.SafeReclaimableBytes)));
            }
            catch
            {
                return string.Empty;
            }
        }

        private async Task ReplyClearLocalAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);
            var cleared = TelegramChatCleaner.ClearLocal(active);
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(TelegramChatCleaner.LocalSummary(cleared)),
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyWipeTelegramAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);

            // Include the wipe command message itself.
            if (update.MessageId > 0)
            {
                _store.TrackBotMessageId(active, update.MessageId);
            }

            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.wipeTelegramStarting")),
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);

            var (deleted, localCleared) = await TelegramChatCleaner.WipeTelegramAndLocalAsync(
                token,
                update.ChatId,
                active,
                _client,
                cancellationToken).ConfigureAwait(false);

            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(TelegramChatCleaner.WipeSummary(deleted, localCleared)),
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task ReplyProjectsAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken,
            int page = 0)
        {
            var config = _config.LoadGlobalConfig();
            var active = ResolveInboundProjectPath(config);
            var projects = ListRecentProjects();
            if (projects.Count == 0)
            {
            await SendBotAsync(
                token,
                update.ChatId,
                $"<b>{TelegramMarkup.Html(Loc.T("telegram.projectsTitle"))}</b>\n{TelegramMarkup.Html(Loc.T("telegram.noProjects"))}",
                await TelegramDeployCoordinator.BuildReplyKeyboardAsync(active).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
                return;
            }

            if (page < 0)
            {
                page = 0;
            }

            var totalPages = Math.Max(1, (int)Math.Ceiling(projects.Count / (double)TelegramProjectsPageSize));
            if (page >= totalPages)
            {
                page = totalPages - 1;
            }

            var slice = projects
                .Skip(page * TelegramProjectsPageSize)
                .Take(TelegramProjectsPageSize)
                .ToList();

            var rows = new List<IReadOnlyList<(string Text, string Data)>>();
            foreach (var path in slice)
            {
                var name = TelegramPaths.DisplayName(path);
                var isActive = string.Equals(path, active, StringComparison.OrdinalIgnoreCase)
                               || string.Equals(
                                   TelegramPaths.ToProjectKey(path),
                                   TelegramPaths.ToProjectKey(active),
                                   StringComparison.OrdinalIgnoreCase);
                var label = isActive
                    ? Loc.T("telegram.projectButtonActive", name)
                    : Loc.T("telegram.projectButton", name);
                rows.Add(new[] { (label, CallbackProjectPrefix + TelegramPaths.ToProjectKey(path)) });
            }

            var nav = new List<(string Text, string Data)>();
            if (page > 0)
            {
                nav.Add((Loc.T("telegram.projectsPrev"), CallbackMenuProjectsPagePrefix + (page - 1)));
            }

            if (page < totalPages - 1)
            {
                nav.Add((Loc.T("telegram.projectsMore"), CallbackMenuProjectsPagePrefix + (page + 1)));
            }

            if (nav.Count > 0)
            {
                rows.Add(nav);
            }

            rows.Add(new[]
            {
                (Loc.T("telegram.projectsSearch"), CallbackMenuProjectsSearch),
                (Loc.T("telegram.btnStatus"), CallbackMenuStatus)
            });

            var hint = projects.Count > TelegramProjectsPageSize
                ? Loc.T("telegram.projectsHintPaged", page + 1, totalPages, projects.Count)
                : Loc.T("telegram.projectsHint");

            await SendBotAsync(
                token,
                update.ChatId,
                $"<b>{TelegramMarkup.Html(Loc.T("telegram.projectsTitle"))}</b>\n{TelegramMarkup.Html(hint)}",
                TelegramMarkup.InlineRows(rows),
                cancellationToken).ConfigureAwait(false);
        }

        private static bool TryConsumeAwaitingProjectSearch(long chatId, out DateTime startedUtc)
        {
            startedUtc = default;
            if (!AwaitingProjectSearch.TryGetValue(chatId, out startedUtc))
            {
                return false;
            }

            AwaitingProjectSearch.TryRemove(chatId, out _);
            if ((DateTime.UtcNow - startedUtc).TotalMinutes > 3)
            {
                return false;
            }

            return true;
        }

        private async Task SwitchProjectByNameAsync(
            string token,
            TelegramIncomingUpdate update,
            string name,
            CancellationToken cancellationToken)
        {
            if (!TryResolveProjectByName(name, out var path))
            {
                await ReplyProjectsAsync(token, update, cancellationToken).ConfigureAwait(false);
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.projectNotFound", name)),
                    null,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            await SwitchToProjectAsync(token, update, path, cancellationToken).ConfigureAwait(false);
        }

        private async Task SwitchToProjectAsync(
            string token,
            TelegramIncomingUpdate update,
            string path,
            CancellationToken cancellationToken)
        {
            TelegramProjectSync.ApplyToGitDeploy(path);
            var pending = await TelegramDeployCoordinator.GetPendingChangeCountAsync(path).ConfigureAwait(false);
            var switched = Loc.T("telegram.projectSwitched", TelegramPaths.DisplayName(path));
            var pendingLine = pending > 0
                ? "\n" + TelegramMarkup.Html(Loc.T("telegram.deployReadyHint", pending))
                : string.Empty;
            var kindLine = "\n" + TelegramMarkup.Html(Loc.T(
                "telegram.projectKindActive",
                TelegramProjectProfile.GetKindLabel(path)));
            var workspaceLine = "\n" + TelegramMarkup.Html(CursorWorkspaceRoots.FormatAnnouncement(
                CursorWorkspaceRoots.GetRoots(path)));
            var html =
                $"✅ <b>{TelegramMarkup.Html(switched)}</b>" +
                kindLine +
                pendingLine +
                workspaceLine + "\n\n" +
                TelegramMarkup.Html(Loc.T("telegram.homeBody"));
            await SendBotAsync(
                token,
                update.ChatId,
                html,
                TelegramDeployCoordinator.BuildReplyKeyboard(path),
                cancellationToken,
                path).ConfigureAwait(false);

            // Local chat mirror only — Telegram already received roots in the switch reply.
            CursorWorkspaceRoots.AnnounceToChatAndTelegram(path, sendTelegram: false);
        }

        private async Task SendBotAsync(
            string token,
            long chatId,
            string html,
            JToken? markup,
            CancellationToken cancellationToken,
            string? projectPath = null)
        {
            var scope = ScopedGroupContext.Value;
            var trackPath = !string.IsNullOrWhiteSpace(projectPath)
                ? projectPath
                : (!string.IsNullOrWhiteSpace(scope?.ProjectPath)
                    ? scope.ProjectPath
                    : _store.GetActiveProjectPath());

            var effectiveMarkup = markup
                ?? (scope != null && !scope.AllowCodingCommands
                    ? null
                    : TelegramDeployCoordinator.BuildReplyKeyboard(trackPath));

            // Queue outbound so slow/failed sends never stall the poll loop or sibling handlers.
            TelegramOutboundQueue.Instance.EnqueueText(
                token,
                chatId,
                trackPath ?? string.Empty,
                html ?? string.Empty,
                effectiveMarkup,
                "HTML",
                replyToMessageId: scope?.ReplyToMessageId,
                messageThreadId: scope?.MessageThreadId);

            await Task.CompletedTask.ConfigureAwait(false);
        }

        private JObject HomeInline()
        {
            return TelegramMarkup.Inline(
                new[]
                {
                    (Loc.T("telegram.btnProjects"), CallbackMenuProjects)
                },
                new[]
                {
                    (Loc.T("telegram.btnHelp"), CallbackMenuHelp)
                });
        }

        public bool TryResolveProjectByName(string name, out string path)
        {
            path = string.Empty;
            var needle = (name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(needle))
            {
                return false;
            }

            var projects = ListRecentProjects();
            var exact = projects.FirstOrDefault(p =>
                string.Equals(TelegramPaths.DisplayName(p), needle, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(exact))
            {
                path = exact;
                return true;
            }

            var starts = projects.Where(p =>
                    TelegramPaths.DisplayName(p).StartsWith(needle, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (starts.Count == 1)
            {
                path = starts[0];
                return true;
            }

            var contains = projects.Where(p =>
                    TelegramPaths.DisplayName(p).Contains(needle, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (contains.Count == 1)
            {
                path = contains[0];
                return true;
            }

            return false;
        }

        public bool TryResolveProjectByKey(string key, out string path)
        {
            path = string.Empty;
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            foreach (var candidate in ListRecentProjects())
            {
                if (string.Equals(TelegramPaths.ToProjectKey(candidate), key, StringComparison.OrdinalIgnoreCase))
                {
                    path = candidate;
                    return true;
                }
            }

            var threads = _store.ListThreads(ListRecentProjects());
            foreach (var thread in threads)
            {
                if (string.Equals(TelegramPaths.ToProjectKey(thread.ProjectPath), key, StringComparison.OrdinalIgnoreCase)
                    && !TelegramPaths.IsUnassigned(thread.ProjectPath))
                {
                    path = thread.ProjectPath;
                    return true;
                }
            }

            return false;
        }

        public static bool IsAllowed(long userId, string? allowedCsv)
        {
            if (string.IsNullOrWhiteSpace(allowedCsv) || userId == 0)
            {
                return false;
            }

            var parts = allowedCsv.Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                if (long.TryParse(part.Trim(), out var id) && id == userId)
                {
                    return true;
                }
            }

            return false;
        }

        private List<string> ListRecentProjects()
        {
            return (_config.LoadGlobalConfig().RecentProjects ?? new())
                .Where(p => !string.IsNullOrWhiteSpace(p.Path))
                .Select(p => p.Path.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private string ResolveInboundProjectPath(ConfigurationService.GlobalConfig config)
        {
            var scoped = ScopedGroupContext.Value?.ProjectPath;
            if (!string.IsNullOrWhiteSpace(scoped) && !TelegramPaths.IsUnassigned(scoped))
            {
                return scoped;
            }

            var active = _store.GetActiveProjectPath();
            if (!TelegramPaths.IsUnassigned(active))
            {
                return active;
            }

            if (!string.IsNullOrWhiteSpace(config.TelegramActiveProjectPath)
                && !TelegramPaths.IsUnassigned(config.TelegramActiveProjectPath))
            {
                return config.TelegramActiveProjectPath;
            }

            if (!string.IsNullOrWhiteSpace(config.LastProjectPath))
            {
                return config.LastProjectPath;
            }

            return TelegramPaths.UnassignedPath;
        }

        private static bool IsProjectsCommand(string text)
            => MatchesCommand(text, "/projects", "telegram.kbProjects", "telegram.btnProjects", "projects", "پروژه‌ها");

        private static bool IsHelpCommand(string text)
            => MatchesCommand(text, "/help", "telegram.kbHelp", "telegram.btnHelp", "help", "راهنما");

        private static bool IsStartCommand(string text)
            => text.StartsWith("/start", StringComparison.OrdinalIgnoreCase);

        private static bool IsStatusCommand(string text)
            => MatchesCommand(text, "/status", "telegram.kbStatus", "telegram.btnStatus", "status", "وضعیت");

        private static bool IsPlansCommand(string text)
            => MatchesCommand(
                text,
                "/plans",
                "telegram.kbPlans",
                "plans",
                "پلن‌ها",
                "پلنها",
                "لیست پلن");

        private static bool IsDeployCommand(string text)
            => MatchesCommand(
                text,
                "/deploy",
                "telegram.kbDeploy",
                "telegram.btnDeploy",
                "deploy",
                "دیپلوی",
                "دیپلوی کن",
                "دپلی",
                "دپلی کن");

        private static bool IsPreviewCommand(string text)
            => MatchesCommand(
                text,
                "/preview",
                "telegram.kbPreview",
                "telegram.btnPreview",
                "preview",
                "پیش‌نمایش",
                "پیش نمایش");

        private static bool IsPlanModeCommand(string text)
            => MatchesCommand(
                text,
                "/plan",
                "telegram.kbPlan",
                "telegram.kbPlanOn",
                "telegram.btnPlan",
                "plan",
                "plan mode",
                "پلن",
                "حالت پلن");

        private static bool IsAgentModeCommand(string text)
            => MatchesCommand(
                text,
                "/agent",
                "telegram.kbAgent",
                "telegram.btnAgent",
                "agent",
                "agent mode",
                "ایجنت",
                "حالت ایجنت");

        private async Task ReplySetCursorModeAsync(
            string token,
            TelegramIncomingUpdate update,
            string mode,
            CancellationToken cancellationToken)
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            if (AgentFacade.GetActiveEngine() != AgentEngineKind.Cursor)
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("cursor.modeCursorOnly")),
                    TelegramDeployCoordinator.BuildReplyKeyboard(active),
                    cancellationToken,
                    active).ConfigureAwait(false);
                return;
            }

            var next = string.Equals(mode, "plan", StringComparison.OrdinalIgnoreCase) ? "plan" : "agent";
            CursorAgentBridge.Instance.SetAgentModeAndRestart(active, next);
            var msg = next == "plan" ? Loc.T("cursor.modePlan") : Loc.T("cursor.modeAgent");
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(msg),
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private static string FormatGoogleUsageHtml(GoogleAccountUsageSnapshot usage)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("<b>📈 Google AI Quota</b>");
            if (!usage.Ok)
            {
                sb.Append('\n').Append(TelegramMarkup.Html(usage.Error));
                return sb.ToString();
            }

            foreach (var item in usage.Items)
            {
                var shortWindow = item.Window.Contains("Five Hour", StringComparison.OrdinalIgnoreCase)
                    ? "5h"
                    : item.Window.Contains("Weekly", StringComparison.OrdinalIgnoreCase)
                        ? "Weekly"
                        : item.Window;
                var shortGroup = item.Group.Contains("Gemini", StringComparison.OrdinalIgnoreCase)
                    ? "Gemini"
                    : item.Group.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                        ? "Claude/GPT"
                        : item.Group;

                var resetPart = string.Empty;
                if (item.ResetUtc.HasValue)
                {
                    var local = item.ResetUtc.Value.ToLocalTime();
                    var fmt = local.Date == DateTime.Now.Date ? "HH:mm" : "MM/dd HH:mm";
                    resetPart = $" <i>(reset {local.ToString(fmt)})</i>";
                }

                sb.Append('\n')
                    .Append("• ")
                    .Append(TelegramMarkup.Html(shortGroup))
                    .Append(" (")
                    .Append(TelegramMarkup.Html(shortWindow))
                    .Append("): <b>")
                    .Append(TelegramMarkup.Html(item.RemainingText))
                    .Append("</b>")
                    .Append(resetPart);
            }

            return sb.ToString();
        }

        private static string FormatAccountUsageHtml(CursorAccountUsageSnapshot usage)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("<b>📈 ").Append(TelegramMarkup.Html(Loc.T("telegram.statusPlanUsage"))).Append("</b>");
            if (usage.Ok)
            {
                sb.Append('\n').Append(TelegramMarkup.Html(Loc.T(
                    "telegram.statusPlanUsageLine",
                    usage.CursorModelsPercent,
                    usage.OtherModelsPercent)));
                return sb.ToString();
            }

            if (!string.IsNullOrWhiteSpace(usage.AccountEmail) || !string.IsNullOrWhiteSpace(usage.SubscriptionTier))
            {
                var tier = string.IsNullOrWhiteSpace(usage.SubscriptionTier) ? "active" : usage.SubscriptionTier;
                var acct = string.IsNullOrWhiteSpace(usage.AccountEmail) ? tier : $"{usage.AccountEmail} ({tier})";
                sb.Append('\n').Append("• ").Append(TelegramMarkup.Html(acct));
                sb.Append("\n<i>Live % unavailable (Cursor encrypts auth token)</i>");
                return sb.ToString();
            }

            sb.Append('\n').Append(TelegramMarkup.Html(Loc.T("telegram.statusPlanUsageFail", usage.Error)));
            return sb.ToString();
        }

        private static string FormatCompactUsageStatusHtml(CursorAgentStatusInfo status)
        {
            var parts = new List<string>();
            if (status.LastUsage is { Available: true } last)
            {
                parts.Add($"Last: {FormatTokenCount(last.InputTokens)} in / {FormatTokenCount(last.OutputTokens)} out");
            }

            if (status.SessionUsage is { Available: true } session)
            {
                parts.Add($"Session: {FormatTokenCount(session.InputTokens)} in / {FormatTokenCount(session.OutputTokens)} out");
            }

            return parts.Count == 0
                ? string.Empty
                : "🪙 " + TelegramMarkup.Html(string.Join(" · ", parts));
        }

        private static string FormatTokenCount(long n)
        {
            if (n >= 1_000_000)
            {
                return (n / 1_000_000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "M";
            }

            if (n >= 1_000)
            {
                return (n / 1_000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "K";
            }

            return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static bool IsTerminalCommand(string text)
            => MatchesCommand(text, "/terminal", "telegram.kbTerminal", "terminal", "ترمینال");

        private static bool IsTerminalCloseCommand(string text)
            => MatchesCommand(
                text,
                "/exit",
                "telegram.kbTerminalExit",
                "telegram.kbTerminalClose",
                "exit",
                "بستن ترمینال");

        private async Task ReplyTerminalFavoritesAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            TelegramSshSessionHub.Arm(update.ChatId);

            var projectPath = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            var allConnections = new ConfigurationService().LoadConnections();
            var projectConfig = string.IsNullOrWhiteSpace(projectPath)
                ? null
                : _config.LoadProjectConfig(projectPath);
            var projectDefault = ProjectSshAssignments.ResolveDefaultProfile(projectConfig, allConnections);

            var profiles = allConnections
                .Where(p => p.IsFavorite && ConnectionProfileFilters.IsSshTerminalProfile(p))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (projectDefault == null && profiles.Count == 0)
            {
                TelegramSshSessionHub.Disarm(update.ChatId);
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.termNoFavorites")),
                    TelegramDeployCoordinator.BuildReplyKeyboard(projectPath),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var rows = new List<IReadOnlyList<(string Text, string Data, string? Style)>>();
            if (projectDefault != null)
            {
                var label = Loc.T("telegram.termProjectSsh", projectDefault.Name);
                if (label.Length > 48)
                {
                    label = label[..45] + "…";
                }

                rows.Add(new (string Text, string Data, string? Style)[]
                {
                    (label, CallbackTermPrefix + projectDefault.Id, "primary")
                });
            }

            foreach (var p in profiles
                         .Where(p => projectDefault == null
                                     || !string.Equals(p.Id, projectDefault.Id, StringComparison.OrdinalIgnoreCase))
                         .Take(19))
            {
                rows.Add(new[] { (p.Name, CallbackTermPrefix + p.Id, (string?)null) });
            }

            rows.Add(new[] { (Loc.T("telegram.kbTerminalExit"), CallbackTermClose, (string?)null) });

            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.termPick")),
                TelegramMarkup.InlineStyledRows(rows),
                cancellationToken).ConfigureAwait(false);
        }

        private async Task HandleTerminalCallbackAsync(
            string token,
            TelegramIncomingUpdate update,
            string data,
            CancellationToken cancellationToken)
        {
            if (string.Equals(data, CallbackTermClose, StringComparison.OrdinalIgnoreCase))
            {
                await CloseTerminalAsync(token, update, cancellationToken).ConfigureAwait(false);
                await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, null, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (data.StartsWith(CallbackTermCmdPrefix, StringComparison.OrdinalIgnoreCase))
            {
                await HandleTerminalPresetCallbackAsync(token, update, data, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var id = data[CallbackTermPrefix.Length..].Trim();
            var connections = new ConfigurationService().LoadConnections();
            var profile = connections.FirstOrDefault(p =>
                string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
                && ConnectionProfileFilters.IsSshTerminalProfile(p));
            if (profile == null || !IsAllowedTerminalProfile(profile, connections))
            {
                await _client.AnswerCallbackQueryAsync(
                    token,
                    update.CallbackQueryId,
                    Loc.T("telegram.termProfileMissing"),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            await _client.AnswerCallbackQueryAsync(token, update.CallbackQueryId, profile.Name, cancellationToken)
                .ConfigureAwait(false);

            var (ok, message) = await TelegramSshSessionHub.ConnectAsync(update.ChatId, profile)
                .ConfigureAwait(false);
            if (!ok)
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(Loc.T("telegram.termConnectFailed", message)),
                    null,
                    cancellationToken).ConfigureAwait(false);
                await ReplyTerminalOfflineAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            var terminalProject = ResolveProjectForSshProfile(profile);
            TelegramSshSessionHub.SetTerminalProjectPath(update.ChatId, terminalProject);
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.termConnected", profile.Name)),
                TerminalSessionKeyboard(),
                cancellationToken).ConfigureAwait(false);
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.termPresetsHint")),
                TerminalInlineKeyboard(update.ChatId),
                cancellationToken).ConfigureAwait(false);
        }

        private async Task HandleTerminalPresetCallbackAsync(
            string token,
            TelegramIncomingUpdate update,
            string data,
            CancellationToken cancellationToken)
        {
            var id = data[CallbackTermCmdPrefix.Length..].Trim();
            var preset = TelegramTerminalCommandStore.FindById(id);
            if (preset == null)
            {
                await _client.AnswerCallbackQueryAsync(
                    token,
                    update.CallbackQueryId,
                    Loc.T("telegram.termPresetMissing"),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var terminalProject = ResolveTerminalProjectPath(update.ChatId);
            if (!TelegramTerminalCommandCatalog.IsGlobalPreset(preset)
                && !TelegramTerminalCommandStore.PathsMatch(preset.ProjectPath, terminalProject))
            {
                await _client.AnswerCallbackQueryAsync(
                    token,
                    update.CallbackQueryId,
                    Loc.T("telegram.termPresetWrongProject"),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!TelegramSshSessionHub.IsOpen(update.ChatId))
            {
                await _client.AnswerCallbackQueryAsync(
                    token,
                    update.CallbackQueryId,
                    Loc.T("telegram.termNotConnected"),
                    cancellationToken).ConfigureAwait(false);
                await ReplyTerminalOfflineAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            await _client.AnswerCallbackQueryAsync(
                token,
                update.CallbackQueryId,
                preset.ButtonLabel,
                cancellationToken).ConfigureAwait(false);

            await RunTrustedTerminalPresetAsync(token, update, preset, cancellationToken)
                .ConfigureAwait(false);
        }

        private async Task RunTrustedTerminalPresetAsync(
            string token,
            TelegramIncomingUpdate update,
            TelegramTerminalCommand preset,
            CancellationToken cancellationToken)
        {
            var command = (preset.Command ?? string.Empty).Trim();
            if (command.Length == 0)
            {
                return;
            }

            if (command.Contains('\n') || command.Contains('\r'))
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(TelegramSshCommandGuard.BlockMessage("telegram.termBlockMultiline")),
                    TerminalInlineKeyboard(update.ChatId),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (preset.NotifyBeforeRun)
            {
                var notify = (preset.NotifyMessage ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(notify))
                {
                    notify = Loc.T("telegram.termPresetNotify", preset.ButtonLabel);
                }

                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(notify),
                    TerminalInlineKeyboard(update.ChatId),
                    cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (TrySplitBeforeSystemctlRestart(command, out var buildPart, out var restartPart))
                {
                    await RunTrustedPresetSegmentAsync(
                        token,
                        update,
                        buildPart,
                        cancellationToken).ConfigureAwait(false);

                    if (!TelegramSshSessionHub.IsOpen(update.ChatId))
                    {
                        await ReplyTerminalOfflineAsync(token, update, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    await SendBotAsync(
                        token,
                        update.ChatId,
                        TelegramMarkup.Html(Loc.T("telegram.termPresetRestarting", preset.ButtonLabel)),
                        TerminalInlineKeyboard(update.ChatId),
                        cancellationToken).ConfigureAwait(false);

                    await RunTrustedPresetSegmentAsync(
                        token,
                        update,
                        restartPart,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                await RunTrustedPresetSegmentAsync(token, update, command, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await HandleTrustedPresetFailureAsync(token, update, ex.Message, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private async Task RunTrustedPresetSegmentAsync(
            string token,
            TelegramIncomingUpdate update,
            string command,
            CancellationToken cancellationToken)
        {
            var (output, cwd, stillRunning, exitCode) = await TelegramSshSessionHub
                .RunAsync(update.ChatId, command, TrustedTerminalTimeoutSeconds, longRunning: true)
                .ConfigureAwait(false);
            var bodyHtml = FormatShellBlock(command, output, cwd, stillRunning, exitCode);
            if (stillRunning)
            {
                bodyHtml = TelegramMarkup.Html(Loc.T("telegram.termStillRunning")) + "\n" + bodyHtml;
            }

            await SendBotAsync(
                token,
                update.ChatId,
                bodyHtml,
                TerminalInlineKeyboard(update.ChatId),
                cancellationToken).ConfigureAwait(false);
        }

        private async Task HandleTrustedPresetFailureAsync(
            string token,
            TelegramIncomingUpdate update,
            string message,
            CancellationToken cancellationToken)
        {
            if (!TelegramSshSessionHub.IsOpen(update.ChatId))
            {
                await TelegramSshSessionHub.CloseAsync(update.ChatId).ConfigureAwait(false);
                await ReplyTerminalOfflineAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.termPresetFailed", message)),
                TerminalInlineKeyboard(update.ChatId),
                cancellationToken).ConfigureAwait(false);
        }

        private static bool TrySplitBeforeSystemctlRestart(
            string command,
            out string beforeRestart,
            out string restartPart)
        {
            const string needle = "&& sudo systemctl restart";
            var idx = command.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                beforeRestart = command;
                restartPart = string.Empty;
                return false;
            }

            beforeRestart = command[..idx].Trim();
            restartPart = command[(idx + "&& ".Length)..].Trim();
            return beforeRestart.Length > 0 && restartPart.Length > 0;
        }

        private async Task CloseTerminalAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            TelegramSshSessionHub.Disarm(update.ChatId);
            await TelegramSshSessionHub.CloseAsync(update.ChatId).ConfigureAwait(false);
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.termClosed")),
                TelegramDeployCoordinator.BuildReplyKeyboard(active),
                cancellationToken,
                active).ConfigureAwait(false);
        }

        private async Task RunTerminalCommandAsync(
            string token,
            TelegramIncomingUpdate update,
            string body,
            CancellationToken cancellationToken)
        {
            if (IsTerminalCloseCommand(body))
            {
                await CloseTerminalAsync(token, update, cancellationToken).ConfigureAwait(false);
                return;
            }

            var guard = TelegramSshCommandGuard.Evaluate(body);
            if (!guard.Ok)
            {
                await SendBotAsync(
                    token,
                    update.ChatId,
                    TelegramMarkup.Html(TelegramSshCommandGuard.BlockMessage(guard.BlockKey)),
                    TerminalInlineKeyboard(update.ChatId),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                var (output, cwd, stillRunning, exitCode) = await TelegramSshSessionHub
                    .RunAsync(update.ChatId, guard.Command)
                    .ConfigureAwait(false);
                var bodyHtml = FormatShellBlock(guard.Command, output, cwd, stillRunning, exitCode);
                if (stillRunning)
                {
                    bodyHtml = TelegramMarkup.Html(Loc.T("telegram.termStillRunning")) + "\n" + bodyHtml;
                }

                await SendBotAsync(
                    token,
                    update.ChatId,
                    bodyHtml,
                    TerminalInlineKeyboard(update.ChatId),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await TelegramSshSessionHub.CloseAsync(update.ChatId).ConfigureAwait(false);
                await ReplyTerminalOfflineAsync(token, update, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task LeaveTerminalModeAsync(long chatId)
        {
            TelegramSshSessionHub.Disarm(chatId);
            await TelegramSshSessionHub.CloseAsync(chatId).ConfigureAwait(false);
        }

        private async Task ReplyTerminalOfflineAsync(
            string token,
            TelegramIncomingUpdate update,
            CancellationToken cancellationToken)
        {
            TelegramSshSessionHub.Arm(update.ChatId);
            var profiles = new ConfigurationService().LoadConnections()
                .Where(p => p.IsFavorite && ConnectionProfileFilters.IsSshTerminalProfile(p))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList();
            var rows = profiles
                .Select(p => (IReadOnlyList<(string Text, string Data)>)new[]
                {
                    (p.Name, CallbackTermPrefix + p.Id)
                })
                .ToList();
            rows.Add(new[] { (Loc.T("telegram.kbTerminalExit"), CallbackTermClose) });
            await SendBotAsync(
                token,
                update.ChatId,
                TelegramMarkup.Html(Loc.T("telegram.termSshDown")),
                TelegramMarkup.InlineRows(rows),
                cancellationToken).ConfigureAwait(false);
        }

        private static bool IsLeaveTerminalCommand(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || IsTerminalCommand(text) || IsTerminalCloseCommand(text))
            {
                return false;
            }

            return IsProjectsCommand(text)
                || IsHelpCommand(text)
                || IsStartCommand(text)
                || IsStatusCommand(text)
                || IsPlansCommand(text)
                || IsPlanModeCommand(text)
                || IsAgentModeCommand(text)
                || IsDeployCommand(text)
                || IsPreviewCommand(text)
                || IsEngineCommand(text)
                || IsClearLocalCommand(text)
                || IsCursorCacheCommand(text)
                || IsWipeTelegramCommand(text)
                || IsRestartAgentCommand(text)
                || IsStopAgentCommand(text)
                || IsModelCommand(text)
                || text.StartsWith("/model", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("/project", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith('/');
        }

        private JObject TerminalSessionKeyboard()
        {
            var active = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            var keyboard = TelegramDeployCoordinator.BuildReplyKeyboard(active, includeTerminalExit: true);
            return keyboard;
        }

        private string ResolveTerminalProjectPath(long chatId)
        {
            var bound = TelegramSshSessionHub.GetTerminalProjectPath(chatId);
            if (!string.IsNullOrWhiteSpace(bound) && !TelegramPaths.IsUnassigned(bound))
            {
                return bound;
            }

            return ResolveInboundProjectPath(_config.LoadGlobalConfig());
        }

        private bool IsAllowedTerminalProfile(ConnectionProfile profile, IReadOnlyList<ConnectionProfile> connections)
        {
            if (profile.IsFavorite)
            {
                return true;
            }

            var projectPath = ResolveInboundProjectPath(_config.LoadGlobalConfig());
            if (string.IsNullOrWhiteSpace(projectPath))
            {
                return false;
            }

            var projectConfig = _config.LoadProjectConfig(projectPath);
            var projectDefault = ProjectSshAssignments.ResolveDefaultProfile(projectConfig, connections);
            return projectDefault != null
                   && string.Equals(projectDefault.Id, profile.Id, StringComparison.OrdinalIgnoreCase);
        }

        private string ResolveProjectForSshProfile(ConnectionProfile profile)
        {
            var name = (profile.Name ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(name))
            {
                foreach (var path in ListRecentProjects())
                {
                    try
                    {
                        var folder = Path.GetFileName(path.Trim().TrimEnd('\\', '/'));
                        if (string.Equals(folder, name, StringComparison.OrdinalIgnoreCase))
                        {
                            return path;
                        }
                    }
                    catch
                    {
                        // ignore bad paths
                    }
                }
            }

            return ResolveInboundProjectPath(_config.LoadGlobalConfig());
        }

        private JObject TerminalInlineKeyboard(long chatId)
        {
            var projectPath = ResolveTerminalProjectPath(chatId);
            var rows = new List<IReadOnlyList<(string Text, string Data)>>();
            foreach (var preset in TelegramTerminalCommandStore.ResolveForProject(projectPath))
            {
                var label = preset.ButtonLabel;
                if (label.Length > 48)
                {
                    label = label[..45] + "…";
                }

                rows.Add(new[] { (label, CallbackTermCmdPrefix + preset.Id) });
            }

            rows.Add(new[] { (Loc.T("telegram.kbTerminalExit"), CallbackTermClose) });
            return TelegramMarkup.InlineRows(rows);
        }

        private static string FormatShellBlock(
            string command,
            string? output,
            string? cwd,
            bool stillRunning = false,
            int? exitCode = null)
        {
            var cmd = (command ?? string.Empty).Trim();
            var statusIcon = stillRunning
                ? "⏳"
                : exitCode switch
                {
                    0 => "✅",
                    not null => "❌",
                    _ => "💻"
                };
            var exitBadge = !stillRunning && exitCode is int rc && rc != 0
                ? $" <i>(exit {rc})</i>"
                : string.Empty;

            var header = $"{statusIcon} <code>{TelegramMarkup.Html(cmd)}</code>{exitBadge}";
            var where = (cwd ?? string.Empty).Trim();
            var footer = where.Length > 0
                ? $"\n📁 <code>{TelegramMarkup.Html(where)}</code>"
                : string.Empty;

            var text = (output ?? string.Empty).Trim('\r', '\n');
            if (string.IsNullOrWhiteSpace(text))
            {
                return header + "\n<i>(no output)</i>" + footer;
            }

            // Leave safe room under Telegram's 4096-char HTML limit (accounting for &lt;/&gt;/&amp; expansion).
            var budget = Math.Max(400, 3900 - header.Length - footer.Length - "<pre></pre>\n".Length);
            var clipped = TrimTerminalOutputForHtml(text, budget);
            return header + "\n<pre>" + clipped + "</pre>" + footer;
        }

        private static string TrimTerminalOutputForHtml(string output, int maxHtmlChars)
        {
            var escaped = TelegramMarkup.Html(output);
            if (escaped.Length <= maxHtmlChars)
            {
                return escaped;
            }

            // Keep head + tail so both the start and the final result/error are visible.
            const string sep = "\n… (output trimmed) …\n";
            var headBudget = Math.Min(450, maxHtmlChars / 4);
            var tailBudget = Math.Max(200, maxHtmlChars - headBudget - sep.Length);

            var rawHead = TakeFitPrefix(output, headBudget);
            var rawTail = TakeFitSuffix(output, tailBudget);
            return TelegramMarkup.Html(rawHead) + sep + TelegramMarkup.Html(rawTail);
        }

        private static string TakeFitPrefix(string text, int maxHtmlChars)
        {
            var len = Math.Min(text.Length, maxHtmlChars);
            while (len > 0 && TelegramMarkup.Html(text[..len]).Length > maxHtmlChars)
            {
                len = Math.Max(0, len - Math.Max(16, (TelegramMarkup.Html(text[..len]).Length - maxHtmlChars) / 2));
            }

            var nl = len < text.Length ? text.LastIndexOf('\n', Math.Max(0, len - 1)) : -1;
            return nl > len / 2 ? text[..nl] : text[..len];
        }

        private static string TakeFitSuffix(string text, int maxHtmlChars)
        {
            var len = Math.Min(text.Length, maxHtmlChars);
            while (len > 0 && TelegramMarkup.Html(text[^len..]).Length > maxHtmlChars)
            {
                len = Math.Max(0, len - Math.Max(16, (TelegramMarkup.Html(text[^len..]).Length - maxHtmlChars) / 2));
            }

            var start = text.Length - len;
            var nl = start > 0 ? text.IndexOf('\n', start) : -1;
            return nl >= 0 && nl < text.Length - 1 && (text.Length - nl - 1) > len / 2
                ? text[(nl + 1)..]
                : text[start..];
        }

        private static bool IsEngineCommand(string text)
            => MatchesCommand(
                text,
                "/engine",
                "telegram.kbEngine",
                "telegram.btnEngine",
                "engine",
                "موتور",
                "ایجنت");

        private static bool IsClearLocalCommand(string text)
            => MatchesCommand(
                text,
                "/clear",
                "telegram.kbClear",
                "telegram.btnClear",
                "clear",
                "پاک کردن چت",
                "پاک کردن");

        private static bool IsCursorCacheCommand(string text)
            => MatchesCommand(
                   text,
                   "/cursorcache",
                   "telegram.kbCursorCache",
                   "cursorcache",
                   "cursor cache",
                   "کش کورسر",
                   "کش کرسر",
                   "پاکسازی کرسر")
               || MatchesCommand(text, "/cursorclean", "cursorclean");

        private static bool IsWipeTelegramCommand(string text)
            => MatchesCommand(
                text,
                "/wipe",
                "telegram.kbWipeTelegram",
                "telegram.btnWipeTelegram",
                "wipe",
                "پاک تلگرام",
                "پاک کردن تلگرام");

        private static bool IsRestartAgentCommand(string text)
            => MatchesCommand(
                text,
                "/restart",
                "telegram.kbRestartAgent",
                "telegram.btnRestartAgent",
                "restart",
                "ریستارت",
                "ریستارت ایجنت");

        private static bool IsStopAgentCommand(string text)
            => MatchesCommand(
                text,
                "/stop",
                "telegram.btnStopAgent",
                "stop",
                "توقف",
                "استاپ",
                "بایست");

        private static bool IsModelCommand(string text)
            => MatchesCommand(
                text,
                "/models",
                "telegram.kbModel",
                "telegram.btnModel",
                "model",
                "مدل");

        private static bool MatchesCommand(string text, string slash, params string[] labels)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            if (text.StartsWith(slash, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var normalized = NormalizeButton(text);
            foreach (var label in labels)
            {
                var resolved = label.StartsWith("telegram.", StringComparison.Ordinal)
                    ? Loc.T(label)
                    : label;
                if (string.Equals(normalized, NormalizeButton(resolved), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string NormalizeButton(string value)
        {
            var chars = (value ?? string.Empty)
                .Trim()
                .Replace("📂", "")
                .Replace("ℹ️", "")
                .Replace("●", "")
                .Replace("✅", "")
                .Replace("🚀", "")
                .Replace("🧹", "")
                .Replace("🗑", "")
                .Replace("♻️", "")
                .Replace("🧠", "")
                .Replace("👁", "")
                .Replace("⚙️", "")
                .Trim();
            return chars;
        }
    }
}
