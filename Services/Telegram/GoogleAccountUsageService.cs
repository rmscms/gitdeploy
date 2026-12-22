using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitDeployPro.Services.Telegram
{
    /// <summary>
    /// Fetches live Google Antigravity quota via <c>agy --print /usage</c> (cached 45s).
    /// Output format (tab-separated):
    /// <c>Gemini Models\tWeekly Limit Remaining\t81%\t2026-12-27T16:56:53Z</c>
    /// </summary>
    public static class GoogleAccountUsageService
    {
        private static readonly object Gate = new();
        private static GoogleAccountUsageSnapshot? _cache;
        private static DateTime _cacheUtc = DateTime.MinValue;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(45);

        public static async Task<GoogleAccountUsageSnapshot> GetAsync(CancellationToken cancellationToken = default)
        {
            lock (Gate)
            {
                if (_cache != null && DateTime.UtcNow - _cacheUtc < CacheTtl)
                {
                    return _cache;
                }
            }

            var snapshot = await FetchFreshAsync(cancellationToken).ConfigureAwait(false);
            lock (Gate)
            {
                _cache = snapshot;
                _cacheUtc = DateTime.UtcNow;
            }

            return snapshot;
        }

        public static void InvalidateCache()
        {
            lock (Gate)
            {
                _cache = null;
                _cacheUtc = DateTime.MinValue;
            }
        }

        private static async Task<GoogleAccountUsageSnapshot> FetchFreshAsync(CancellationToken cancellationToken)
        {
            var cfg = new ConfigurationService().LoadGlobalConfig();
            var exe = GoogleAgentBridge.Instance.ResolveAgyExecutable(cfg.GoogleCliPath);
            if (string.IsNullOrWhiteSpace(exe))
            {
                return GoogleAccountUsageSnapshot.Unavailable("agy CLI not found");
            }

            try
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
                psi.ArgumentList.Add("--print");
                psi.ArgumentList.Add("/usage");

                using var process = Process.Start(psi);
                if (process == null)
                {
                    return GoogleAccountUsageSnapshot.Unavailable("failed to start agy");
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(15));

                var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
                var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

                if (process.ExitCode != 0)
                {
                    var err = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
                    if (GoogleCliRunner.LooksLikeAuthPrompt(err))
                    {
                        return GoogleAccountUsageSnapshot.Unavailable("not signed in");
                    }

                    return GoogleAccountUsageSnapshot.Unavailable(
                        string.IsNullOrWhiteSpace(err) ? "exit " + process.ExitCode : err);
                }

                var items = ParseUsageOutput(stdout);
                if (items.Count == 0)
                {
                    return GoogleAccountUsageSnapshot.Unavailable("empty usage response");
                }

                return new GoogleAccountUsageSnapshot
                {
                    Ok = true,
                    Items = items,
                    FetchedUtc = DateTime.UtcNow
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return GoogleAccountUsageSnapshot.Unavailable("timeout");
            }
            catch (Exception ex)
            {
                return GoogleAccountUsageSnapshot.Unavailable(ex.Message);
            }
        }

        private static List<GoogleQuotaItem> ParseUsageOutput(string stdout)
        {
            var items = new List<GoogleQuotaItem>();
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return items;
            }

            foreach (var rawLine in stdout.Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var parts = line.Split('\t');
                if (parts.Length < 3)
                {
                    continue;
                }

                var group = parts[0].Trim();
                var window = parts[1].Trim();
                var pctText = parts[2].Trim();
                DateTime? resetUtc = null;
                if (parts.Length >= 4
                    && DateTime.TryParse(
                        parts[3].Trim(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                        out var parsedReset))
                {
                    resetUtc = parsedReset;
                }

                items.Add(new GoogleQuotaItem
                {
                    Group = group,
                    Window = window,
                    RemainingText = pctText,
                    ResetUtc = resetUtc
                });
            }

            return items;
        }
    }

    public sealed class GoogleQuotaItem
    {
        public string Group { get; init; } = "";
        public string Window { get; init; } = "";
        public string RemainingText { get; init; } = "";
        public DateTime? ResetUtc { get; init; }
    }

    public sealed class GoogleAccountUsageSnapshot
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public IReadOnlyList<GoogleQuotaItem> Items { get; init; } = Array.Empty<GoogleQuotaItem>();
        public DateTime FetchedUtc { get; init; }

        public static GoogleAccountUsageSnapshot Unavailable(string error)
            => new() { Ok = false, Error = error ?? string.Empty, FetchedUtc = DateTime.UtcNow };
    }
}
