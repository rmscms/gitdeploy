using System;
using System.Threading;
using System.Threading.Tasks;
using GitDeployPro.Services;
using GitDeployPro.Services.Network;

namespace GitDeployPro.Services.Vpn
{
    /// <summary>
    /// Keeps the configured VPN profile connected while GitDeployPro is running.
    /// Distinguishes WAN/internet outages from VPN-server outages so reconnects stay gentle for 48h+.
    /// </summary>
    public sealed class VpnKeepAliveService : IDisposable
    {
        public static VpnKeepAliveService Instance { get; } = new();

        private const int DefaultBurstAttempts = 8;
        private const int MinBackoffSeconds = 30;
        private const int MaxBackoffSeconds = 1800; // 30 min — long enough for overnight / multi-hour VPN outages
        private const int BaseCoolDownSeconds = 900; // 15 min
        private const int MaxCoolDownSeconds = 3600; // 1 hour — still many retries across 48h

        private readonly ConfigurationService _config = new();
        private readonly object _gate = new();
        private CancellationTokenSource? _cts;
        private Task? _loop;
        private int _reconnectAttempts;
        private int _coolDownCycles;
        private DateTime _nextReconnectUtc = DateTime.MinValue;
        private DateTime _coolDownUntilUtc = DateTime.MinValue;
        private bool _wanWasDown;
        private VpnConnectionState _state = VpnConnectionState.Disabled;
        private string _statusMessage = "";
        private bool _disposed;

        public event EventHandler<VpnStatusChangedEventArgs>? StatusChanged;

        public VpnConnectionState State
        {
            get
            {
                lock (_gate)
                {
                    return _state;
                }
            }
        }

        public string StatusMessage
        {
            get
            {
                lock (_gate)
                {
                    return _statusMessage;
                }
            }
        }

        public void StartFromConfig()
        {
            if (_disposed)
            {
                return;
            }

            StopMonitor();
            var cfg = _config.LoadGlobalConfig();
            if (!cfg.VpnEnabled)
            {
                SetStatus(VpnConnectionState.Disabled, "VPN keep-alive is off.");
                return;
            }

            _reconnectAttempts = 0;
            _coolDownCycles = 0;
            _nextReconnectUtc = DateTime.MinValue;
            _coolDownUntilUtc = DateTime.MinValue;
            _wanWasDown = false;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => RunAsync(cfg, _cts.Token));
        }

        public void ApplyConfigAndRestart()
        {
            StartFromConfig();
        }

        public async Task ConnectNowAsync(CancellationToken cancellationToken = default)
        {
            var cfg = _config.LoadGlobalConfig();
            await ConnectInternalAsync(cfg, cancellationToken, forceEvenIfWanDown: true).ConfigureAwait(false);
            if (cfg.VpnEnabled && (_cts == null || _cts.IsCancellationRequested))
            {
                StartFromConfig();
            }
        }

        public async Task DisconnectNowAsync(CancellationToken cancellationToken = default)
        {
            var cfg = _config.LoadGlobalConfig();
            var provider = VpnProviderFactory.Create(cfg.VpnProvider);
            var exe = provider.ResolveExecutablePath(VpnProviderFactory.ResolveConfiguredPath(cfg))
                      ?? throw new InvalidOperationException($"{provider.DisplayName} executable was not found.");
            SetStatus(VpnConnectionState.Idle, "Disconnecting…");
            await provider.DisconnectAsync(exe, cfg.VpnProfileName, cancellationToken).ConfigureAwait(false);
            SetStatus(VpnConnectionState.Down, "Disconnected.");
        }

