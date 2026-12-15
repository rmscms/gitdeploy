using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GitDeployPro.Services.Localization;
using GitDeployPro.Services.Network;
using GitDeployPro.Services.Telegram;
using GitDeployPro.Services.Vpn;
using Forms = System.Windows.Forms;

namespace GitDeployPro.Services.Modem
{
    public sealed class ModemSnapshot
    {
        public bool Enabled { get; init; }
        public bool HasData { get; init; }
        public string Error { get; init; } = "";
        public string DriverName { get; init; } = "";
        public DateTime SampledLocal { get; init; }
        public long UsedBytes { get; init; }
        public long DownloadBytes { get; init; }
        public long UploadBytes { get; init; }
        public long PlanBytes { get; init; }
        public long DownRate { get; init; }
        public long UpRate { get; init; }
        public long ConnectedSeconds { get; init; }

        /// <summary>0–100+, or -1 when no plan size is known.</summary>
        public double Percent { get; init; } = -1;

        public long RemainingBytes => PlanBytes > 0 ? Math.Max(0, PlanBytes - UsedBytes) : 0;

        /// <summary>Estimated days until the plan runs out at this cycle's average pace (-1 unknown).</summary>
        public double DaysLeft { get; init; } = -1;

        /// <summary>Percent reported by the operator's own SMS (-1 none).</summary>
        public double OperatorPercent { get; init; } = -1;
        public double OperatorRemainingGb { get; init; } = -1;
        public DateTime OperatorSmsDate { get; init; }
        public string SmsError { get; init; } = "";

        public IReadOnlyList<ModemDayUsage> Days { get; init; } = Array.Empty<ModemDayUsage>();
        public IReadOnlyList<ModemRatePoint> Rates { get; init; } = Array.Empty<ModemRatePoint>();
    }

    public sealed record ModemDayUsage(DateTime Date, long Bytes);

    public sealed record ModemRatePoint(long Down, long Up);

    /// <summary>
    /// Polls the configured modem driver, keeps short history, and raises threshold alerts
    /// (Telegram + toast) once per billing cycle.
    /// </summary>
    public sealed class ModemUsageMonitorService : IDisposable
    {
        public static ModemUsageMonitorService Instance { get; } = new();

        private const int MaxRatePoints = 60;
        private const int KeepDays = 45;

        private readonly ConfigurationService _config = new();
        private readonly object _gate = new();
        private readonly List<ModemRatePoint> _rates = new();
        private readonly string _historyPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GitDeployPro",
            "modem-usage.json");

        private Dictionary<string, DayRecord> _history = new();
        private DateTime _lastHistorySaveUtc = DateTime.MinValue;
        private CancellationTokenSource? _cts;
        private ModemSnapshot _latest = new() { Enabled = false };
        private bool _disposed;
        private int _wanFailStreak;
        private bool _wanWasDown;
        private bool _underlayWasDown;
        private bool _rebootInFlight;
        private DateTime _lastDataRestoredVpnUtc = DateTime.MinValue;

        public event EventHandler<ModemSnapshot>? SnapshotChanged;

        public ModemSnapshot Latest
        {
            get
            {
                lock (_gate)
                {
                    return _latest;
                }
            }
        }

        private sealed class DayRecord
        {
            public long Used { get; set; }
            public string Cycle { get; set; } = "";
        }

        public void StartFromConfig()
        {
            if (_disposed)
            {
                return;
            }

            StopLoop();
            _smsLoginFailed = false;
            var cfg = _config.LoadGlobalConfig();
            if (!cfg.ModemEnabled)
            {
                Publish(new ModemSnapshot { Enabled = false });
                return;
            }

            LoadHistory();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _ = Task.Run(() => RunAsync(token));
        }

