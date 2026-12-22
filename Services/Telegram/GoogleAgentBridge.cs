using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitDeployPro.Models;
using GitDeployPro.Services.Localization;

namespace GitDeployPro.Services.Telegram
{
    /// <summary>
    /// Runs Google Antigravity CLI (<c>agy -p</c>) turns with a per-project queue, mirroring replies to Telegram.
    /// Default model: <c>gemini-helium</c> with effort <c>medium</c>.
    /// </summary>
    public sealed class GoogleAgentBridge : IAgentDriver
    {
        public static GoogleAgentBridge Instance { get; } = new();

        public AgentEngineKind Kind => AgentEngineKind.Google;

        public string DisplayName => "Google AI";

        private readonly ConcurrentDictionary<string, byte> _workers = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<PendingTurn>> _queues =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _turnCts =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly TelegramChatStore _store = TelegramChatStore.Instance;
        private readonly ConfigurationService _config = new();
        private readonly GoogleCliRunner _runner = new();
        private readonly object _pathCacheGate = new();
        private string? _cachedConfiguredPath;
        private string? _cachedAgyPath;
        private DateTime _pathCacheUtc = DateTime.MinValue;
        private readonly object _telegramProgressGate = new();
        private DateTime _lastTelegramProgressUtc = DateTime.MinValue;

        private GoogleAgentBridge()
        {
        }

