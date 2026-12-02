using System;
using System.Threading;
using System.Threading.Tasks;

namespace GitDeployPro.Services.Vpn
{
    /// <summary>
    /// Global debounce for OpenVPN process kill/launch so keep-alive, backup, and Settings
    /// cannot spam Windows when the tunnel or WAN is unhealthy.
    /// </summary>
    public static class VpnLaunchCoordinator
    {
        private static readonly object Gate = new();
        private static DateTime _reservedUntilUtc = DateTime.MinValue;

        public static TimeSpan DefaultMinInterval { get; } = TimeSpan.FromSeconds(90);

        public static async Task WaitTurnAsync(
            TimeSpan? minInterval = null,
            CancellationToken cancellationToken = default)
        {
            var min = minInterval is { TotalSeconds: > 0 }
                ? minInterval.Value
                : DefaultMinInterval;

            TimeSpan wait;
            lock (Gate)
            {
                var now = DateTime.UtcNow;
                var readyAt = _reservedUntilUtc > now ? _reservedUntilUtc : now;
                wait = readyAt - now;
                if (wait < TimeSpan.Zero)
                {
                    wait = TimeSpan.Zero;
                }

                _reservedUntilUtc = readyAt + min;
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
