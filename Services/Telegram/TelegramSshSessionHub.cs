using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GitDeployPro.Models;
using GitDeployPro.Services;
using Renci.SshNet;

namespace GitDeployPro.Services.Telegram
{
    /// <summary>
    /// One interactive SSH shell per Telegram chat. Separate from the Deploy terminal.
    /// </summary>
    internal static class TelegramSshSessionHub
    {
        private const string DoneMarker = "__GDP_DONE__";
        private static readonly ConcurrentDictionary<long, Session> Sessions = new();
        private static readonly ConcurrentDictionary<long, byte> Armed = new();
        private static readonly ConcurrentDictionary<long, string> TerminalProjectPaths = new();
        private static readonly Regex Csi = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);
        private static readonly Regex Osc = new(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)?", RegexOptions.Compiled);
        private static readonly Regex EscCharset = new(@"\x1B[\(\)\*\+\-\.\/][0-9A-Za-z]|\x1B[=>MNOPVWXZ\\^_c78]", RegexOptions.Compiled);
        private static readonly Regex ShellMark = new(@"\](?:3008|0|7|133);[^\r\n]*", RegexOptions.Compiled);
        private static readonly Regex PromptLine = new(@"^(?:\([^\)]+\)\s*)?\S+@\S+[^#\$]*[#\$]\s*$", RegexOptions.Compiled);
        private static readonly Regex PromptPrefix = new(@"^(?:\([^\)]+\)\s*)?[A-Za-z0-9._-]+@[A-Za-z0-9._-]+:[^#\$]*[#\$]\s+", RegexOptions.Compiled);
        private static readonly Regex DoneMarkerLine = new(@"__GDP_DONE__:(-?\d+):(/[^\r\n]*)", RegexOptions.Compiled);

        public static bool IsOpen(long chatId) => Sessions.ContainsKey(chatId);

        public static bool IsArmed(long chatId) => Armed.ContainsKey(chatId) || IsOpen(chatId);

        public static void Arm(long chatId) => Armed[chatId] = 1;

        public static void Disarm(long chatId)
        {
            Armed.TryRemove(chatId, out _);
            TerminalProjectPaths.TryRemove(chatId, out _);
        }

        public static string? GetTerminalProjectPath(long chatId)
        {
            return TerminalProjectPaths.TryGetValue(chatId, out var path) && !string.IsNullOrWhiteSpace(path)
                ? path
                : null;
        }

        public static void SetTerminalProjectPath(long chatId, string? projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
            {
                TerminalProjectPaths.TryRemove(chatId, out _);
                return;
            }

            TerminalProjectPaths[chatId] = projectPath.Trim();
        }

        public static async Task<(bool Ok, string Message)> ConnectAsync(long chatId, ConnectionProfile profile)
        {
            await CloseAsync(chatId).ConfigureAwait(false);

            var session = new Session(profile);
            try
            {
                await session.ConnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                session.Dispose();
                return (false, ex.Message);
            }

            Sessions[chatId] = session;
            return (true, profile.Name);
        }