        public void EnqueueUserTurn(
            string projectPath,
            string text,
            string? photoPath,
            TelegramReplyTarget? replyTarget = null)
        {
            if (string.IsNullOrWhiteSpace(projectPath) || TelegramPaths.IsUnassigned(projectPath))
            {
                return;
            }

            var config = _config.LoadGlobalConfig();
            if (!config.GoogleAgentEnabled)
            {
                PostStatus(projectPath, Loc.T("google.disabled"));
                return;
            }

            var promptText = (text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(promptText) && string.IsNullOrWhiteSpace(photoPath))
            {
                return;
            }

            var key = TelegramPaths.ToProjectKey(projectPath);
            var queue = _queues.GetOrAdd(key, _ => new ConcurrentQueue<PendingTurn>());
            queue.Enqueue(new PendingTurn(projectPath, promptText, photoPath, replyTarget));

            if (!_workers.TryAdd(key, 0))
            {
                var notice = Loc.T("cursor.queued", queue.Count);
                PostStatus(projectPath, notice);
                NotifyTelegramWorking(projectPath, notice, replyTarget);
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
                            using var turnCts = BeginTurnCts(key);
                            try
                            {
                                await RunTurnAsync(turn.ProjectPath, turn.Text, turn.PhotoPath, turn.ReplyTarget, turnCts.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                PostStatus(turn.ProjectPath, Loc.T("cursor.cancelled"));
                            }
                            catch (Exception ex)
                            {
                                PostStatus(turn.ProjectPath, Loc.T("google.failed", ex.Message));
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

        public async Task<AgentRunResult> RunOneShotIsolatedAsync(
            string workspace,
            string prompt,
            string? modelOverride,
            string? resumeSessionId,
            Action<string>? onProgress,
            CancellationToken cancellationToken)
        {
            var config = _config.LoadGlobalConfig();
            var exe = ResolveAgyExecutable(config.GoogleCliPath);
            if (string.IsNullOrWhiteSpace(exe))
            {
                return new AgentRunResult
                {
                    Output = Loc.T("google.agentMissing"),
                    ExitCode = -1,
                    Source = "google"
                };
            }

            var model = !string.IsNullOrWhiteSpace(modelOverride)
                ? modelOverride.Trim()
                : (config.GoogleAgentModel ?? string.Empty).Trim();
            var timeout = config.GetGoogleAgentTurnTimeout();

            return await _runner.RunAsync(
                    exe,
                    workspace,
                    prompt,
                    model,
                    config.GoogleAgentEffort,
                    string.IsNullOrWhiteSpace(resumeSessionId) ? null : resumeSessionId.Trim(),
                    config.GooglePermissionMode,
                    timeout,
                    onProgress,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        public void PrewarmForProject(string projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath) || TelegramPaths.IsUnassigned(projectPath))
            {
                return;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    ResolveAgyExecutable(_config.LoadGlobalConfig().GoogleCliPath);
                }
                catch
                {
                }
            });
        }

        public bool CancelCurrentTurn(string projectPath)
        {
            var key = TelegramPaths.ToProjectKey(projectPath);
            if (_turnCts.TryGetValue(key, out var cts))
            {
                try
                {
                    cts.Cancel();
                    return true;
                }
                catch
                {
                }
            }

            return false;
        }

        public bool StopTurn(string projectPath)
        {
            var key = TelegramPaths.ToProjectKey(projectPath);
            if (_queues.TryGetValue(key, out var queue))
            {
                while (queue.TryDequeue(out _))
                {
                }
            }

            return CancelCurrentTurn(projectPath);
        }

        public void RestartProjectAgent(string projectPath, string? reason = null)
        {
            StopTurn(projectPath);
            _store.ClearGoogleSession(projectPath);
            PostStatus(
                projectPath,
                string.IsNullOrWhiteSpace(reason)
                    ? Loc.T("google.restarted")
                    : Loc.T("google.restartedReason", reason));
            PrewarmForProject(projectPath);
        }

        public void SetModelAndRestart(string projectPath, string? modelId)
        {
            var (resolvedModel, resolvedEffort) = GoogleCliRunner.ResolveModelAndEffort(modelId, null);

            _config.UpdateGlobalConfig(cfg =>
            {
                cfg.GoogleAgentModel = resolvedModel;
                cfg.GoogleAgentEffort = resolvedEffort;
            });

            var label = $"{resolvedModel} ({resolvedEffort})";
            RestartProjectAgent(projectPath, Loc.T("cursor.modelSet", label));
        }

        public CursorAgentStatusInfo GetAgentStatus(string projectPath)
        {
            var config = _config.LoadGlobalConfig();
            var key = TelegramPaths.ToProjectKey(projectPath);
            var queueDepth = _queues.TryGetValue(key, out var q) ? q.Count : 0;
            var thread = _store.LoadThread(projectPath);
            var session = thread.GoogleSessionId ?? string.Empty;
            var (resolvedModel, resolvedEffort) = GoogleCliRunner.ResolveModelAndEffort(
                config.GoogleAgentModel,
                config.GoogleAgentEffort);

            AgentTokenUsage? lastUsage = null;
            if (!string.IsNullOrWhiteSpace(thread.LastUsageSource)
                || thread.LastUsageInputTokens > 0
                || thread.LastUsageOutputTokens > 0)
            {
                lastUsage = new AgentTokenUsage
                {
                    Available = true,
                    InputTokens = thread.LastUsageInputTokens,
                    OutputTokens = thread.LastUsageOutputTokens,
                    CacheReadTokens = thread.LastUsageCacheReadTokens,
                    CacheWriteTokens = thread.LastUsageCacheWriteTokens,
                    Source = thread.LastUsageSource
                };
            }

            var sessionUsage = new AgentTokenUsage
            {
                Available = thread.SessionUsageInputTokens > 0
                            || thread.SessionUsageOutputTokens > 0
                            || thread.SessionUsageCacheReadTokens > 0
                            || thread.SessionUsageCacheWriteTokens > 0,
                InputTokens = thread.SessionUsageInputTokens,
                OutputTokens = thread.SessionUsageOutputTokens,
                CacheReadTokens = thread.SessionUsageCacheReadTokens,
                CacheWriteTokens = thread.SessionUsageCacheWriteTokens,
                Source = "google"
            };

            return new CursorAgentStatusInfo
            {
                Enabled = config.GoogleAgentEnabled,
                DaemonAlive = !string.IsNullOrWhiteSpace(ResolveAgyExecutable(config.GoogleCliPath)),
                Model = $"{resolvedModel} ({resolvedEffort})",
                QueueDepth = queueDepth,
                TurnBusy = _workers.ContainsKey(key),
                LastActivityUtc = thread.LastUsageUtc,
                SessionHint = string.IsNullOrWhiteSpace(session) ? "none" : TruncateId(session),
                AgentMode = string.IsNullOrWhiteSpace(config.GooglePermissionMode)
                    ? "bypassPermissions"
                    : config.GooglePermissionMode,
                LastUsage = lastUsage,
                SessionUsage = sessionUsage.Available ? sessionUsage : null
            };
        }

        public void InvalidateAfterSettingsSave(string? projectPath = null)
        {
            InvalidatePathCache();
            if (!string.IsNullOrWhiteSpace(projectPath))
            {
                PrewarmForProject(projectPath);
            }
        }

        public void Shutdown()
        {
            foreach (var key in _turnCts.Keys.ToList())
            {
                if (_turnCts.TryGetValue(key, out var cts))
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

        public void InvalidatePathCache()
        {
            lock (_pathCacheGate)
            {
                _cachedConfiguredPath = null;
                _cachedAgyPath = null;
                _pathCacheUtc = DateTime.MinValue;
            }
        }

        public string? ResolveAgyExecutable(string? configuredPath = null)
        {
            lock (_pathCacheGate)
            {
                var cfg = (configuredPath ?? string.Empty).Trim().Trim('"');
                if (_pathCacheUtc > DateTime.UtcNow.AddMinutes(-5)
                    && string.Equals(_cachedConfiguredPath, cfg, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(_cachedAgyPath)
                    && File.Exists(_cachedAgyPath))
                {
                    return _cachedAgyPath;
                }

                string? found = null;
                if (!string.IsNullOrWhiteSpace(cfg) && File.Exists(cfg))
                {
                    found = cfg;
                }
                else
                {
                    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    found = FindOnPath("agy.exe")
                            ?? FirstExisting(
                                Path.Combine(home, ".gemini", "bin", "agy.exe"),
                                Path.Combine(local, "agy", "bin", "agy.exe"),
                                Path.Combine(home, ".local", "bin", "agy.exe"))
                            ?? FindOnPath("agy.cmd");
                }

                _cachedConfiguredPath = cfg;
                _cachedAgyPath = found;
                _pathCacheUtc = DateTime.UtcNow;
                return found;
            }
        }

        private async Task RunTurnAsync(
            string projectPath,
            string text,
            string? photoPath,
            TelegramReplyTarget? replyTarget,
            CancellationToken cancellationToken)
        {
            PostStatus(projectPath, Loc.T("google.started"));
            NotifyTelegramWorking(projectPath, Loc.T("google.started"), replyTarget);
            var config = _config.LoadGlobalConfig();
            var exe = ResolveAgyExecutable(config.GoogleCliPath);
            if (string.IsNullOrWhiteSpace(exe))
            {
                PostStatus(projectPath, Loc.T("google.agentMissing"));
                return;
            }

            var resume = _store.GetGoogleSessionId(projectPath);
            var model = (config.GoogleAgentModel ?? string.Empty).Trim();
            var effort = (config.GoogleAgentEffort ?? string.Empty).Trim();
            var timeout = config.GetGoogleAgentTurnTimeout();
            void OnProgress(string line) => PostProgress(projectPath, line, replyTarget);

            var run = await _runner.RunAsync(
                    exe,
                    projectPath,
                    BuildPrompt(projectPath, text, photoPath, !string.IsNullOrWhiteSpace(resume)),
                    model,
                    effort,
                    string.IsNullOrWhiteSpace(resume) ? null : resume,
                    config.GooglePermissionMode,
                    timeout,
                    OnProgress,
                    cancellationToken)
                .ConfigureAwait(false);

            if (run.ExitCode != 0
                && !string.IsNullOrWhiteSpace(resume)
                && LooksLikeResumeFailure(run.Output))
            {
                _store.ClearGoogleSession(projectPath);
                PostStatus(projectPath, Loc.T("google.resumeRetry"));
                run = await _runner.RunAsync(
                        exe,
                        projectPath,
                        BuildPrompt(projectPath, text, photoPath, resumeSession: false),
                        model,
                        effort,
                        resumeSessionId: null,
                        config.GooglePermissionMode,
                        timeout,
                        OnProgress,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(run.SessionId) && run.ExitCode == 0)
            {
                _store.SetGoogleSessionId(projectPath, run.SessionId);
            }

            string reply;
            if (run.ExitCode != 0 && LooksLikeAuthFailure(run.Output))
            {
                reply = "❌ " + Loc.T("google.notLoggedIn");
            }
            else if (string.IsNullOrWhiteSpace(run.Output))
            {
                reply = Loc.T("google.emptyReply");
            }
            else
            {
                reply = TelegramAgentReplyFormatter.Format(run.Output.Trim());
                if (run.ExitCode != 0 && !reply.StartsWith("❌", StringComparison.Ordinal))
                {
                    reply = "❌ " + reply;
                }
            }

            if (run.Usage is { Available: true } usage)
            {
                _store.RecordCursorUsage(projectPath, usage);
            }

            await PublishAgentReplyAsync(projectPath, reply, replyTarget, cancellationToken).ConfigureAwait(false);
        }

        private static bool LooksLikeResumeFailure(string? output)
        {
            var text = output ?? string.Empty;
            return text.Contains("conversation not found", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("No conversation found", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("session not found", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("Invalid conversation", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeAuthFailure(string? output)
        {
            return GoogleCliRunner.LooksLikeAuthPrompt(output);
        }

        private static string BuildPrompt(string projectPath, string text, string? photoPath, bool resumeSession)
        {
            var projectName = TelegramPaths.DisplayName(projectPath);
            var requestText = (text ?? string.Empty).Trim();
            var hasPhoto = !string.IsNullOrWhiteSpace(photoPath) && File.Exists(photoPath);
            var workspaceBlock = CursorWorkspaceRoots.BuildPromptContext(projectPath, resumeSession);

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(workspaceBlock))
            {
                sb.AppendLine(workspaceBlock);
                sb.AppendLine();
            }

            if (resumeSession)
            {
                sb.AppendLine("Continue the same coding session. Do the new user request now. No greeting.");
                sb.AppendLine(string.IsNullOrWhiteSpace(requestText)
                    ? "(Photo with no caption — inspect the image and continue the bug fix.)"
                    : requestText);
                if (hasPhoto)
                {
                    sb.AppendLine($"Image file: {photoPath}");
                }

                return sb.ToString();
            }

            sb.AppendLine("CURRENT USER REQUEST — DO THIS NOW:");
            sb.AppendLine(string.IsNullOrWhiteSpace(requestText)
                ? "(User sent a photo with no caption. Inspect the image and fix/report the issue shown.)"
                : requestText);

            if (hasPhoto)
            {
                sb.AppendLine();
                sb.AppendLine($"Attached screenshot/image file (open and inspect it): {photoPath}");
            }

            sb.AppendLine();
            sb.AppendLine("Rules:");
            sb.AppendLine("- You are the coding agent for this GitDeploy project chat (Google AI / Antigravity CLI).");
            sb.AppendLine("- Do NOT introduce yourself. Do NOT ask what to do. Do NOT say you are ready.");
            sb.AppendLine("- Investigate/fix quickly inside the listed workspace roots, then reply briefly with the result.");
            sb.AppendLine("- Telegram reply format (required when the answer has two parts):");
            sb.AppendLine("  1) Short understanding / what you checked (optional).");
            sb.AppendLine("  2) A separator line exactly: ────────");
            sb.AppendLine("  3) Work result only (what changed / what to test).");
            sb.AppendLine("  Do not mash mid-work narration into the result. Prefer result-only if short.");
            sb.AppendLine("- Prefer reading/editing files under the Primary root; do not ask the user for paths that are already listed above.");
            sb.AppendLine("- Reply in the same language the user used (Persian or English).");
            sb.AppendLine("- This reply is delivered on Telegram. Prefer clear spacing, emoji where helpful, and Telegram HTML for emphasis:");
            sb.AppendLine("  use <b>bold</b>, <i>italic</i>, <code>inline</code>, <pre>blocks</pre>. Avoid Markdown **stars**.");
            sb.AppendLine($"- Project: {projectName} @ {projectPath}");
            sb.AppendLine("- Always obey PROJECT RULES and stay inside the listed workspace roots.");

            return sb.ToString();
        }

        private void NotifyTelegramWorking(
            string projectPath,
            string text,
            TelegramReplyTarget? replyTarget = null)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            try
            {
                var config = _config.LoadGlobalConfig();
                var token = EncryptionService.Decrypt(config.TelegramBotToken);
                var chatId = replyTarget is { IsValid: true } ? replyTarget.ChatId : _store.GetLastChatId();
                if (string.IsNullOrWhiteSpace(token) || chatId == 0)
                {
                    return;
                }

                TelegramOutboundQueue.Instance.EnqueueText(
                    token,
                    chatId,
                    projectPath,
                    text,
                    replyTarget is { SuppressDeployKeyboard: true } ? null : CursorAgentBridge.BuildStopInlineMarkup(),
                    replyToMessageId: replyTarget?.ReplyToMessageId,
                    messageThreadId: replyTarget?.MessageThreadId);
            }
            catch
            {
            }
        }

        private CancellationTokenSource BeginTurnCts(string key)
        {
            var cts = new CancellationTokenSource();
            _turnCts[key] = cts;
            return cts;
        }

        private Task PublishAgentReplyAsync(
            string projectPath,
            string reply,
            TelegramReplyTarget? replyTarget,
            CancellationToken cancellationToken)
        {
            var message = new TelegramChatMessage
            {
                Direction = TelegramMessageDirection.Outgoing,
                Status = TelegramMessageStatus.Sent,
                Text = reply,
                Utc = DateTime.UtcNow,
                SenderName = "Google AI"
            };

            _store.Append(projectPath, message);
            TelegramPoller.Instance.RaiseMessage(projectPath, message);

            var config = _config.LoadGlobalConfig();
            var token = EncryptionService.Decrypt(config.TelegramBotToken);
            var chatId = replyTarget is { IsValid: true } ? replyTarget.ChatId : _store.GetLastChatId();
            if (string.IsNullOrWhiteSpace(token) || chatId == 0)
            {
                return Task.CompletedTask;
            }

            try
            {
                const int maxLen = 3500;
                var chunks = ChunkText(reply, maxLen).ToList();
                var markup = replyTarget is { SuppressDeployKeyboard: true }
                    ? null
                    : TelegramDeployCoordinator.BuildReplyKeyboard(projectPath);
                for (var i = 0; i < chunks.Count; i++)
                {
                    var isLast = i == chunks.Count - 1;
                    var html = TelegramTextFormat.ToTelegramHtml(chunks[i]);
                    TelegramOutboundQueue.Instance.EnqueueText(
                        token,
                        chatId,
                        projectPath,
                        html,
                        isLast ? markup : null,
                        parseMode: "HTML",
                        replyToMessageId: i == 0 ? replyTarget?.ReplyToMessageId : null,
                        messageThreadId: replyTarget?.MessageThreadId);
                }
            }
            catch
            {
            }

            return Task.CompletedTask;
        }

        private void PostProgress(string projectPath, string text, TelegramReplyTarget? replyTarget = null)
        {
            var clean = (text ?? string.Empty)
                .Replace("\r\n", " ")
                .Replace('\n', ' ')
                .Replace('\r', ' ')
                .Trim();
            clean = System.Text.RegularExpressions.Regex.Replace(clean, "\\s{2,}", " ");
            if (string.IsNullOrWhiteSpace(clean))
            {
                return;
            }

            var isHeartbeat = clean.StartsWith("⏳", StringComparison.Ordinal);

            var quietTelegram = false;
            try
            {
                quietTelegram = _config.LoadGlobalConfig().TelegramQuietProgress;
            }
            catch
            {
            }

            if (!isHeartbeat)
            {
                PostStatus(projectPath, clean);
            }

            if (quietTelegram && !isHeartbeat)
            {
                return;
            }

            var minGapSeconds = quietTelegram && isHeartbeat ? 28 : isHeartbeat ? 90 : 2.5;
            lock (_telegramProgressGate)
            {
                if ((DateTime.UtcNow - _lastTelegramProgressUtc).TotalSeconds < minGapSeconds)
                {
                    return;
                }

                _lastTelegramProgressUtc = DateTime.UtcNow;
            }

            try
            {
                var config = _config.LoadGlobalConfig();
                var token = EncryptionService.Decrypt(config.TelegramBotToken);
                var chatId = replyTarget is { IsValid: true } ? replyTarget.ChatId : _store.GetLastChatId();
                if (!string.IsNullOrWhiteSpace(token) && chatId != 0)
                {
                    TelegramOutboundQueue.Instance.EnqueueText(
                        token,
                        chatId,
                        projectPath,
                        TelegramMarkup.Html(clean),
                        isHeartbeat && replyTarget is not { SuppressDeployKeyboard: true }
                            ? CursorAgentBridge.BuildStopInlineMarkup()
                            : null,
                        "HTML",
                        replyToMessageId: replyTarget?.ReplyToMessageId,
                        messageThreadId: replyTarget?.MessageThreadId);
                }
            }
            catch
            {
            }
        }

        private void PostStatus(string projectPath, string text)
        {
            try
            {
                var msg = new TelegramChatMessage
                {
                    Direction = TelegramMessageDirection.System,
                    Status = TelegramMessageStatus.Sent,
                    Text = text,
                    Utc = DateTime.UtcNow,
                    SenderName = "Google AI"
                };
                _store.Append(projectPath, msg);
                TelegramPoller.Instance.RaiseMessage(projectPath, msg);
            }
            catch
            {
            }
        }

        public void OpenLoginTerminal(string? configuredPath = null)
        {
            var exe = ResolveAgyExecutable(configuredPath ?? _config.LoadGlobalConfig().GoogleCliPath);
            if (string.IsNullOrWhiteSpace(exe))
            {
                throw new InvalidOperationException(Loc.T("google.agentMissing"));
            }

            var escaped = exe.Replace("'", "''");
            var inner = string.Join("; ", new[]
            {
                "Write-Host '=== GitDeploy: Google Antigravity CLI Sign-In ===' -ForegroundColor Cyan",
                $"& '{escaped}' models > $null 2>&1",
                "if ($LASTEXITCODE -eq 0) { Write-Host 'Already signed in! You can close this window and click Test.' -ForegroundColor Green }",
                $"else {{ Write-Host 'Opening Google sign-in...' -ForegroundColor Yellow; & '{escaped}' acp --login }}",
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

        public async Task<GoogleConnectionTestResult> TestConnectionAsync(
            string? configuredPath = null,
            CancellationToken cancellationToken = default)
        {
            InvalidatePathCache();
            var exe = ResolveAgyExecutable(configuredPath ?? _config.LoadGlobalConfig().GoogleCliPath);
            if (string.IsNullOrWhiteSpace(exe))
            {
                return new GoogleConnectionTestResult
                {
                    Ok = false,
                    Message = Loc.T("google.agentMissing")
                };
            }

            try
            {
                var version = await RunSimpleAsync(exe, new[] { "--version" }, cancellationToken).ConfigureAwait(false);
                if (version.ExitCode != 0)
                {
                    return new GoogleConnectionTestResult
                    {
                        Ok = false,
                        AgentPath = exe,
                        Version = version.Output,
                        Message = Loc.T("google.testFail", "exit " + version.ExitCode)
                    };
                }

                var models = await RunSimpleAsync(exe, new[] { "models" }, cancellationToken).ConfigureAwait(false);
                if (models.ExitCode != 0 && LooksLikeAuthFailure(models.Output))
                {
                    return new GoogleConnectionTestResult
                    {
                        Ok = false,
                        NeedsLogin = true,
                        AgentPath = exe,
                        Version = version.Output.Trim(),
                        Message = Loc.T("google.notLoggedIn")
                    };
                }

                if (models.ExitCode != 0)
                {
                    return new GoogleConnectionTestResult
                    {
                        Ok = false,
                        AgentPath = exe,
                        Version = version.Output.Trim(),
                        Message = Loc.T("google.testFail", string.IsNullOrWhiteSpace(models.Output) ? "models exit " + models.ExitCode : models.Output)
                    };
                }

                return new GoogleConnectionTestResult
                {
                    Ok = true,
                    AgentPath = exe,
                    Version = version.Output.Trim(),
                    Message = Loc.T("google.testOk", exe, string.IsNullOrWhiteSpace(version.Output) ? "?" : version.Output.Trim())
                              + Environment.NewLine + Loc.T("google.loggedIn")
                };
            }
            catch (Exception ex)
            {
                return new GoogleConnectionTestResult
                {
                    Ok = false,
                    AgentPath = exe,
                    Message = Loc.T("google.testFail", ex.Message)
                };
            }
        }

        private static async Task<(int ExitCode, string Output)> RunSimpleAsync(
            string exe,
            string[] args,
            CancellationToken cancellationToken)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var process = Process.Start(psi);
            if (process == null)
            {
                return (-1, "start failed");
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var stdout = await process.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            var stderr = await process.StandardError.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return (process.ExitCode, (stdout + "\n" + stderr).Trim());
        }

        private static IEnumerable<string> ChunkText(string text, int maxLen)
        {
            text ??= string.Empty;
            if (text.Length <= maxLen)
            {
                yield return text;
                yield break;
            }

            for (var i = 0; i < text.Length; i += maxLen)
            {
                yield return text.Substring(i, Math.Min(maxLen, text.Length - i));
            }
        }

        private static string TruncateId(string id)
        {
            id = (id ?? string.Empty).Trim();
            return id.Length <= 10 ? id : id[..8] + "…";
        }

        private static string? FirstExisting(params string[] paths)
        {
            foreach (var path in paths)
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    return path;
                }
            }

            return null;
        }

        private static string? FindOnPath(string fileName)
        {
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir, fileName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        private readonly record struct PendingTurn(
            string ProjectPath,
            string Text,
            string? PhotoPath,
            TelegramReplyTarget? ReplyTarget);
    }

    public sealed class GoogleConnectionTestResult
    {
        public bool Ok { get; init; }
        public bool NeedsLogin { get; init; }
        public string AgentPath { get; init; } = "";
        public string Version { get; init; } = "";
        public string Message { get; init; } = "";
    }
}