        public async Task ReconnectNowAsync(CancellationToken cancellationToken = default)
        {
            var cfg = _config.LoadGlobalConfig();
            var provider = VpnProviderFactory.Create(cfg.VpnProvider);
            var exe = provider.ResolveExecutablePath(VpnProviderFactory.ResolveConfiguredPath(cfg))
                      ?? throw new InvalidOperationException($"{provider.DisplayName} executable was not found.");
            SetStatus(VpnConnectionState.Reconnecting, "Reconnecting…");
            try
            {
                await provider.ReconnectAsync(exe, cfg.VpnProfileName, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await provider.ConnectAsync(exe, cfg.VpnProfileName, cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(2500, cancellationToken).ConfigureAwait(false);
            var ok = await provider
                .IsLikelyConnectedAsync(cfg.VpnProfileName, cfg.VpnHealthProbeHost, cancellationToken)
                .ConfigureAwait(false);
            if (ok)
            {
                ResetReconnectState();
            }

            SetStatus(
                ok ? VpnConnectionState.Connected : VpnConnectionState.Down,
                ok ? "Connected." : "Still down after reconnect.");
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopMonitor();
        }

        private void StopMonitor()
        {
            try
            {
                _cts?.Cancel();
            }
            catch
            {
            }

            try
            {
                _loop?.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }

            _cts?.Dispose();
            _cts = null;
            _loop = null;
        }

        private async Task RunAsync(ConfigurationService.GlobalConfig startupCfg, CancellationToken cancellationToken)
        {
            try
            {
                var provider = VpnProviderFactory.Create(startupCfg.VpnProvider);
                var alreadyUp = await provider
                    .IsLikelyConnectedAsync(startupCfg.VpnProfileName, startupCfg.VpnHealthProbeHost, cancellationToken)
                    .ConfigureAwait(false);
                if (alreadyUp)
                {
                    SetStatus(VpnConnectionState.Connected, "VPN already connected — skipped startup connect.");
                }
                else if (startupCfg.VpnConnectOnStartup)
                {
                    var wanUp = await IsWanUpAsync(startupCfg, cancellationToken).ConfigureAwait(false);
                    if (!wanUp)
                    {
                        _wanWasDown = true;
                        SetStatus(VpnConnectionState.Down, "Internet/WAN down — waiting before VPN connect.");
                    }
                    else
                    {
                        await ConnectInternalAsync(startupCfg, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    SetStatus(VpnConnectionState.Idle, "Monitoring (connect-on-startup off).");
                }

                while (!cancellationToken.IsCancellationRequested)
                {
                    var cfg = _config.LoadGlobalConfig();
                    if (!cfg.VpnEnabled)
                    {
                        SetStatus(VpnConnectionState.Disabled, "VPN keep-alive is off.");
                        break;
                    }

                    var interval = Math.Clamp(
                        cfg.VpnHealthIntervalSeconds <= 0 ? 30 : cfg.VpnHealthIntervalSeconds,
                        10,
                        600);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(interval), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    cfg = _config.LoadGlobalConfig();
                    if (!cfg.VpnEnabled)
                    {
                        break;
                    }

                    provider = VpnProviderFactory.Create(cfg.VpnProvider);
                    var connected = await provider
                        .IsLikelyConnectedAsync(cfg.VpnProfileName, cfg.VpnHealthProbeHost, cancellationToken)
                        .ConfigureAwait(false);
                    if (connected)
                    {
                        ResetReconnectState();
                        _wanWasDown = false;
                        SetStatus(VpnConnectionState.Connected, "Connected.");
                        continue;
                    }

                    var wanUpNow = await IsWanUpAsync(cfg, cancellationToken).ConfigureAwait(false);
                    if (!wanUpNow)
                    {
                        _wanWasDown = true;
                        SetStatus(
                            VpnConnectionState.Down,
                            "Internet/WAN down — VPN reconnect paused (no OpenVPN launch).");
                        continue;
                    }

                    // WAN restored after outage → exactly one connect, not a storm.
                    if (_wanWasDown)
                    {
                        _wanWasDown = false;
                        ResetReconnectState();
                        SetStatus(VpnConnectionState.Connecting, "Internet restored — connecting VPN once…");
                        try
                        {
                            await ConnectInternalAsync(cfg, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            SetStatus(VpnConnectionState.Error, ex.Message);
                        }

                        continue;
                    }

                    if (!cfg.VpnAutoReconnect)
                    {
                        SetStatus(VpnConnectionState.Down, "VPN appears down (auto-reconnect off).");
                        continue;
                    }

                    if (DateTime.UtcNow < _coolDownUntilUtc)
                    {
                        var remainMin = Math.Max(1, (int)Math.Ceiling((_coolDownUntilUtc - DateTime.UtcNow).TotalMinutes));
                        SetStatus(
                            VpnConnectionState.Down,
                            $"VPN server likely offline — cool-down {remainMin}m then retry (keeps trying for days).");
                        continue;
                    }

                    if (DateTime.UtcNow < _nextReconnectUtc)
                    {
                        SetStatus(VpnConnectionState.Down, "VPN appears down — waiting backoff before next try.");
                        continue;
                    }

                    var burstLimit = cfg.VpnMaxReconnectAttempts > 0
                        ? cfg.VpnMaxReconnectAttempts
                        : DefaultBurstAttempts;

                    // Soft circuit: after a burst, cool down then RESET and keep trying forever.
                    // Never permanently abandon — VPN outages of many hours/days must recover.
                    if (_reconnectAttempts >= burstLimit)
                    {
                        var coolSec = Math.Min(
                            MaxCoolDownSeconds,
                            BaseCoolDownSeconds * (1 << Math.Min(_coolDownCycles, 2)));
                        _coolDownCycles++;
                        _reconnectAttempts = 0;
                        _coolDownUntilUtc = DateTime.UtcNow.AddSeconds(coolSec);
                        _nextReconnectUtc = _coolDownUntilUtc;
                        SetStatus(
                            VpnConnectionState.Down,
                            $"VPN still down after {burstLimit} tries — cooling {coolSec / 60}m then retry.");
                        continue;
                    }

                    _reconnectAttempts++;
                    var delaySec = ComputeBackoffSeconds(_reconnectAttempts);
                    _nextReconnectUtc = DateTime.UtcNow.AddSeconds(delaySec);
                    SetStatus(
                        VpnConnectionState.Reconnecting,
                        $"Reconnecting (burst {_reconnectAttempts}/{burstLimit}, next gap {FormatGap(delaySec)})…");
                    try
                    {
                        await ReconnectNowAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        SetStatus(VpnConnectionState.Error, ex.Message);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SetStatus(VpnConnectionState.Error, ex.Message);
            }
        }

        private async Task ConnectInternalAsync(
            ConfigurationService.GlobalConfig cfg,
            CancellationToken cancellationToken,
            bool forceEvenIfWanDown = false)
        {
            if (string.IsNullOrWhiteSpace(cfg.VpnProfileName))
            {
                SetStatus(VpnConnectionState.Error, "No VPN profile selected.");
                return;
            }

            var provider = VpnProviderFactory.Create(cfg.VpnProvider);
            var exe = provider.ResolveExecutablePath(VpnProviderFactory.ResolveConfiguredPath(cfg));
            if (string.IsNullOrWhiteSpace(exe))
            {
                SetStatus(VpnConnectionState.Error, $"{provider.DisplayName} executable was not found.");
                return;
            }

            var alreadyUp = await provider
                .IsLikelyConnectedAsync(cfg.VpnProfileName, cfg.VpnHealthProbeHost, cancellationToken)
                .ConfigureAwait(false);
            if (alreadyUp)
            {
                ResetReconnectState();
                SetStatus(VpnConnectionState.Connected, "Already connected.");
                return;
            }

            if (!forceEvenIfWanDown)
            {
                var wanUp = await IsWanUpAsync(cfg, cancellationToken).ConfigureAwait(false);
                if (!wanUp)
                {
                    _wanWasDown = true;
                    SetStatus(VpnConnectionState.Down, "Internet/WAN down — skipped VPN connect.");
                    return;
                }
            }

            SetStatus(VpnConnectionState.Connecting, $"Connecting {cfg.VpnProfileName}…");
            try
            {
                await provider.ConnectAsync(exe, cfg.VpnProfileName, cancellationToken).ConfigureAwait(false);
                var waitMs = VpnProviderFactory.NormalizeProviderId(cfg.VpnProvider) == VpnProviderFactory.OpenVpnConnect
                    ? 6000
                    : 3000;
                await Task.Delay(waitMs, cancellationToken).ConfigureAwait(false);
                var ok = await provider
                    .IsLikelyConnectedAsync(cfg.VpnProfileName, cfg.VpnHealthProbeHost, cancellationToken)
                    .ConfigureAwait(false);
                if (ok)
                {
                    ResetReconnectState();
                }

                SetStatus(
                    ok ? VpnConnectionState.Connected : VpnConnectionState.Connecting,
                    ok ? "Connected." : "Connect command sent — waiting for tunnel…");
            }
            catch (Exception ex)
            {
                SetStatus(VpnConnectionState.Error, ex.Message);
            }
        }

        private static async Task<bool> IsWanUpAsync(
            ConfigurationService.GlobalConfig cfg,
            CancellationToken cancellationToken)
        {
            if (!cfg.VpnRequireWanForReconnect)
            {
                return true;
            }

            var hosts = InternetReachability.ParseHosts(cfg.VpnWanProbeHosts, InternetReachability.DefaultWanHosts);
            return await InternetReachability
                .IsWanReachableAsync(hosts, timeoutMs: 2000, cancellationToken)
                .ConfigureAwait(false);
        }

        private static int ComputeBackoffSeconds(int attempt)
        {
            // 30, 60, 120, 240, 480, 960, 1800, 1800…
            var exp = Math.Min(attempt - 1, 6);
            var sec = MinBackoffSeconds * (1 << exp);
            return Math.Min(MaxBackoffSeconds, sec);
        }

        private static string FormatGap(int seconds)
        {
            if (seconds < 60)
            {
                return $"{seconds}s";
            }

            var min = seconds / 60;
            var rem = seconds % 60;
            return rem == 0 ? $"{min}m" : $"{min}m{rem}s";
        }

        private void ResetReconnectState()
        {
            _reconnectAttempts = 0;
            _coolDownCycles = 0;
            _nextReconnectUtc = DateTime.MinValue;
            _coolDownUntilUtc = DateTime.MinValue;
        }

        private void SetStatus(VpnConnectionState state, string message)
        {
            string profile;
            lock (_gate)
            {
                _state = state;
                _statusMessage = message ?? string.Empty;
                profile = _config.LoadGlobalConfig().VpnProfileName ?? string.Empty;
            }

            try
            {
                StatusChanged?.Invoke(this, new VpnStatusChangedEventArgs
                {
                    State = state,
                    Message = message ?? string.Empty,
                    ProfileName = profile
                });
            }
            catch
            {
            }
        }
    }
}