        public static async Task CloseAsync(long chatId)
        {
            if (Sessions.TryRemove(chatId, out var session))
            {
                session.Dispose();
            }

            TerminalProjectPaths.TryRemove(chatId, out _);
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public static async Task<(string Output, string Cwd, bool StillRunning, int? ExitCode)> RunAsync(
            long chatId,
            string command,
            int timeoutSeconds = 12,
            bool longRunning = false)
        {
            if (!Sessions.TryGetValue(chatId, out var session))
            {
                throw new InvalidOperationException("closed");
            }

            return await session.RunAsync(command, timeoutSeconds, longRunning).ConfigureAwait(false);
        }

        public static (string Output, string Cwd, int? ExitCode) CleanOutput(string? raw, string? command = null)
        {
            var text = Osc.Replace(raw ?? string.Empty, string.Empty);
            text = Csi.Replace(text, string.Empty);
            text = EscCharset.Replace(text, string.Empty);
            text = ShellMark.Replace(text, string.Empty);
            text = text.Replace("\0", string.Empty).Replace("\a", string.Empty);
            text = text.Replace("\r\n", "\n");

            var cwd = string.Empty;
            int? exitCode = null;

            var markerMatches = DoneMarkerLine.Matches(text);
            if (markerMatches.Count > 0)
            {
                var lastMatch = markerMatches[^1];
                if (int.TryParse(lastMatch.Groups[1].Value, out var parsedExit))
                {
                    exitCode = parsedExit;
                }

                var rawCwd = lastMatch.Groups[2].Value.Trim().Trim('\'', '"');
                var space = rawCwd.IndexOf(' ');
                cwd = space > 0 ? rawCwd[..space] : rawCwd;
                text = text[..lastMatch.Index];
            }
            else
            {
                var markerAt = text.LastIndexOf(DoneMarker, StringComparison.Ordinal);
                if (markerAt >= 0)
                {
                    var after = text[(markerAt + DoneMarker.Length)..].Trim();
                    var lineEnd = after.IndexOf('\n');
                    if (lineEnd >= 0)
                    {
                        after = after[..lineEnd];
                    }

                    after = after.Trim().Trim('\'', '"');
                    if (after.StartsWith('/'))
                    {
                        var space = after.IndexOf(' ');
                        cwd = space > 0 ? after[..space] : after;
                    }

                    text = text[..markerAt];
                }
            }

            var cmd = (command ?? string.Empty).Trim();
            var skippedEcho = false;
            var resultLines = new System.Collections.Generic.List<string>();
            var consecutiveBlank = 0;

            foreach (var rawLine in text.Split('\n'))
            {
                // Collapse carriage-return progress overwrites (e.g. "10%\r50%\rDone") to the final visible text.
                var line = ApplyCarriageReturnsAndBackspaces(rawLine).TrimEnd();
                var trimmed = line.Trim();

                if (trimmed.Length == 0)
                {
                    if (resultLines.Count > 0 && consecutiveBlank == 0)
                    {
                        resultLines.Add(string.Empty);
                        consecutiveBlank++;
                    }

                    continue;
                }

                if (trimmed.Contains(DoneMarker, StringComparison.Ordinal)
                    || trimmed.Contains("__gdp_rc=", StringComparison.Ordinal)
                    || trimmed.StartsWith("]3008;", StringComparison.Ordinal)
                    || trimmed.StartsWith("]0;", StringComparison.Ordinal)
                    || PromptLine.IsMatch(trimmed))
                {
                    continue;
                }

                // Strip echoed prompt+command (e.g. "root@srv:/var/www# php artisan migrate")
                var withoutPrompt = PromptPrefix.Replace(trimmed, string.Empty).Trim();
                if (!skippedEcho && cmd.Length > 0
                    && (string.Equals(trimmed, cmd, StringComparison.Ordinal)
                        || string.Equals(withoutPrompt, cmd, StringComparison.Ordinal)))
                {
                    skippedEcho = true;
                    continue;
                }

                if (withoutPrompt.Contains(DoneMarker, StringComparison.Ordinal)
                    || withoutPrompt.Contains("__gdp_rc=", StringComparison.Ordinal))
                {
                    continue;
                }

                consecutiveBlank = 0;
                resultLines.Add(line);
            }

            while (resultLines.Count > 0 && string.IsNullOrWhiteSpace(resultLines[^1]))
            {
                resultLines.RemoveAt(resultLines.Count - 1);
            }

            return (string.Join('\n', resultLines), cwd, exitCode);
        }

        private static string ApplyCarriageReturnsAndBackspaces(string rawLine)
        {
            var lastCr = rawLine.LastIndexOf('\r');
            var segment = lastCr >= 0 ? rawLine[(lastCr + 1)..] : rawLine;
            if (segment.IndexOf('\b') < 0)
            {
                return segment;
            }

            var sb = new StringBuilder(segment.Length);
            foreach (var ch in segment)
            {
                if (ch == '\b')
                {
                    if (sb.Length > 0)
                    {
                        sb.Length--;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }

            return sb.ToString();
        }

        private sealed class Session : IDisposable
        {
            private readonly ConnectionProfile _profile;
            private readonly SemaphoreSlim _gate = new(1, 1);
            private SshClient? _client;
            private ShellStream? _shell;

            public Session(ConnectionProfile profile)
            {
                _profile = profile;
            }

            public async Task ConnectAsync()
            {
                var port = _profile.Port <= 0 || _profile.Port == 21 ? 22 : _profile.Port;
                var password = EncryptionService.Decrypt(_profile.Password ?? string.Empty);
                var info = new ConnectionInfo(
                    _profile.Host,
                    port,
                    _profile.Username,
                    new PasswordAuthenticationMethod(_profile.Username, password))
                {
                    Timeout = TimeSpan.FromSeconds(20)
                };

                var client = new SshClient(info);
                // Profile KeepAliveSeconds is often 300 (too long for NAT on :7983). Cap at 10s.
                var keepAliveSeconds = _profile.KeepAliveSeconds > 0 ? Math.Clamp(_profile.KeepAliveSeconds, 10, 300) : 10;
                client.KeepAliveInterval = TimeSpan.FromSeconds(Math.Min(keepAliveSeconds, 10));
                client.Connect();
                if (!client.IsConnected)
                {
                    throw new InvalidOperationException("SSH client reported disconnected after connect.");
                }

                var shell = client.CreateShellStream("xterm-256color", 120, 40, 800, 600, 4096);
                _client = client;
                _shell = shell;
                await DrainAsync(TimeSpan.FromMilliseconds(600)).ConfigureAwait(false);

                if (_profile.RunSshStartupCommand && !string.IsNullOrWhiteSpace(_profile.SshStartupCommand))
                {
                    var lines = _profile.SshStartupCommand.Replace("\r\n", "\n").Split('\n');
                    foreach (var raw in lines)
                    {
                        var line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith('#'))
                        {
                            continue;
                        }

                        shell.Write(line + "\n");
                        shell.Flush();
                    }

                    await DrainAsync(TimeSpan.FromMilliseconds(800)).ConfigureAwait(false);
                }
            }

            public async Task<(string Output, string Cwd, bool StillRunning, int? ExitCode)> RunAsync(
                string command,
                int timeoutSeconds = 12,
                bool longRunning = false)
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var shell = _shell;
                    var client = _client;
                    if (shell == null || client == null || !client.IsConnected)
                    {
                        throw new InvalidOperationException("closed");
                    }

                    var timeout = Math.Clamp(timeoutSeconds, 5, 300);
                    var idleCutoffMs = longRunning ? 15000 : 1200;

                    shell.Write(command + "\n");
                    shell.Write($"__gdp_rc=$?; printf '\\n%s:%s:%s\\n' \"{DoneMarker}\" \"$__gdp_rc\" \"${{PWD}}\"\n");
                    shell.Flush();

                    var buffer = new StringBuilder();
                    var started = Stopwatch.StartNew();
                    var lastData = Stopwatch.StartNew();
                    var sawMarker = false;
                    while (started.Elapsed < TimeSpan.FromSeconds(timeout))
                    {
                        if (shell.DataAvailable)
                        {
                            buffer.Append(shell.Read());
                            lastData.Restart();
                            // Only the expanded marker (__GDP_DONE__:<rc>:/path) signals completion.
                            if (DoneMarkerLine.IsMatch(buffer.ToString()))
                            {
                                sawMarker = true;
                                break;
                            }
                        }
                        else if (!longRunning && buffer.Length > 0 && lastData.ElapsedMilliseconds >= idleCutoffMs)
                        {
                            break;
                        }
                        else
                        {
                            await Task.Delay(40).ConfigureAwait(false);
                        }
                    }

                    var (cleaned, cwd, exitCode) = CleanOutput(buffer.ToString(), command);
                    return (cleaned, cwd, !sawMarker, exitCode);
                }
                finally
                {
                    _gate.Release();
                }
            }

            private async Task DrainAsync(TimeSpan quiet)
            {
                var shell = _shell;
                if (shell == null)
                {
                    return;
                }

                var last = Stopwatch.StartNew();
                var cap = Stopwatch.StartNew();
                while (cap.Elapsed < TimeSpan.FromSeconds(3))
                {
                    if (shell.DataAvailable)
                    {
                        _ = shell.Read();
                        last.Restart();
                    }
                    else if (last.Elapsed >= quiet)
                    {
                        break;
                    }
                    else
                    {
                        await Task.Delay(40).ConfigureAwait(false);
                    }
                }
            }

            public void Dispose()
            {
                try
                {
                    _shell?.Close();
                    _shell?.Dispose();
                }
                catch
                {
                }

                try
                {
                    if (_client?.IsConnected == true)
                    {
                        _client.Disconnect();
                    }

                    _client?.Dispose();
                }
                catch
                {
                }

                _shell = null;
                _client = null;
                _gate.Dispose();
            }
        }
    }
}
