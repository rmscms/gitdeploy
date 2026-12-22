using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitDeployPro.Services.Localization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GitDeployPro.Services.Telegram
{
    /// <summary>
    /// Runs Google Antigravity CLI for a single non-interactive turn.
    /// Prompt goes in on stdin as stream-json (<c>--input-format stream-json</c>);
    /// <c>agy -p</c> cannot take the next flag as its prompt.
    /// </summary>
    public sealed class GoogleCliRunner
    {
        public const string DefaultModel = "gemini-helium";
        public const string DefaultEffort = "medium";

        private static readonly string[] ValidEfforts = { "low", "medium", "high", "xhigh", "max" };

        public async Task<AgentRunResult> RunAsync(
            string agyPath,
            string projectPath,
            string prompt,
            string? model,
            string? effort,
            string? resumeSessionId,
            string permissionMode,
            TimeSpan timeout,
            Action<string>? onProgress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(agyPath) || !File.Exists(agyPath))
            {
                return new AgentRunResult
                {
                    Output = Loc.T("google.agentMissing"),
                    ExitCode = -1,
                    Source = "google"
                };
            }

            Directory.CreateDirectory(projectPath);

            var (resolvedModel, resolvedEffort) = ResolveModelAndEffort(model, effort);
            var cliModel = ToCliModelSlug(resolvedModel, resolvedEffort);

            var psi = new ProcessStartInfo
            {
                FileName = agyPath,
                WorkingDirectory = projectPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            // Headless stdin session: no -p. Pair stream-json in + out, then close stdin after one user event.
            psi.ArgumentList.Add("--input-format");
            psi.ArgumentList.Add("stream-json");
            psi.ArgumentList.Add("--output-format");
            psi.ArgumentList.Add("stream-json");
            psi.ArgumentList.Add("--disable-slash-commands");

            var timeoutMinutes = Math.Max(1, (int)Math.Ceiling(timeout.TotalMinutes));
            psi.ArgumentList.Add("--print-timeout");
            psi.ArgumentList.Add(timeoutMinutes + "m");

            var normMode = NormalizePermissionMode(permissionMode);
            if (normMode == "bypassPermissions")
            {
                psi.ArgumentList.Add("--dangerously-skip-permissions");
            }
            else
            {
                psi.ArgumentList.Add("--mode");
                psi.ArgumentList.Add(normMode);
            }

            if (!string.IsNullOrWhiteSpace(cliModel))
            {
                psi.ArgumentList.Add("--model");
                psi.ArgumentList.Add(cliModel);
            }

            if (!string.IsNullOrWhiteSpace(resolvedEffort)
                && !cliModel.Contains("orchestrator", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("--effort");
                psi.ArgumentList.Add(resolvedEffort);
            }

            if (!string.IsNullOrWhiteSpace(resumeSessionId))
            {
                psi.ArgumentList.Add("--conversation");
                psi.ArgumentList.Add(resumeSessionId.Trim());
            }

            foreach (var extra in CursorWorkspaceRoots.GetRoots(projectPath).Extras)
            {
                if (!string.IsNullOrWhiteSpace(extra) && Directory.Exists(extra))
                {
                    psi.ArgumentList.Add("--add-dir");
                    psi.ArgumentList.Add(extra);
                }
            }

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var stderr = new StringBuilder();
            var assistantText = new StringBuilder();
            var rawStdout = new StringBuilder();
            var state = new ParseState { SessionId = resumeSessionId ?? string.Empty };
            var lastActivityUtc = DateTime.UtcNow;

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    return;
                }

                lastActivityUtc = DateTime.UtcNow;
                ParseLine(e.Data, onProgress, state, assistantText, rawStdout);
            };
            var authRequired = 0;
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    return;
                }

                lastActivityUtc = DateTime.UtcNow;
                stderr.AppendLine(e.Data);
                if (LooksLikeAuthPrompt(e.Data) && Interlocked.Exchange(ref authRequired, 1) == 0)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                        }
                    }
                    catch
                    {
                    }
                }
            };

            if (!process.Start())
            {
                return new AgentRunResult
                {
                    Output = "Failed to start Google Antigravity CLI (agy).",
                    ExitCode = -1,
                    Source = "google"
                };
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            var timedOut = false;

            using var reg = timeoutCts.Token.Register(() =>
            {
                timedOut = !cancellationToken.IsCancellationRequested;
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }
            });

            var stdinLine = BuildStreamJsonUserEvent(SanitizeForUtf8(prompt ?? string.Empty));
            var promptBytes = new UTF8Encoding(false).GetBytes(stdinLine);
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(promptBytes, timeoutCts.Token).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception) when (timeoutCts.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
                // CLI exited before reading stdin; exit code / stderr below explains why.
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch
                {
                }
            }

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
            var startedUtc = DateTime.UtcNow;
            var heartbeat = Task.Run(async () =>
            {
                while (!heartbeatCts.IsCancellationRequested)
                {
                    var quiet = false;
                    try
                    {
                        quiet = new ConfigurationService().LoadGlobalConfig().TelegramQuietProgress;
                    }
                    catch
                    {
                    }

                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(quiet ? 30 : 90), heartbeatCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        return;
                    }

                    if (process.HasExited)
                    {
                        return;
                    }

                    if (!quiet && (DateTime.UtcNow - lastActivityUtc).TotalSeconds < 75)
                    {
                        continue;
                    }

                    var minutes = Math.Max(1, (int)Math.Round((DateTime.UtcNow - startedUtc).TotalMinutes));
                    onProgress?.Invoke(quiet
                        ? Loc.T("cursor.progress.stillWorking")
                        : Loc.T("cursor.progress.stillWorkingMins", minutes));
                }
            }, heartbeatCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!timedOut)
                {
                    throw;
                }
            }
            finally
            {
                heartbeatCts.Cancel();
                try
                {
                    await heartbeat.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (authRequired != 0)
            {
                return new AgentRunResult
                {
                    Output = Loc.T("google.notLoggedIn"),
                    SessionId = state.SessionId,
                    ExitCode = 1,
                    Source = "google"
                };
            }

            if (timedOut)
            {
                return new AgentRunResult
                {
                    Output = Loc.T("google.timeout", (int)timeout.TotalMinutes),
                    SessionId = state.SessionId,
                    ExitCode = -2,
                    Source = "google"
                };
            }

            process.WaitForExit();

            var output = state.FinalText;
            if (string.IsNullOrWhiteSpace(output))
            {
                output = assistantText.ToString().Trim();
            }

            if (string.IsNullOrWhiteSpace(output))
            {
                output = rawStdout.ToString().Trim();
            }

            var exitCode = process.ExitCode;
            if (state.IsError && exitCode == 0)
            {
                exitCode = 1;
            }

            var err = Truncate(stderr.ToString().Trim(), 1200);
            if (string.IsNullOrWhiteSpace(output))
            {
                output = string.IsNullOrWhiteSpace(err)
                    ? (exitCode == 0 ? string.Empty : "Google Antigravity CLI failed with exit " + exitCode)
                    : err;
            }
            else if (exitCode != 0 && !string.IsNullOrWhiteSpace(err)
                     && output.IndexOf(err, StringComparison.OrdinalIgnoreCase) < 0)
            {
                output = output.Trim() + Environment.NewLine + err;
            }

            return new AgentRunResult
            {
                Output = output,
                SessionId = state.SessionId,
                ExitCode = exitCode,
                Source = "google",
                Usage = state.Usage
            };
        }

        public static (string Model, string Effort) ResolveModelAndEffort(string? model, string? effort)
        {
            var m = (model ?? string.Empty).Trim();
            var e = (effort ?? string.Empty).Trim().ToLowerInvariant();

            if (string.IsNullOrWhiteSpace(m)
                || string.Equals(m, "default", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "auto", StringComparison.OrdinalIgnoreCase))
            {
                m = DefaultModel;
            }

            // Support combined ids such as "gemini-helium-medium" or "gemini-neon-high".
            foreach (var candidate in ValidEfforts)
            {
                var suffix = "-" + candidate;
                if (m.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && m.Length > suffix.Length)
                {
                    m = m[..^suffix.Length];
                    e = candidate;
                    break;
                }
            }

            if (!ValidEfforts.Contains(e, StringComparer.OrdinalIgnoreCase))
            {
                e = DefaultEffort;
            }

            return (m, e);
        }

        /// <summary>
        /// <c>agy models</c> lists combined slugs such as <c>gemini-helium-medium</c>.
        /// Orchestrator ids stay unchanged.
        /// </summary>
        public static bool LooksLikeAuthPrompt(string? text)
        {
            var value = text ?? string.Empty;
            return value.Contains("Please sign in", StringComparison.OrdinalIgnoreCase)
                   || value.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
                   || value.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase)
                   || value.Contains("Launch the CLI without arguments", StringComparison.OrdinalIgnoreCase)
                   || value.Contains("Authentication required", StringComparison.OrdinalIgnoreCase)
                   || value.Contains("Please visit the URL to log in", StringComparison.OrdinalIgnoreCase)
                   || value.Contains("Waiting for authentication", StringComparison.OrdinalIgnoreCase);
        }

        public static string ToCliModelSlug(string? model, string? effort)
        {
            var (resolvedModel, resolvedEffort) = ResolveModelAndEffort(model, effort);
            if (resolvedModel.Contains("orchestrator", StringComparison.OrdinalIgnoreCase))
            {
                return resolvedModel;
            }

            foreach (var candidate in ValidEfforts)
            {
                if (resolvedModel.EndsWith("-" + candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return resolvedModel;
                }
            }

            return resolvedModel + "-" + resolvedEffort;
        }

        internal static string BuildStreamJsonUserEvent(string prompt)
        {
            var payload = new JObject
            {
                ["event"] = "user",
                ["message"] = new JObject
                {
                    ["content"] = prompt ?? string.Empty
                }
            };
            return payload.ToString(Formatting.None) + "\n";
        }

        private sealed class ParseState
        {
            public string SessionId = "";
            public string FinalText = "";
            public bool IsError;
            public AgentTokenUsage? Usage;
            public DateTime LastThinkingUtc = DateTime.MinValue;
        }

        private static void ParseLine(
            string line,
            Action<string>? onProgress,
            ParseState state,
            StringBuilder assistantText,
            StringBuilder rawStdout)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                return;
            }

            if (trimmed[0] != '{')
            {
                rawStdout.AppendLine(trimmed);
                return;
            }

            JObject obj;
            try
            {
                obj = JObject.Parse(trimmed);
            }
            catch
            {
                rawStdout.AppendLine(trimmed);
                return;
            }

            CaptureSessionId(obj, state);

            var kind = (obj.Value<string>("event") ?? obj.Value<string>("type") ?? string.Empty).Trim().ToLowerInvariant();
            switch (kind)
            {
                case "init":
                case "system":
                    var init = obj["init"] as JObject ?? obj;
                    CaptureSessionId(init, state);
                    var model = init.Value<string>("model") ?? obj.Value<string>("model");
                    if (!string.IsNullOrWhiteSpace(model))
                    {
                        onProgress?.Invoke("🧠 " + model);
                    }

                    break;

                case "step_update":
                    HandleStepUpdate(obj["step_update"] as JObject ?? obj, onProgress, state, assistantText);
                    break;

                case "assistant":
                    HandleAssistantBlocks(obj, onProgress, state, assistantText);
                    break;

                case "tool_use":
                    onProgress?.Invoke(DescribeToolUse(
                        obj.Value<string>("name") ?? obj.Value<string>("tool") ?? "",
                        obj["input"] as JObject ?? obj["args"] as JObject));
                    break;

                case "result":
                    HandleResult(obj["result"] as JObject ?? obj, state);
                    break;
            }
        }

        private static void HandleResult(JObject result, ParseState state)
        {
            CaptureSessionId(result, state);

            var status = result.Value<string>("status") ?? string.Empty;
            if (string.Equals(status, "ERROR", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "CANCELED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "INTERRUPTED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "INVALID", StringComparison.OrdinalIgnoreCase)
                || result.Value<bool?>("is_error") == true)
            {
                state.IsError = true;
            }

            var outText = result.Value<string>("response")
                          ?? result.Value<string>("output")
                          ?? result.Value<string>("text");
            if (!string.IsNullOrWhiteSpace(outText))
            {
                state.FinalText = outText!.Trim();
            }

            if (string.IsNullOrWhiteSpace(state.FinalText))
            {
                var errText = result.Value<string>("error") ?? result.Value<string>("message");
                if (!string.IsNullOrWhiteSpace(errText))
                {
                    state.FinalText = errText!.Trim();
                }
            }

            var usage = ReadUsage(result["usage"]);
            if (usage.Available)
            {
                state.Usage = usage;
            }
        }

        private static void HandleStepUpdate(
            JObject step,
            Action<string>? onProgress,
            ParseState state,
            StringBuilder assistantText)
        {
            CaptureSessionId(step, state);

            var stepType = (step.Value<string>("step_type") ?? string.Empty).Trim().ToLowerInvariant();
            switch (stepType)
            {
                case "agent_response":
                case "text_delta":
                case "text":
                    var delta = step.Value<string>("text_delta")
                                ?? step.Value<string>("content")
                                ?? step.Value<string>("text")
                                ?? step.Value<string>("delta");
                    if (!string.IsNullOrEmpty(delta))
                    {
                        assistantText.Append(delta);
                    }

                    break;

                case "thinking":
                    MaybeEmitThinking(
                        step.Value<string>("content") ?? step.Value<string>("thinking") ?? step.Value<string>("text_delta"),
                        onProgress,
                        state);
                    break;

                case "tool":
                case "tool_use":
                case "tool_call":
                    var toolInfo = step["tool_info"] as JObject;
                    var toolState = (step.Value<string>("state") ?? string.Empty).Trim();
                    if (string.Equals(toolState, "DONE", StringComparison.OrdinalIgnoreCase)
                        && toolInfo?["output"] != null)
                    {
                        break;
                    }

                    onProgress?.Invoke(DescribeToolUse(
                        step.Value<string>("tool_name")
                        ?? toolInfo?.Value<string>("name")
                        ?? step.Value<string>("name")
                        ?? step.Value<string>("tool")
                        ?? "",
                        toolInfo?["parameters"] as JObject
                        ?? step["input"] as JObject
                        ?? step["args"] as JObject));
                    break;
            }
        }

        private static void HandleAssistantBlocks(
            JObject obj,
            Action<string>? onProgress,
            ParseState state,
            StringBuilder assistantText)
        {
            if (obj["message"]?["content"] is not JArray blocks)
            {
                return;
            }

            foreach (var block in blocks.OfType<JObject>())
            {
                switch (block.Value<string>("type"))
                {
                    case "text":
                        var text = block.Value<string>("text");
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            assistantText.Clear();
                            assistantText.Append(text!.Trim());
                        }

                        break;
                    case "tool_use":
                        onProgress?.Invoke(DescribeToolUse(
                            block.Value<string>("name") ?? "",
                            block["input"] as JObject));
                        break;
                    case "thinking":
                        MaybeEmitThinking(block.Value<string>("thinking"), onProgress, state);
                        break;
                }
            }
        }

        private static void MaybeEmitThinking(string? thought, Action<string>? onProgress, ParseState state)
        {
            if ((DateTime.UtcNow - state.LastThinkingUtc).TotalSeconds < 6)
            {
                return;
            }

            state.LastThinkingUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(thought))
            {
                onProgress?.Invoke("🧠 " + Truncate(Flatten(thought!), 160));
            }
        }

        private static void CaptureSessionId(JObject obj, ParseState state)
        {
            var sid = obj.Value<string>("session_id") ?? obj.Value<string>("conversation_id");
            if (!string.IsNullOrWhiteSpace(sid))
            {
                state.SessionId = sid!;
            }
        }

        private static AgentTokenUsage ReadUsage(JToken? usage)
        {
            if (usage == null || usage.Type != JTokenType.Object)
            {
                return AgentTokenUsage.Unavailable("google");
            }

            long Read(params string[] keys)
            {
                foreach (var key in keys)
                {
                    if (long.TryParse(usage[key]?.ToString(), out var n) && n != 0)
                    {
                        return n;
                    }
                }

                return 0;
            }

            var input = Read("input_tokens");
            var output = Read("output_tokens");
            var cacheRead = Read("cache_read_tokens", "cache_read_input_tokens");
            var cacheWrite = Read("cache_creation_input_tokens", "cache_write_tokens");
            if (input == 0 && output == 0 && cacheRead == 0 && cacheWrite == 0)
            {
                return AgentTokenUsage.Unavailable("google");
            }

            return new AgentTokenUsage
            {
                Available = true,
                InputTokens = input,
                OutputTokens = output,
                CacheReadTokens = cacheRead,
                CacheWriteTokens = cacheWrite,
                Source = "google"
            };
        }

        private static string DescribeToolUse(string name, JObject? input)
        {
            string Arg(params string[] keys)
            {
                foreach (var key in keys)
                {
                    var v = input?[key]?.ToString();
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        return Truncate(Flatten(v!), 110);
                    }
                }

                return string.Empty;
            }

            return name.ToLowerInvariant() switch
            {
                "read" or "read_file" or "view_file" => "📖 " + ShortPath(Arg("file_path", "Path", "path", "AbsolutePath")),
                "edit" or "edit_file" or "write" or "write_file" or "write_to_file" or "replace_file_content"
                    => "✍️ " + ShortPath(Arg("file_path", "Path", "path", "TargetFile", "AbsolutePath")),
                "bash" or "run_command" => "⌨️ " + Arg("command", "CommandLine"),
                "grep" or "glob" or "search" or "grep_search" => "🔎 " + Arg("pattern", "query", "Query"),
                "web_search" or "search_web" => "🌐 " + Arg("query", "url"),
                _ => "🔧 " + (string.IsNullOrWhiteSpace(name) ? "tool" : name)
            };
        }

        private static string ShortPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } f ? f : path;
            }
            catch
            {
                return path;
            }
        }

        private static string NormalizePermissionMode(string? mode)
        {
            return (mode ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "accept-edits" or "acceptedits" => "accept-edits",
                "auto" => "auto",
                "plan" => "plan",
                _ => "bypassPermissions"
            };
        }

        private static string Flatten(string s)
            => System.Text.RegularExpressions.Regex.Replace(s.Replace('\r', ' ').Replace('\n', ' '), "\\s{2,}", " ").Trim();

        private static string Truncate(string s, int max)
            => s.Length <= max ? s : s[..(max - 1)] + "…";

        private static string SanitizeForUtf8(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    sb.Append(c).Append(s[++i]);
                }
                else if (!char.IsSurrogate(c))
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }
    }
}