        /// <summary>
        /// Starts counting from zero now (e.g. after buying a new package while the modem counter still holds old usage).
        /// Also re-arms the threshold alerts.
        /// </summary>
        public async Task<ModemSnapshot> ResetUsageAsync(CancellationToken cancellationToken = default)
        {
            var cfg = _config.LoadGlobalConfig();
            var usage = await ModemDriverFactory.Create(cfg.ModemDriver).GetUsageAsync(BuildConnection(), cancellationToken).ConfigureAwait(false);
            if (!usage.Success)
            {
                throw new InvalidOperationException(usage.Error);
            }

            var counter = usage.MonthDownloadBytes + (cfg.ModemCountUpload ? usage.MonthUploadBytes : 0);
            _config.UpdateGlobalConfig(c =>
            {
                c.ModemBaselineBytes = counter;
                c.ModemBaselineCycle = usage.CycleKey;
                c.ModemLastAlertCycle = usage.CycleKey;
                c.ModemLastAlertPercent = 0;
            });
            return await PollNowAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Immediate poll (used by the dashboard Refresh button and Settings "Test").</summary>
        public async Task<ModemSnapshot> PollNowAsync(CancellationToken cancellationToken = default)
        {
            var cfg = _config.LoadGlobalConfig();
            return await PollOnceAsync(cfg, cancellationToken, force: true).ConfigureAwait(false);
        }

        private async Task RunAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var seconds = 60;
                try
                {
                    var cfg = _config.LoadGlobalConfig();
                    seconds = Math.Clamp(cfg.ModemPollSeconds <= 0 ? 60 : cfg.ModemPollSeconds, 15, 3600);
                    if (cfg.ModemEnabled)
                    {
                        await PollOnceAsync(cfg, ct, force: false).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[ModemUsageMonitor] " + ex.Message);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private async Task<ModemSnapshot> PollOnceAsync(ConfigurationService.GlobalConfig cfg, CancellationToken ct, bool force)
        {
            var driver = ModemDriverFactory.Create(cfg.ModemDriver);
            var usage = await driver.GetUsageAsync(new ModemConnection
            {
                BaseUrl = cfg.ModemBaseUrl,
                Username = cfg.ModemUsername,
                Password = EncryptionService.Decrypt(cfg.ModemPassword ?? "")
            }, ct).ConfigureAwait(false);

            if (!usage.Success)
            {
                var prev = Latest;
                var failed = new ModemSnapshot
                {
                    Enabled = cfg.ModemEnabled,
                    HasData = prev.HasData,
                    Error = usage.Error,
                    DriverName = driver.DisplayName,
                    SampledLocal = prev.SampledLocal,
                    UsedBytes = prev.UsedBytes,
                    DownloadBytes = prev.DownloadBytes,
                    UploadBytes = prev.UploadBytes,
                    PlanBytes = prev.PlanBytes,
                    Percent = prev.Percent,
                    DaysLeft = prev.DaysLeft,
                    OperatorPercent = prev.OperatorPercent,
                    OperatorRemainingGb = prev.OperatorRemainingGb,
                    OperatorSmsDate = prev.OperatorSmsDate,
                    SmsError = prev.SmsError,
                    Days = prev.Days,
                    Rates = prev.Rates
                };
                Publish(failed);
                return failed;
            }

            var counter = usage.MonthDownloadBytes + (cfg.ModemCountUpload ? usage.MonthUploadBytes : 0);
            var baseline = string.Equals(cfg.ModemBaselineCycle, usage.CycleKey, StringComparison.Ordinal) ? cfg.ModemBaselineBytes : 0;
            var used = Math.Max(0, counter - baseline);
            var plan = cfg.ModemPlanGb > 0
                ? (long)(cfg.ModemPlanGb * 1024d * 1024d * 1024d)
                : usage.DeviceLimitBytes;
            var percent = plan > 0 ? used * 100.0 / plan : -1;

            List<ModemRatePoint> rates;
            lock (_gate)
            {
                _rates.Add(new ModemRatePoint(usage.DownloadRateBytesPerSec, usage.UploadRateBytesPerSec));
                while (_rates.Count > MaxRatePoints)
                {
                    _rates.RemoveAt(0);
                }

                rates = _rates.ToList();
            }

            await PollSmsAsync(cfg, driver, ct, force).ConfigureAwait(false);
            var days = UpdateHistory(usage, used);
            var snapshot = new ModemSnapshot
            {
                Enabled = true,
                HasData = true,
                DriverName = driver.DisplayName,
                SampledLocal = usage.SampledLocal,
                UsedBytes = used,
                DownloadBytes = usage.MonthDownloadBytes,
                UploadBytes = usage.MonthUploadBytes,
                PlanBytes = plan,
                DownRate = usage.DownloadRateBytesPerSec,
                UpRate = usage.UploadRateBytesPerSec,
                ConnectedSeconds = usage.ConnectedSeconds,
                Percent = percent,
                DaysLeft = EstimateDaysLeft(usage.CycleKey, used, plan),
                OperatorPercent = _operatorPercent,
                OperatorRemainingGb = _operatorRemainingGb,
                OperatorSmsDate = _operatorSmsDate,
                SmsError = _smsError,
                Days = days,
                Rates = rates
            };

            Publish(snapshot);
            try
            {
                CheckAlerts(cfg, usage.CycleKey, snapshot);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[ModemUsageMonitor] alert: " + ex.Message);
            }

            try
            {
                await ConsiderWanRecoveryAsync(cfg, driver, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[ModemUsageMonitor] wan-recovery: " + ex.Message);
            }

            return snapshot;
        }

        /// <summary>
        /// Two different outages:
        /// 1) Cellular link down → optional auto-reboot (rate-limited).
        /// 2) Cellular up but underlay dead (no credit / only my.mci.ir) → NEVER reboot;
        ///    when underlay returns (or SMS says package/top-up), reconnect VPN once.
        /// </summary>
        private async Task ConsiderWanRecoveryAsync(
            ConfigurationService.GlobalConfig cfg,
            IModemDriver driver,
            CancellationToken ct)
        {
            var link = await driver.GetLinkStatusAsync(BuildConnection(), ct).ConfigureAwait(false);
            if (!link.Success)
            {
                Debug.WriteLine("[ModemUsageMonitor] link status: " + link.Error);
                return;
            }

            var hosts = InternetReachability.ParseHosts(
                cfg.VpnWanProbeHosts,
                InternetReachability.DefaultWanHosts);
            var underlayUp = await InternetReachability
                .IsWanReachableAsync(hosts, timeoutMs: 2000, ct)
                .ConfigureAwait(false);

            if (link.IsConnected)
            {
                _wanFailStreak = 0;

                // Captive / no-credit: SIM session is up but real sites/DNS fail.
                if (!underlayUp)
                {
                    _underlayWasDown = true;
                    if (_wanWasDown)
                    {
                        // Cellular came back but still no usable data — wait for credit/SMS/probes.
                        _wanWasDown = false;
                    }

                    return;
                }

                if (_wanWasDown || _underlayWasDown)
                {
                    _wanWasDown = false;
                    _underlayWasDown = false;
                    await TryReconnectVpnAfterDataRestoredAsync(
                            cfg,
                            "Underlay reachable again (credit/package restored?) — connecting VPN once…",
                            ct)
                        .ConfigureAwait(false);
                }

                return;
            }

            // Cellular/WAN session down on the modem itself.
            _wanWasDown = true;
            _underlayWasDown = true;
            _wanFailStreak++;

            if (!cfg.ModemAutoRebootEnabled || _rebootInFlight)
            {
                return;
            }

            var needFails = Math.Clamp(
                cfg.ModemWanFailBeforeReboot <= 0 ? 5 : cfg.ModemWanFailBeforeReboot,
                2,
                30);
            if (_wanFailStreak < needFails)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(cfg.ModemPassword))
            {
                Debug.WriteLine("[ModemUsageMonitor] auto-reboot skipped: modem password empty.");
                return;
            }

            var warnBody = Loc.T(
                "modem.reboot.warnBody",
                link.RawStatus,
                _wanFailStreak.ToString(CultureInfo.InvariantCulture));
            if (string.IsNullOrWhiteSpace(warnBody) || warnBody.StartsWith("modem.", StringComparison.Ordinal))
            {
                warnBody =
                    $"Cellular link down (status {link.RawStatus}) for {_wanFailStreak} polls. Rebooting modem in 8 seconds…";
            }

            await TryRebootModemOnceAsync(cfg, driver, ct, warnBody).ConfigureAwait(false);
        }

        /// <summary>
        /// One modem reboot with Windows alert + 8s delay + rate caps.
        /// Used for cellular-down recovery and after new package/top-up SMS.
        /// </summary>
        private async Task<bool> TryRebootModemOnceAsync(
            ConfigurationService.GlobalConfig cfg,
            IModemDriver driver,
            CancellationToken ct,
            string warnBody)
        {
            if (_rebootInFlight)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(cfg.ModemPassword))
            {
                Debug.WriteLine("[ModemUsageMonitor] reboot skipped: modem password empty.");
                return false;
            }

            if (!CanAutoReboot(cfg, out var reason))
            {
                Debug.WriteLine("[ModemUsageMonitor] reboot blocked: " + reason);
                return false;
            }

            _rebootInFlight = true;
            try
            {
                NotifyReboot(cfg, warnBody, forceWindowsAlert: true);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }

                await driver.RebootAsync(BuildConnection(), ct).ConfigureAwait(false);
                RecordReboot(cfg);
                _wanFailStreak = 0;

                var doneBody = Loc.T("modem.reboot.doneBody");
                if (string.IsNullOrWhiteSpace(doneBody) || doneBody.StartsWith("modem.", StringComparison.Ordinal))
                {
                    doneBody = "Modem reboot command sent. Waiting for it to come back…";
                }

                NotifyReboot(cfg, doneBody, forceWindowsAlert: true);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                NotifyReboot(cfg, "Modem reboot failed: " + ex.Message, forceWindowsAlert: true);
                return false;
            }
            finally
            {
                _rebootInFlight = false;
            }
        }

        private static bool CanAutoReboot(ConfigurationService.GlobalConfig cfg, out string reason)
        {
            var history = ParseRebootHistory(cfg.ModemRebootHistoryUtc);
            var now = DateTime.UtcNow;
            var perHour = Math.Clamp(cfg.ModemAutoRebootMaxPerHour <= 0 ? 1 : cfg.ModemAutoRebootMaxPerHour, 1, 5);
            var perDay = Math.Clamp(cfg.ModemAutoRebootMaxPerDay <= 0 ? 3 : cfg.ModemAutoRebootMaxPerDay, 1, 12);
            var hourCount = history.Count(t => now - t <= TimeSpan.FromHours(1));
            var dayCount = history.Count(t => now - t <= TimeSpan.FromHours(24));
            if (hourCount >= perHour)
            {
                reason = $"hour cap ({hourCount}/{perHour})";
                return false;
            }

            if (dayCount >= perDay)
            {
                reason = $"day cap ({dayCount}/{perDay})";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        private void RecordReboot(ConfigurationService.GlobalConfig cfg)
        {
            var history = ParseRebootHistory(cfg.ModemRebootHistoryUtc);
            history.Add(DateTime.UtcNow);
            history = history
                .Where(t => DateTime.UtcNow - t <= TimeSpan.FromDays(2))
                .OrderBy(t => t)
                .TakeLast(20)
                .ToList();
            var serialized = string.Join(";", history.Select(t => t.ToString("o", CultureInfo.InvariantCulture)));
            _config.UpdateGlobalConfig(c => c.ModemRebootHistoryUtc = serialized);
        }

        private static List<DateTime> ParseRebootHistory(string? raw)
        {
            var list = new List<DateTime>();
            foreach (var part in (raw ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (DateTime.TryParse(
                        part,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal,
                        out var dt))
                {
                    list.Add(dt.ToUniversalTime());
                }
            }

            return list;
        }

        private void NotifyReboot(
            ConfigurationService.GlobalConfig cfg,
            string body,
            bool forceWindowsAlert = false)
        {
            var title = Loc.T("modem.reboot.title");
            if (string.IsNullOrWhiteSpace(title) || title.StartsWith("modem.", StringComparison.Ordinal))
            {
                title = "Modem reboot";
            }

            if (forceWindowsAlert)
            {
                // Critical path: always toast + tray balloon so the user can see it on Windows.
                new NotificationService().ShowWindowsAlert(title, body, Forms.ToolTipIcon.Warning);
            }
            else if (cfg.ModemAlertToast)
            {
                new NotificationService().ShowToast(title, body);
            }

            if (cfg.ModemAlertTelegram)
            {
                TryNotifyTelegram(cfg, "🔁 " + title + "\n" + body);
            }
        }

        /// <summary>
        /// After new package / top-up SMS: notify → optional reboot → VPN once.
        /// Captive portal (only my.mci.ir) often needs a reboot after credit returns.
        /// </summary>
        private async Task RebootAfterNewPackageSmsAsync(
            ConfigurationService.GlobalConfig cfg,
            IModemDriver driver,
            string message,
            CancellationToken ct,
            bool rebootAllowed)
        {
            if ((DateTime.UtcNow - _lastDataRestoredVpnUtc).TotalMinutes < 15)
            {
                return;
            }

            _lastDataRestoredVpnUtc = DateTime.UtcNow;
            _underlayWasDown = false;

            var title = Loc.T("modem.dataRestored.title");
            if (string.IsNullOrWhiteSpace(title) || title.StartsWith("modem.", StringComparison.Ordinal))
            {
                title = "New package / top-up";
            }

            var body = string.IsNullOrWhiteSpace(message) || message.StartsWith("modem.", StringComparison.Ordinal)
                ? rebootAllowed
                    ? "New package detected — rebooting modem once, then connecting VPN…"
                    : "New package detected — connecting VPN once (auto-reboot off)…"
                : message;

            new NotificationService().ShowWindowsAlert(title, body, Forms.ToolTipIcon.Info);
            if (cfg.ModemAlertTelegram)
            {
                TryNotifyTelegram(cfg, "📶 " + title + "\n" + body);
            }

            var rebooted = false;
            if (rebootAllowed)
            {
                var warn = Loc.T("modem.reboot.afterPackageWarn");
                if (string.IsNullOrWhiteSpace(warn) || warn.StartsWith("modem.", StringComparison.Ordinal))
                {
                    warn = "New package/top-up SMS — rebooting modem in 8 seconds (once)…";
                }

                rebooted = await TryRebootModemOnceAsync(cfg, driver, ct, warn).ConfigureAwait(false);
            }

            if (!cfg.VpnEnabled)
            {
                return;
            }

            try
            {
                // If reboot was skipped or rate-limited, still try VPN after a short delay.
                if (!rebooted)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                }

                await VpnKeepAliveService.Instance.ConnectNowAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[ModemUsageMonitor] VPN after package reboot: " + ex.Message);
            }
        }

        /// <summary>
        /// Underlay came back without a package SMS (e.g. credit restored silently): VPN once, no reboot.
        /// </summary>
        private async Task TryReconnectVpnAfterDataRestoredAsync(
            ConfigurationService.GlobalConfig cfg,
            string message,
            CancellationToken ct)
        {
            if ((DateTime.UtcNow - _lastDataRestoredVpnUtc).TotalMinutes < 15)
            {
                return;
            }

            _lastDataRestoredVpnUtc = DateTime.UtcNow;

            var title = Loc.T("modem.dataRestored.title");
            if (string.IsNullOrWhiteSpace(title) || title.StartsWith("modem.", StringComparison.Ordinal))
            {
                title = "Data restored";
            }

            var body = string.IsNullOrWhiteSpace(message) || message.StartsWith("modem.", StringComparison.Ordinal)
                ? "SIM data looks available again — connecting VPN once…"
                : message;

            new NotificationService().ShowWindowsAlert(title, body, Forms.ToolTipIcon.Info);

            if (cfg.ModemAlertTelegram)
            {
                TryNotifyTelegram(cfg, "📶 " + title + "\n" + body);
            }

            if (!cfg.VpnEnabled)
            {
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                await VpnKeepAliveService.Instance.ConnectNowAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[ModemUsageMonitor] VPN after data restored: " + ex.Message);
            }
        }

        // ---- operator SMS ---------------------------------------------------------------

        private double _operatorPercent = -1;
        private double _operatorRemainingGb = -1;
        private DateTime _operatorSmsDate;
        private string _smsError = "";
        private DateTime _lastSmsPollUtc = DateTime.MinValue;

        /// <summary>Set after a failed modem login: stops automatic retries (they lock the modem) until settings are saved again.</summary>
        private volatile bool _smsLoginFailed;

        private async Task PollSmsAsync(ConfigurationService.GlobalConfig cfg, IModemDriver driver, CancellationToken ct, bool force)
        {
            if (!cfg.ModemReadSms || string.IsNullOrEmpty(cfg.ModemPassword))
            {
                _smsError = "";
                return;
            }

            if (!force && _smsLoginFailed)
            {
                return;
            }

            // Login per read is heavy for the modem: at most every 3 minutes unless forced.
            if (!force && (DateTime.UtcNow - _lastSmsPollUtc).TotalMinutes < 3)
            {
                return;
            }

            _lastSmsPollUtc = DateTime.UtcNow;
            try
            {
                var list = await driver.GetSmsAsync(new ModemConnection
                {
                    BaseUrl = cfg.ModemBaseUrl,
                    Username = cfg.ModemUsername,
                    Password = EncryptionService.Decrypt(cfg.ModemPassword)
                }, 30, ct).ConfigureAwait(false);
                _smsError = "";

                DateTime.TryParse(cfg.ModemSmsLastDate, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastDate);
                var firstRun = string.IsNullOrEmpty(cfg.ModemSmsLastDate);
                var newest = lastDate;

                // Newest usage SMS decides the displayed operator percent.
                var latestUsage = list.FirstOrDefault(m => OperatorSmsParser.TryParseUsagePercent(m.Text, out _));
                if (latestUsage != null && OperatorSmsParser.TryParseUsagePercent(latestUsage.Text, out var shown))
                {
                    _operatorPercent = shown;
                    _operatorSmsDate = latestUsage.Date;
                    _operatorRemainingGb = OperatorSmsParser.TryParseRemainingGb(latestUsage.Text, out var rem) ? rem : -1;
                }

                foreach (var m in list.OrderBy(x => x.Date))
                {
                    if (m.Date > newest)
                    {
                        newest = m.Date;
                    }

                    if (firstRun || m.Date <= lastDate)
                    {
                        continue;
                    }

                    AdvanceSmsWatermark(m.Date, ref lastDate, ref newest);

                    if (OperatorSmsParser.TryParsePackage(m.Text, out var pkg))
                    {
                        if (TryApplyPackage(m, pkg, out var total))
                        {
                            NotifyPackageAdded(cfg, pkg, total);
                        }
                        else if (IsPackageApplied(m, pkg))
                        {
                            // Package already on the plan — never reboot again (2.8.40 re-alerted after reboot reset watermark).
                            TryMarkRestoreSmsHandled(m);
                            continue;
                        }

                        if (!TryMarkRestoreSmsHandled(m))
                        {
                            continue;
                        }

                        var rebootAllowed = cfg.ModemAutoRebootEnabled;
                        var bodyKey = rebootAllowed ? "modem.dataRestored.packageSms" : "modem.dataRestored.packageSmsVpnOnly";
                        await RebootAfterNewPackageSmsAsync(
                                cfg,
                                driver,
                                Loc.T(bodyKey, pkg.Gb.ToString("0.##", CultureInfo.InvariantCulture)),
                                ct,
                                rebootAllowed)
                            .ConfigureAwait(false);
                    }
                    else if (OperatorSmsParser.TryParseDataRestored(m.Text, out var restoreReason))
                    {
                        if (!TryMarkRestoreSmsHandled(m))
                        {
                            continue;
                        }

                        var rebootAllowed = cfg.ModemAutoRebootEnabled;
                        var bodyKey = rebootAllowed ? "modem.dataRestored.sms" : "modem.dataRestored.smsVpnOnly";
                        await RebootAfterNewPackageSmsAsync(
                                cfg,
                                driver,
                                Loc.T(bodyKey, restoreReason),
                                ct,
                                rebootAllowed)
                            .ConfigureAwait(false);
                    }
                    else if (OperatorSmsParser.TryParseUsagePercent(m.Text, out var pct))
                    {
                        if (pct >= 100)
                        {
                            // Plan finished: expect captive portal until next top-up/package SMS.
                            _underlayWasDown = true;
                        }

                        NotifyOperatorSms(cfg, pct, m);
                    }
                }

                if (newest > lastDate || firstRun)
                {
                    var iso = (newest == default ? DateTime.Now : newest).ToString("o", CultureInfo.InvariantCulture);
                    _config.UpdateGlobalConfig(c => c.ModemSmsLastDate = iso);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _smsError = ex.Message;
                if (ex.Message.Contains("login", StringComparison.OrdinalIgnoreCase))
                {
                    _smsLoginFailed = true;
                }
            }
        }

        public IModemDriver Driver => ModemDriverFactory.Create(_config.LoadGlobalConfig().ModemDriver);

        public ModemConnection BuildConnection()
        {
            var cfg = _config.LoadGlobalConfig();
            return new ModemConnection
            {
                BaseUrl = cfg.ModemBaseUrl,
                Username = cfg.ModemUsername,
                Password = EncryptionService.Decrypt(cfg.ModemPassword ?? "")
            };
        }

        /// <summary>Recent inbox for the Settings "Show SMS" button.</summary>
        public async Task<IReadOnlyList<ModemSms>> ReadInboxAsync(int count, CancellationToken ct = default)
        {
            var cfg = _config.LoadGlobalConfig();
            var driver = ModemDriverFactory.Create(cfg.ModemDriver);
            return await driver.GetSmsAsync(new ModemConnection
            {
                BaseUrl = cfg.ModemBaseUrl,
                Username = cfg.ModemUsername,
                Password = EncryptionService.Decrypt(cfg.ModemPassword ?? "")
            }, count, ct).ConfigureAwait(false);
        }

        /// <summary>Adds a purchased package to the plan size once (dedupes the duplicate activation SMS).</summary>
        public bool TryApplyPackage(ModemSms sms, PackageInfo pkg, out double newPlanGb)
        {
            var key = sms.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "|"
                      + pkg.Gb.ToString("0.##", CultureInfo.InvariantCulture) + "|" + pkg.Days.ToString(CultureInfo.InvariantCulture);
            var total = 0.0;
            var added = false;
            _config.UpdateGlobalConfig(c =>
            {
                c.ModemAppliedPackages ??= new List<string>();
                if (c.ModemAppliedPackages.Contains(key))
                {
                    total = c.ModemPlanGb;
                    return;
                }

                c.ModemAppliedPackages.Add(key);
                while (c.ModemAppliedPackages.Count > 50)
                {
                    c.ModemAppliedPackages.RemoveAt(0);
                }

                c.ModemPlanGb += pkg.Gb;
                total = c.ModemPlanGb;
                added = true;
            });
            newPlanGb = total;
            return added;
        }

        public bool IsPackageApplied(ModemSms sms, PackageInfo pkg)
        {
            var key = sms.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "|"
                      + pkg.Gb.ToString("0.##", CultureInfo.InvariantCulture) + "|" + pkg.Days.ToString(CultureInfo.InvariantCulture);
            return _config.LoadGlobalConfig().ModemAppliedPackages?.Contains(key) == true;
        }

        /// <summary>Persists the SMS watermark immediately so a long reboot cannot re-process the same inbox row.</summary>
        private void AdvanceSmsWatermark(DateTime smsDate, ref DateTime lastDate, ref DateTime newest)
        {
            if (smsDate > newest)
            {
                newest = smsDate;
            }

            if (smsDate > lastDate)
            {
                lastDate = smsDate;
                var iso = smsDate.ToString("o", CultureInfo.InvariantCulture);
                _config.UpdateGlobalConfig(c => c.ModemSmsLastDate = iso);
            }
        }

        /// <summary>True the first time we handle this SMS id for package/top-up recovery.</summary>
        private bool TryMarkRestoreSmsHandled(ModemSms sms)
        {
            var id = BuildRestoreSmsId(sms);
            var added = false;
            _config.UpdateGlobalConfig(c =>
            {
                c.ModemHandledRestoreSmsIds ??= new List<string>();
                if (c.ModemHandledRestoreSmsIds.Contains(id))
                {
                    return;
                }

                c.ModemHandledRestoreSmsIds.Add(id);
                while (c.ModemHandledRestoreSmsIds.Count > 100)
                {
                    c.ModemHandledRestoreSmsIds.RemoveAt(0);
                }

                added = true;
            });
            return added;
        }

        private static string BuildRestoreSmsId(ModemSms sms)
        {
            if (!string.IsNullOrWhiteSpace(sms.Id))
            {
                return sms.Id.Trim();
            }

            var textKey = OperatorSmsParser.Normalize(sms.Text);
            return sms.Date.ToString("o", CultureInfo.InvariantCulture) + "|"
                   + StringComparer.Ordinal.GetHashCode(textKey).ToString(CultureInfo.InvariantCulture);
        }

        private void NotifyPackageAdded(ConfigurationService.GlobalConfig cfg, PackageInfo pkg, double total)
        {
            var title = Loc.T("modem.alert.packageTitle", pkg.Gb.ToString("0.##", CultureInfo.InvariantCulture));
            var body = Loc.T("modem.alert.packageBody", total.ToString("0.##", CultureInfo.InvariantCulture), pkg.Days, pkg.Expiry);
            if (cfg.ModemAlertToast)
            {
                new NotificationService().ShowToast(title, body);
            }

            if (cfg.ModemAlertTelegram)
            {
                TryNotifyTelegram(cfg, "📦 " + title + "\n" + body);
            }
        }

        private void NotifyOperatorSms(ConfigurationService.GlobalConfig cfg, double percent, ModemSms sms)
        {
            var pctText = percent.ToString("0.#", CultureInfo.InvariantCulture);
            var title = percent >= 100 ? Loc.T("modem.alert.titleFull") : Loc.T("modem.alert.smsTitle", pctText);
            var body = sms.Text.Trim();
            if (cfg.ModemAlertToast)
            {
                new NotificationService().ShowToast(title, body);
            }

            if (cfg.ModemAlertTelegram)
            {
                TryNotifyTelegram(cfg, "📶 " + title + "\n" + body);
            }
        }

        private void Publish(ModemSnapshot snapshot)
        {
            lock (_gate)
            {
                _latest = snapshot;
            }

            SnapshotChanged?.Invoke(this, snapshot);
        }

        // ---- forecast -------------------------------------------------------------------

        private static double EstimateDaysLeft(string cycleKey, long used, long plan)
        {
            if (plan <= 0 || used <= 0)
            {
                return -1;
            }

            if (used >= plan)
            {
                return 0;
            }

            var start = ParseCycleStart(cycleKey) ?? new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
            var elapsedDays = Math.Max(0.25, (DateTime.Now - start).TotalDays);
            var perDay = used / elapsedDays;
            return perDay <= 0 ? -1 : (plan - used) / perDay;
        }

        private static DateTime? ParseCycleStart(string key) =>
            DateTime.TryParseExact(key, new[] { "yyyy-M-d", "yyyy-MM-dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d
                : null;

        // ---- daily history --------------------------------------------------------------

        private void LoadHistory()
        {
            try
            {
                if (File.Exists(_historyPath))
                {
                    _history = JsonSerializer.Deserialize<Dictionary<string, DayRecord>>(File.ReadAllText(_historyPath))
                               ?? new Dictionary<string, DayRecord>();
                }
            }
            catch
            {
                _history = new Dictionary<string, DayRecord>();
            }
        }

        private List<ModemDayUsage> UpdateHistory(ModemUsage usage, long used)
        {
            lock (_gate)
            {
                var today = DateTime.Now.Date;
                _history[today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)] =
                    new DayRecord { Used = used, Cycle = usage.CycleKey };

                foreach (var key in _history.Keys.ToList())
                {
                    if (DateTime.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                        && (today - d).TotalDays > KeepDays)
                    {
                        _history.Remove(key);
                    }
                }

                if ((DateTime.UtcNow - _lastHistorySaveUtc).TotalMinutes >= 5)
                {
                    _lastHistorySaveUtc = DateTime.UtcNow;
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(_historyPath)!);
                        File.WriteAllText(_historyPath, JsonSerializer.Serialize(_history));
                    }
                    catch
                    {
                        // history is cosmetic
                    }
                }

                var result = new List<ModemDayUsage>();
                for (var i = 13; i >= 0; i--)
                {
                    var day = today.AddDays(-i);
                    var key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var prevKey = day.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    long bytes = 0;
                    if (_history.TryGetValue(key, out var cur))
                    {
                        // Needs the previous day's last reading as a baseline; a new cycle starts from zero.
                        if (_history.TryGetValue(prevKey, out var prev))
                        {
                            bytes = prev.Cycle == cur.Cycle ? Math.Max(0, cur.Used - prev.Used) : cur.Used;
                        }
                    }

                    result.Add(new ModemDayUsage(day, bytes));
                }

                return result;
            }
        }

        // ---- alerts ---------------------------------------------------------------------

        private void CheckAlerts(ConfigurationService.GlobalConfig cfg, string cycleKey, ModemSnapshot s)
        {
            if (s.Percent < 0)
            {
                return;
            }

            var thresholds = (cfg.ModemAlertThresholds ?? "")
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => int.TryParse(x.Trim().TrimEnd('%'), out var v) ? v : 0)
                .Where(v => v > 0 && v <= 200)
                .Distinct()
                .OrderBy(v => v)
                .ToList();
            if (thresholds.Count == 0)
            {
                return;
            }

            var cycle = cycleKey ?? "";
            var lastPercent = string.Equals(cfg.ModemLastAlertCycle, cycle, StringComparison.Ordinal)
                ? cfg.ModemLastAlertPercent
                : 0;

            var crossed = thresholds.Where(t => s.Percent >= t).DefaultIfEmpty(0).Max();
            if (crossed <= 0 || crossed <= lastPercent)
            {
                if (!string.Equals(cfg.ModemLastAlertCycle, cycle, StringComparison.Ordinal))
                {
                    _config.UpdateGlobalConfig(c =>
                    {
                        c.ModemLastAlertCycle = cycle;
                        c.ModemLastAlertPercent = 0;
                    });
                }

                return;
            }

            _config.UpdateGlobalConfig(c =>
            {
                c.ModemLastAlertCycle = cycle;
                c.ModemLastAlertPercent = crossed;
            });

            var title = crossed >= 100 ? Loc.T("modem.alert.titleFull") : Loc.T("modem.alert.title", crossed);
            var body = Loc.T(
                "modem.alert.body",
                s.Percent.ToString("0.#", CultureInfo.InvariantCulture),
                FormatBytes(s.UsedBytes),
                FormatBytes(s.PlanBytes),
                FormatBytes(s.RemainingBytes));

            if (cfg.ModemAlertToast)
            {
                new NotificationService().ShowToast(title, body);
            }

            if (cfg.ModemAlertTelegram)
            {
                TryNotifyTelegram(cfg, "📶 " + title + "\n" + body);
            }
        }

        private static void TryNotifyTelegram(ConfigurationService.GlobalConfig cfg, string text)
        {
            if (!cfg.TelegramEnabled)
            {
                return;
            }

            var token = EncryptionService.Decrypt(cfg.TelegramBotToken);
            if (string.IsNullOrWhiteSpace(token))
            {
                return;
            }

            var chatIds = new HashSet<long>();
            foreach (var part in (cfg.TelegramAllowedUserIds ?? "")
                         .Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (long.TryParse(part.Trim(), out var id) && id != 0)
                {
                    chatIds.Add(id);
                }
            }

            var last = TelegramChatStore.Instance.GetLastChatId();
            if (last != 0)
            {
                chatIds.Add(last);
            }

            foreach (var chatId in chatIds)
            {
                TelegramOutboundQueue.Instance.EnqueueText(token, chatId, cfg.TelegramActiveProjectPath ?? "", text);
            }
        }

        public static string FormatBytes(long bytes)
        {
            double v = Math.Max(0, bytes);
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            var i = 0;
            while (v >= 1024 && i < units.Length - 1)
            {
                v /= 1024;
                i++;
            }

            return v.ToString(i >= 3 ? "0.##" : "0.#", CultureInfo.InvariantCulture) + " " + units[i];
        }

        private void StopLoop()
        {
            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
            }
            catch
            {
            }

            _cts = null;
        }

        public void Dispose()
        {
            _disposed = true;
            StopLoop();
        }
    }
}
