using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GitDeployPro.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GitDeployPro.Services.Telegram
{
    /// <summary>
    /// Isolated per-rule execution queue for Telegram Ops groups.
    /// Supports both AgentDirect and StructuredJsonWebhook modes on Cursor and Claude
    /// without mutating private-chat LastChatId or TelegramActiveProjectPath.
    /// </summary>
    public sealed class TelegramGroupOpsRunner
    {
        public static TelegramGroupOpsRunner Instance { get; } = new();

        private static readonly Regex RulePromptSetRegex = new(
            @"\[\[RULE_PROMPT_SET\]\]([\s\S]*?)\[\[/RULE_PROMPT_SET\]\]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RulePromptAddRegex = new(
            @"\[\[RULE_PROMPT_ADD\]\]([\s\S]*?)\[\[/RULE_PROMPT_ADD\]\]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private const int MaxInstructionsChars = 65536;
        /// <summary>
        /// Caps simultaneous CLI/AI processes across all Ops groups so 10+ active groups
        /// never spawn 10+ Node/CLI processes at once and saturate local CPU/RAM.
        /// </summary>
        public const int MaxConcurrentAiProcesses = 2;

        private readonly ConcurrentDictionary<string, byte> _workers = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<OpsTurn>> _queues =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _turnCts =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _globalAiGate = new(MaxConcurrentAiProcesses, MaxConcurrentAiProcesses);
        private readonly TelegramBotClient _reactionClient = new();
        private readonly object _stateGate = new();
        private readonly HttpClient _http = new()
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        private TelegramGroupOpsRunner()
        {
        }

        public void Enqueue(
            TelegramGroupRule rule,
            string botToken,
            TelegramIncomingUpdate update,
            string bodyText,
            string? photoPath,
            string? attachmentPath,
            string? attachmentName)
        {
            if (rule == null || string.IsNullOrWhiteSpace(botToken) || update == null)
            {
                return;
            }

            var ruleSnapshot = TelegramGroupRuleStore.Clone(rule);
            var key = "rule:" + ruleSnapshot.Id;
            var queue = _queues.GetOrAdd(key, _ => new ConcurrentQueue<OpsTurn>());
            var turn = new OpsTurn(
                ruleSnapshot,
                botToken.Trim(),
                update,
                bodyText ?? string.Empty,
                photoPath ?? string.Empty,
                attachmentPath ?? string.Empty,
                attachmentName ?? string.Empty);
            queue.Enqueue(turn);

            // Immediate visual ack in group so sender knows the bot received the message.
            TryReactFireAndForget(turn, "👀");

            if (!_workers.TryAdd(key, 0))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        while (queue.TryDequeue(out var turn))
                        {
                            var cts = new CancellationTokenSource();
                            _turnCts[key] = cts;
                            try
                            {
                                await ProcessTurnAsync(turn, cts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                SaveRuleStatus(turn.Rule.Id, null, null, "Cancelled");
                            }
                            catch (Exception ex)
                            {
                                SaveRuleStatus(turn.Rule.Id, null, null, "Error: " + Truncate(ex.Message, 200));
                                SendGroupReply(
                                    turn,
                                    $"❌ خطا در پردازش پیام: {EscapeBasic(Truncate(ex.Message, 300))}",
                                    isHtml: false);
                            }
                            finally
                            {
                                _turnCts.TryRemove(key, out _);
                                cts.Dispose();
                            }
                        }

                        _workers.TryRemove(key, out _);
                        if (queue.IsEmpty)
                        {
                            break;
                        }

                        if (!_workers.TryAdd(key, 0))
                        {
                            break;
                        }
                    }
                }
                catch
                {
                    _workers.TryRemove(key, out _);
                }
            });
        }

        public void Shutdown()
        {
            foreach (var key in _turnCts.Keys.ToList())
            {
                if (_turnCts.TryRemove(key, out var cts))
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private async Task ProcessTurnAsync(OpsTurn turn, CancellationToken cancellationToken)
        {
            var rule = turn.Rule;
            if (rule.SendWorkingNotice)
            {
                SendGroupReply(turn, "⏳ در حال بررسی...", isHtml: false);
            }

            var engine = ResolveEngine(rule);
            var workspace = ResolveWorkspace(rule);
            var state = LoadRuleState(rule.Id);
            var resumeSessionId = rule.StatelessPerMessage
                ? null
                : engine switch
                {
                    AgentEngineKind.Claude => state.ClaudeSessionId,
                    AgentEngineKind.Google => state.GoogleSessionId,
                    _ => state.CursorSessionId
                };

            var isResuming = !string.IsNullOrWhiteSpace(resumeSessionId);
            var prompt = BuildOpsPrompt(turn, workspace, isResuming);

            AgentRunResult run;
            await _globalAiGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                run = await RunEngineAsync(
                        engine,
                        workspace,
                        prompt,
                        rule.ModelOverride,
                        resumeSessionId,
                        cancellationToken)
                    .ConfigureAwait(false);

                // If stateful resume failed, drop stale session and retry once cleanly.
                if (isResuming && run.ExitCode != 0 && LooksLikeSessionFailure(run.Output))
                {
                    ClearRuleSession(rule.Id, engine);
                    prompt = BuildOpsPrompt(turn, workspace, isResuming: false);
                    run = await RunEngineAsync(
                            engine,
                            workspace,
                            prompt,
                            rule.ModelOverride,
                            resumeSessionId: null,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                _globalAiGate.Release();
            }

            if (!rule.StatelessPerMessage && run.ExitCode == 0 && !string.IsNullOrWhiteSpace(run.SessionId))
            {
                SaveRuleStatus(
                    rule.Id,
                    engine == AgentEngineKind.Cursor ? run.SessionId : null,
                    engine == AgentEngineKind.Claude ? run.SessionId : null,
                    "OK",
                    engine == AgentEngineKind.Google ? run.SessionId : null);
            }

            if (rule.ExecutionMode == TelegramGroupExecutionMode.StructuredJsonWebhook)
            {
                await HandleStructuredWebhookResultAsync(turn, run, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                HandleAgentDirectResult(turn, run);
            }
        }

        private static AgentEngineKind ResolveEngine(TelegramGroupRule rule)
        {
            var ov = (rule.EngineOverride ?? string.Empty).Trim();
            if (string.Equals(ov, "claude", StringComparison.OrdinalIgnoreCase))
            {
                return AgentEngineKind.Claude;
            }

            if (string.Equals(ov, "google", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ov, "gemini", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ov, "agy", StringComparison.OrdinalIgnoreCase))
            {
                return AgentEngineKind.Google;
            }

            if (string.Equals(ov, "cursor", StringComparison.OrdinalIgnoreCase))
            {
                return AgentEngineKind.Cursor;
            }

            return AgentFacade.GetActiveEngine();
        }

        private static string ResolveWorkspace(TelegramGroupRule rule)
        {
            var projectPath = (rule.ProjectPath ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath))
            {
                return projectPath;
            }

            return TelegramPaths.RuleWorkspaceFolder(rule.Id);
        }

        private static async Task<AgentRunResult> RunEngineAsync(
            AgentEngineKind engine,
            string workspace,
            string prompt,
            string? modelOverride,
            string? resumeSessionId,
            CancellationToken cancellationToken)
        {
            if (engine == AgentEngineKind.Google)
            {
                return await GoogleAgentBridge.Instance
                    .RunOneShotIsolatedAsync(
                        workspace,
                        prompt,
                        modelOverride,
                        resumeSessionId,
                        onProgress: null,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (engine == AgentEngineKind.Claude)
            {
                return await ClaudeAgentBridge.Instance
                    .RunOneShotIsolatedAsync(
                        workspace,
                        prompt,
                        modelOverride,
                        resumeSessionId,
                        onProgress: null,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return await CursorAgentBridge.Instance
                .RunOneShotIsolatedAsync(
                    workspace,
                    prompt,
                    modelOverride,
                    resumeSessionId,
                    onProgress: null,
                    onSessionId: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        private void HandleAgentDirectResult(OpsTurn turn, AgentRunResult run)
        {
            var raw = (run.Output ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                SaveRuleStatus(turn.Rule.Id, null, null, "Empty AI output");
                if (run.ExitCode != 0)
                {
                    SendGroupReply(turn, "❌ پاسخی از موتور هوش مصنوعی دریافت نشد.", isHtml: false);
                }

                return;
            }

            raw = ProcessRulePromptMutations(turn, raw);
            if (string.IsNullOrWhiteSpace(raw))
            {
                raw = "✅ قوانین گروه به‌روزرسانی شد.";
            }

            var formatted = TelegramAgentReplyFormatter.Format(raw);
            if (run.ExitCode != 0 && !formatted.StartsWith("❌", StringComparison.Ordinal))
            {
                formatted = "❌ " + formatted;
            }

            SaveRuleStatus(turn.Rule.Id, null, null, run.ExitCode == 0 ? "Replied" : "Agent error");
            TryReactFireAndForget(turn, run.ExitCode == 0 ? "👍" : null);
            SendGroupReply(turn, formatted, isHtml: true);
        }

        private async Task HandleStructuredWebhookResultAsync(
            OpsTurn turn,
            AgentRunResult run,
            CancellationToken cancellationToken)
        {
            var rule = turn.Rule;
            var raw = (run.Output ?? string.Empty).Trim();

            if (run.ExitCode != 0 && string.IsNullOrWhiteSpace(raw))
            {
                SaveRuleStatus(rule.Id, null, null, $"Agent failed (exit {run.ExitCode})");
                SendGroupReply(turn, "❌ خطا در اجرای موتور هوش مصنوعی.", isHtml: false);
                return;
            }

            if (!TryExtractJsonObject(raw, out var aiJson))
            {
                SaveRuleStatus(rule.Id, null, null, "Invalid JSON from AI");
                TryReactFireAndForget(turn, null);
                SendGroupReply(
                    turn,
                    "❌ خروجی هوش مصنوعی به فرمت JSON معتبر نبود و عملیات ثبت نشد.",
                    isHtml: false);
                return;
            }

            // Optional skip predicate check (e.g. "is_relevant": false or "is_receipt": false).
            var skipField = (rule.WebhookSkipPredicateField ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(skipField) && aiJson.TryGetValue(skipField, StringComparison.OrdinalIgnoreCase, out var flagToken))
            {
                if (IsFalsyToken(flagToken))
                {
                    SaveRuleStatus(rule.Id, null, null, $"Skipped ({skipField}=false)");
                    TryReactFireAndForget(turn, null);
                    var skipReply = ReadOptionalString(aiJson, "skip_reply", "reply_text");
                    if (!string.IsNullOrWhiteSpace(skipReply))
                    {
                        SendGroupReply(turn, skipReply, isHtml: false);
                    }

                    return;
                }
            }

            var webhookUrl = (rule.WebhookUrl ?? string.Empty).Trim();
            if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                SaveRuleStatus(rule.Id, null, null, "Invalid WebhookUrl");
                SendGroupReply(turn, "❌ آدرس Webhook در تنظیمات این گروه معتبر نیست.", isHtml: false);
                return;
            }

            var telegramMeta = BuildTelegramMetaJson(turn);
            var staticMeta = TryParseStaticFields(rule.WebhookStaticFieldsJson);

            var filePath = ResolveAttachmentPath(turn);
            var sendMultipart = rule.WebhookSendAttachment
                                && !string.IsNullOrWhiteSpace(filePath)
                                && File.Exists(filePath);

            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            ApplyWebhookAuthHeader(request, rule);

            FileStream? fileStream = null;
            try
            {
                if (sendMultipart)
                {
                    var form = new MultipartFormDataContent();
                    form.Add(new StringContent(aiJson.ToString(Formatting.None), Encoding.UTF8, "application/json"), "ai_json");
                    form.Add(new StringContent(telegramMeta.ToString(Formatting.None), Encoding.UTF8, "application/json"), "telegram_json");
                    if (staticMeta != null)
                    {
                        form.Add(new StringContent(staticMeta.ToString(Formatting.None), Encoding.UTF8, "application/json"), "static_json");
                    }

                    fileStream = File.OpenRead(filePath!);
                    var fileContent = new StreamContent(fileStream);
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue(GuessMimeType(filePath!, turn.Update.DocumentMimeType));
                    var uploadName = !string.IsNullOrWhiteSpace(turn.AttachmentName)
                        ? turn.AttachmentName
                        : Path.GetFileName(filePath!);
                    form.Add(fileContent, "file", uploadName);
                    request.Content = form;
                }
                else
                {
                    var envelope = new JObject
                    {
                        ["ai"] = aiJson,
                        ["telegram"] = telegramMeta
                    };
                    if (staticMeta != null)
                    {
                        envelope["static"] = staticMeta;
                    }

                    request.Content = new StringContent(envelope.ToString(Formatting.None), Encoding.UTF8, "application/json");
                }

                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var respBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                JObject? respJson = null;
                if (!string.IsNullOrWhiteSpace(respBody))
                {
                    TryExtractJsonObject(respBody, out respJson);
                }

                if (response.IsSuccessStatusCode)
                {
                    var replyText = BuildWebhookSuccessReply(rule, aiJson, respJson);
                    SaveRuleStatus(rule.Id, null, null, $"Webhook {(int)response.StatusCode} OK");
                    TryReactFireAndForget(turn, "👍");
                    if (!string.IsNullOrWhiteSpace(replyText))
                    {
                        SendGroupReply(turn, replyText, isHtml: true);
                    }
                }
                else
                {
                    var serverMsg = ReadOptionalString(respJson, "reply", "message", "error", "detail");
                    var errText = string.IsNullOrWhiteSpace(serverMsg)
                        ? $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})"
                        : serverMsg;
                    SaveRuleStatus(rule.Id, null, null, $"Webhook {(int)response.StatusCode}: {Truncate(errText, 160)}");
                    TryReactFireAndForget(turn, null);
                    SendGroupReply(turn, $"❌ ثبت ناموفق: {Truncate(errText, 350)}", isHtml: false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SaveRuleStatus(rule.Id, null, null, "Webhook error: " + Truncate(ex.Message, 160));
                SendGroupReply(turn, $"❌ خطا در ارتباط با وب‌هوک: {Truncate(ex.Message, 300)}", isHtml: false);
            }
            finally
            {
                fileStream?.Dispose();
            }
        }

        private string BuildOpsPrompt(OpsTurn turn, string workspace, bool isResuming)
        {
            var rule = turn.Rule;
            var sb = new StringBuilder();

            if (!isResuming)
            {
                sb.AppendLine("ROLE & CONTEXT:");
                sb.AppendLine($"- You are an automated Telegram Group Ops agent for rule: {rule.Title}");
                if (!string.IsNullOrWhiteSpace(rule.ProjectPath) && Directory.Exists(rule.ProjectPath))
                {
                    sb.AppendLine($"- Bound project workspace: {rule.ProjectPath}");
                }
                else
                {
                    sb.AppendLine($"- Isolated workspace: {workspace}");
                }

                sb.AppendLine("- Do NOT greet or introduce yourself. Do NOT modify repository source code unless explicitly instructed below.");
                sb.AppendLine("- Stay strictly within the bound workspace and any explicitly attached files. NEVER inspect %AppData%\\GitDeployPro, global_config.json, or other projects.");
                sb.AppendLine("- If required credentials, tokens, or API details are missing, do NOT waste turns searching unrelated directories — reply concisely stating what is missing.");
                sb.AppendLine();

                var instructions = LoadRuleInstructions(rule);
                if (!string.IsNullOrWhiteSpace(instructions))
                {
                    sb.AppendLine("GROUP RULE INSTRUCTIONS:");
                    sb.AppendLine(instructions);
                    sb.AppendLine();
                }
            }

            if (rule.ExecutionMode == TelegramGroupExecutionMode.StructuredJsonWebhook)
            {
                sb.AppendLine("OUTPUT CONTRACT (STRICT):");
                sb.AppendLine("- Output ONLY a single valid JSON object. No markdown fences, no extra prose before or after.");
                if (!string.IsNullOrWhiteSpace(rule.WebhookSkipPredicateField))
                {
                    sb.AppendLine($"- If this message/attachment should NOT trigger the webhook, set \"{rule.WebhookSkipPredicateField.Trim()}\": false.");
                }

                sb.AppendLine();
            }
            else
            {
                sb.AppendLine("TELEGRAM REPLY RULES:");
                sb.AppendLine("- Format cleanly for Telegram mobile/desktop reading:");
                sb.AppendLine("  • Put each field/item on its own separate line using bullet points (•) and normal spaces.");
                sb.AppendLine("  • Use a blank line between heading, details, and next steps.");
                sb.AppendLine("  • Use Telegram HTML (<b>bold</b>, <i>italic</i>, <code>code</code>) and avoid Markdown **stars**.");
                sb.AppendLine("  • Reply in the same language as the rule/user (e.g. Persian).");
                sb.AppendLine("- Always reply clearly and concisely to every message. Never stay silent; if a message is outside this group's scope, briefly say so.");
                sb.AppendLine();

                if (IsGlobalAdmin(turn.Update.UserId))
                {
                    sb.AppendLine("UPDATING GROUP RULES FROM CHAT (ADMIN ONLY):");
                    sb.AppendLine("- If the user explicitly asks to add, edit, or remove a persistent rule for this group:");
                    sb.AppendLine("  • To append a new rule, include this block anywhere in your reply:");
                    sb.AppendLine("    [[RULE_PROMPT_ADD]]");
                    sb.AppendLine("    • <new rule text>");
                    sb.AppendLine("    [[/RULE_PROMPT_ADD]]");
                    sb.AppendLine("  • To edit or remove existing rules (rewriting the full inline rules cleanly), include:");
                    sb.AppendLine("    [[RULE_PROMPT_SET]]");
                    sb.AppendLine("    <full updated inline rules>");
                    sb.AppendLine("    [[/RULE_PROMPT_SET]]");
                    sb.AppendLine("- GitDeployPro strips these markers and saves the updated rules automatically.");
                    sb.AppendLine("- NEVER emit these markers unless the user explicitly asks to add/edit/remove rules.");
                    if (isResuming && !string.IsNullOrWhiteSpace(rule.SystemPrompt))
                    {
                        sb.AppendLine("- Current inline rules (for reference if editing/removing):");
                        sb.AppendLine(rule.SystemPrompt.Trim());
                    }

                    sb.AppendLine();
                }
            }

            sb.AppendLine("INCOMING TELEGRAM MESSAGE:");
            sb.AppendLine($"- ChatId: {turn.Update.ChatId}");
            if (turn.Update.MessageThreadId is > 0)
            {
                sb.AppendLine($"- TopicId: {turn.Update.MessageThreadId.Value}");
            }

            sb.AppendLine($"- MessageId: {turn.Update.MessageId}");
            sb.AppendLine($"- Sender: {turn.Update.UserName} (UserId: {turn.Update.UserId})");

            if (!string.IsNullOrWhiteSpace(turn.BodyText))
            {
                sb.AppendLine("- Text/Caption:");
                sb.AppendLine(turn.BodyText);
            }
            else
            {
                sb.AppendLine("- Text/Caption: (none)");
            }

            var hasPhoto = !string.IsNullOrWhiteSpace(turn.PhotoPath) && File.Exists(turn.PhotoPath);
            var hasAttachment = !string.IsNullOrWhiteSpace(turn.AttachmentPath) && File.Exists(turn.AttachmentPath);
            if (hasPhoto)
            {
                sb.AppendLine($"- Attached image file (open and inspect it): {turn.PhotoPath}");
            }

            if (hasAttachment && !string.Equals(turn.AttachmentPath, turn.PhotoPath, StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine($"- Attached file ({turn.AttachmentName}): {turn.AttachmentPath}");
            }

            return sb.ToString();
        }

        private static string LoadRuleInstructions(TelegramGroupRule rule)
        {
            var sb = new StringBuilder();

            var fileRef = (rule.InstructionsFilePath ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(fileRef))
            {
                string? resolvedPath = null;
                if (Path.IsPathRooted(fileRef))
                {
                    resolvedPath = fileRef;
                }
                else if (!string.IsNullOrWhiteSpace(rule.ProjectPath))
                {
                    resolvedPath = Path.Combine(rule.ProjectPath, fileRef);
                }

                if (!string.IsNullOrWhiteSpace(resolvedPath) && File.Exists(resolvedPath))
                {
                    try
                    {
                        var content = File.ReadAllText(resolvedPath, Encoding.UTF8).Trim();
                        if (content.Length > MaxInstructionsChars)
                        {
                            content = content[..MaxInstructionsChars];
                        }

                        if (!string.IsNullOrWhiteSpace(content))
                        {
                            sb.AppendLine(content);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(rule.SystemPrompt))
            {
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                sb.AppendLine(rule.SystemPrompt.Trim());
            }

            return sb.ToString().Trim();
        }

        private static JObject BuildTelegramMetaJson(OpsTurn turn)
        {
            var meta = new JObject
            {
                ["rule_id"] = turn.Rule.Id,
                ["rule_title"] = turn.Rule.Title,
                ["chat_id"] = turn.Update.ChatId,
                ["chat_type"] = turn.Update.ChatType,
                ["message_id"] = turn.Update.MessageId,
                ["user_id"] = turn.Update.UserId,
                ["username"] = turn.Update.UserName,
                ["text"] = turn.Update.Text,
                ["caption"] = turn.Update.Caption,
                ["body"] = turn.BodyText,
                ["media_group_id"] = turn.Update.MediaGroupId,
                ["file_name"] = turn.AttachmentName,
                ["mime_type"] = turn.Update.DocumentMimeType
            };

            if (turn.Update.MessageThreadId is > 0)
            {
                meta["message_thread_id"] = turn.Update.MessageThreadId.Value;
            }

            return meta;
        }

        private static JToken? TryParseStaticFields(string? json)
        {
            var raw = (json ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            try
            {
                return JToken.Parse(raw);
            }
            catch
            {
                return null;
            }
        }

        private static string? ResolveAttachmentPath(OpsTurn turn)
        {
            if (!string.IsNullOrWhiteSpace(turn.AttachmentPath) && File.Exists(turn.AttachmentPath))
            {
                return turn.AttachmentPath;
            }

            if (!string.IsNullOrWhiteSpace(turn.PhotoPath) && File.Exists(turn.PhotoPath))
            {
                return turn.PhotoPath;
            }

            return null;
        }

        private static void ApplyWebhookAuthHeader(HttpRequestMessage request, TelegramGroupRule rule)
        {
            var token = EncryptionService.Decrypt(rule.WebhookAuthTokenEncrypted);
            if (string.IsNullOrWhiteSpace(token))
            {
                return;
            }

            var headerName = string.IsNullOrWhiteSpace(rule.WebhookAuthHeader)
                ? "Authorization"
                : rule.WebhookAuthHeader.Trim();
            request.Headers.TryAddWithoutValidation(headerName, token.Trim());
        }

        private static string BuildWebhookSuccessReply(TelegramGroupRule rule, JObject aiJson, JObject? respJson)
        {
            var fromServer = ReadOptionalString(respJson, "reply", "telegram_reply", "message");
            if (!string.IsNullOrWhiteSpace(fromServer))
            {
                return fromServer;
            }

            var template = (rule.WebhookSuccessReplyTemplate ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(template))
            {
                return RenderTemplate(template, respJson, aiJson);
            }

            return "✅ ثبت شد.";
        }

        private static string RenderTemplate(string template, JObject? primary, JObject? fallback)
        {
            return Regex.Replace(template, @"\{([A-Za-z0-9_.-]+)\}", match =>
            {
                var key = match.Groups[1].Value;
                var val = ReadPathValue(primary, key) ?? ReadPathValue(fallback, key);
                return val ?? match.Value;
            });
        }

        private static string? ReadPathValue(JObject? obj, string key)
        {
            if (obj == null || string.IsNullOrWhiteSpace(key))
            {
                return null;
            }

            var token = obj.SelectToken(key) ?? obj.GetValue(key, StringComparison.OrdinalIgnoreCase);
            if (token == null || token.Type == JTokenType.Null)
            {
                return null;
            }

            return token.Type == JTokenType.String ? token.Value<string>() : token.ToString(Formatting.None);
        }

        private static string? ReadOptionalString(JObject? obj, params string[] keys)
        {
            if (obj == null)
            {
                return null;
            }

            foreach (var key in keys)
            {
                var tok = obj.GetValue(key, StringComparison.OrdinalIgnoreCase);
                if (tok != null && tok.Type == JTokenType.String)
                {
                    var val = (tok.Value<string>() ?? string.Empty).Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        return val;
                    }
                }
            }

            return null;
        }

        private static bool IsFalsyToken(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null)
            {
                return true;
            }

            if (token.Type == JTokenType.Boolean)
            {
                return !token.Value<bool>();
            }

            if (token.Type == JTokenType.Integer)
            {
                return token.Value<long>() == 0;
            }

            var s = token.ToString().Trim();
            return string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(s, "0", StringComparison.Ordinal)
                   || string.Equals(s, "no", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryExtractJsonObject(string raw, out JObject result)
        {
            result = new JObject();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var trimmed = raw.Trim();

            // 1. Direct parse
            if (TryParseJObject(trimmed, out result))
            {
                return true;
            }

            // 2. Code fence ```json ... ```
            var fenceMatch = Regex.Match(trimmed, @"```(?:json)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase);
            if (fenceMatch.Success && TryParseJObject(fenceMatch.Groups[1].Value, out result))
            {
                return true;
            }

            // 3. Outermost { ... }
            var firstBrace = trimmed.IndexOf('{');
            var lastBrace = trimmed.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                var slice = trimmed.Substring(firstBrace, lastBrace - firstBrace + 1);
                if (TryParseJObject(slice, out result))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryParseJObject(string candidate, out JObject obj)
        {
            obj = new JObject();
            try
            {
                var token = JToken.Parse(candidate);
                if (token is JObject jo)
                {
                    obj = jo;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool LooksLikeSessionFailure(string? output)
        {
            var text = output ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;
            }

            return text.Contains("No conversation found", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("session not found", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("No such session", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("Invalid session", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("not a valid session", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsGlobalAdmin(long userId)
        {
            if (userId <= 0)
            {
                return false;
            }

            try
            {
                var allowed = new ConfigurationService().LoadGlobalConfig().TelegramAllowedUserIds ?? string.Empty;
                var parts = allowed.Split(new[] { ',', ';', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    if (long.TryParse(part.Trim(), out var id) && id == userId)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private string ProcessRulePromptMutations(OpsTurn turn, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            var hasSet = RulePromptSetRegex.IsMatch(raw);
            var hasAdd = RulePromptAddRegex.IsMatch(raw);
            if (!hasSet && !hasAdd)
            {
                return raw;
            }

            if (IsGlobalAdmin(turn.Update.UserId))
            {
                try
                {
                    var all = TelegramGroupRuleStore.LoadAll();
                    var idx = all.FindIndex(r =>
                        string.Equals(r.Id, turn.Rule.Id, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0)
                    {
                        var updatedPrompt = all[idx].SystemPrompt ?? string.Empty;

                        if (hasSet)
                        {
                            var matches = RulePromptSetRegex.Matches(raw);
                            var last = matches[matches.Count - 1];
                            updatedPrompt = last.Groups[1].Value.Trim();
                        }

                        if (hasAdd)
                        {
                            foreach (Match m in RulePromptAddRegex.Matches(raw))
                            {
                                var addition = m.Groups[1].Value.Trim();
                                if (string.IsNullOrWhiteSpace(addition))
                                {
                                    continue;
                                }

                                updatedPrompt = string.IsNullOrWhiteSpace(updatedPrompt)
                                    ? addition
                                    : updatedPrompt.TrimEnd() + Environment.NewLine + addition;
                            }
                        }

                        all[idx].SystemPrompt = updatedPrompt;
                        TelegramGroupRuleStore.SaveAll(all);
                        SaveRuleStatus(turn.Rule.Id, null, null, "Rules updated from chat");
                    }
                }
                catch
                {
                }
            }

            var cleaned = RulePromptSetRegex.Replace(raw, string.Empty);
            cleaned = RulePromptAddRegex.Replace(cleaned, string.Empty);
            return cleaned.Trim();
        }

        private void TryReactFireAndForget(OpsTurn turn, string? emoji)
        {
            if (turn.Update.MessageId <= 0 || turn.Update.ChatId == 0 || string.IsNullOrWhiteSpace(turn.BotToken))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await _reactionClient
                        .SetMessageReactionAsync(turn.BotToken, turn.Update.ChatId, turn.Update.MessageId, emoji, cts.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                }
            });
        }

        private static void SendGroupReply(OpsTurn turn, string text, bool isHtml)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            var replyToId = turn.Rule.ReplyToTriggerMessage && turn.Update.MessageId > 0
                ? turn.Update.MessageId
                : (long?)null;
            var threadId = turn.Update.MessageThreadId is > 0
                ? turn.Update.MessageThreadId
                : turn.Rule.MessageThreadId;

            const int maxLen = 3500;
            var chunks = ChunkText(text, maxLen);
            for (var i = 0; i < chunks.Count; i++)
            {
                var body = isHtml ? TelegramTextFormat.ToTelegramHtml(chunks[i]) : chunks[i];
                TelegramOutboundQueue.Instance.EnqueueText(
                    turn.BotToken,
                    turn.Update.ChatId,
                    projectPath: string.Empty,
                    text: body,
                    replyMarkup: null,
                    parseMode: isHtml ? "HTML" : null,
                    replyToMessageId: i == 0 ? replyToId : null,
                    messageThreadId: threadId);
            }
        }

        private static List<string> ChunkText(string text, int maxLen)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(text))
            {
                return list;
            }

            var remaining = text.Trim();
            while (remaining.Length > maxLen)
            {
                var split = remaining.LastIndexOf('\n', maxLen);
                if (split < maxLen / 3)
                {
                    split = maxLen;
                }

                list.Add(remaining[..split].TrimEnd());
                remaining = remaining[split..].TrimStart();
            }

            if (remaining.Length > 0)
            {
                list.Add(remaining);
            }

            return list;
        }

        private static string GuessMimeType(string path, string? hint)
        {
            if (!string.IsNullOrWhiteSpace(hint) && hint.Contains('/'))
            {
                return hint.Trim();
            }

            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".pdf" => "application/pdf",
                ".txt" => "text/plain",
                ".json" => "application/json",
                _ => "application/octet-stream"
            };
        }

        private static string EscapeBasic(string text) => text ?? string.Empty;

        private static string Truncate(string? text, int max)
        {
            var s = (text ?? string.Empty).Trim();
            return s.Length <= max ? s : s[..max] + "…";
        }

        private RuleRuntimeState LoadRuleState(string ruleId)
        {
            lock (_stateGate)
            {
                try
                {
                    var path = TelegramPaths.RuleStateFile(ruleId);
                    if (File.Exists(path))
                    {
                        var json = File.ReadAllText(path);
                        return JsonConvert.DeserializeObject<RuleRuntimeState>(json) ?? new RuleRuntimeState();
                    }
                }
                catch
                {
                }

                return new RuleRuntimeState();
            }
        }

        private void SaveRuleStatus(string ruleId, string? cursorSessionId, string? claudeSessionId, string status, string? googleSessionId = null)
        {
            lock (_stateGate)
            {
                try
                {
                    var state = LoadRuleState(ruleId);
                    if (!string.IsNullOrWhiteSpace(cursorSessionId))
                    {
                        state.CursorSessionId = cursorSessionId.Trim();
                    }

                    if (!string.IsNullOrWhiteSpace(claudeSessionId))
                    {
                        state.ClaudeSessionId = claudeSessionId.Trim();
                    }

                    if (!string.IsNullOrWhiteSpace(googleSessionId))
                    {
                        state.GoogleSessionId = googleSessionId.Trim();
                    }

                    state.LastRunUtc = DateTime.UtcNow;
                    state.LastStatus = status ?? string.Empty;
                    File.WriteAllText(
                        TelegramPaths.RuleStateFile(ruleId),
                        JsonConvert.SerializeObject(state, Formatting.Indented));
                }
                catch
                {
                }
            }
        }

        private void ClearRuleSession(string ruleId, AgentEngineKind engine)
        {
            lock (_stateGate)
            {
                try
                {
                    var state = LoadRuleState(ruleId);
                    if (engine == AgentEngineKind.Claude)
                    {
                        state.ClaudeSessionId = string.Empty;
                    }
                    else if (engine == AgentEngineKind.Google)
                    {
                        state.GoogleSessionId = string.Empty;
                    }
                    else
                    {
                        state.CursorSessionId = string.Empty;
                    }

                    File.WriteAllText(
                        TelegramPaths.RuleStateFile(ruleId),
                        JsonConvert.SerializeObject(state, Formatting.Indented));
                }
                catch
                {
                }
            }
        }

        private sealed class RuleRuntimeState
        {
            public string CursorSessionId { get; set; } = "";
            public string ClaudeSessionId { get; set; } = "";
            public string GoogleSessionId { get; set; } = "";
            public DateTime? LastRunUtc { get; set; }
            public string LastStatus { get; set; } = "";
        }

        private readonly record struct OpsTurn(
            TelegramGroupRule Rule,
            string BotToken,
            TelegramIncomingUpdate Update,
            string BodyText,
            string PhotoPath,
            string AttachmentPath,
            string AttachmentName);
    }
}
