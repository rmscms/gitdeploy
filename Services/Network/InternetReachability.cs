using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace GitDeployPro.Services.Network
{
    /// <summary>
    /// Cheap WAN/underlay probes so VPN reconnect does not storm when the ISP/modem is down.
    /// </summary>
    public static class InternetReachability
    {
        /// <summary>
        /// Domestic DNS first (Iran-friendly), then international.
        /// So a wartime international block does not look like “no internet”.
        /// </summary>
        public static readonly string[] DefaultWanHosts =
        {
            "178.22.122.100", // Shecan
            "185.51.200.2",   // Shecan secondary
            "1.1.1.1",
            "8.8.8.8"
        };

        /// <summary>
        /// Returns true if at least one public host answers ICMP within timeout.
        /// Empty host list → treat as reachable (caller skipped the gate).
        /// </summary>
        public static async Task<bool> IsWanReachableAsync(
            IEnumerable<string>? hosts,
            int timeoutMs = 2000,
            CancellationToken cancellationToken = default)
        {
            var list = (hosts ?? Array.Empty<string>())
                .Select(h => (h ?? string.Empty).Trim())
                .Where(h => h.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();

            if (list.Count == 0)
            {
                return true;
            }

            foreach (var host in list)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync(host, timeoutMs).ConfigureAwait(false);
                    if (reply.Status == IPStatus.Success)
                    {
                        return true;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // try next host
                }
            }

            return false;
        }

        public static IReadOnlyList<string> ParseHosts(string? csv, IEnumerable<string>? fallback = null)
        {
            var parsed = (csv ?? string.Empty)
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(h => h.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (parsed.Count > 0)
            {
                return parsed;
            }

            return (fallback ?? DefaultWanHosts).ToList();
        }
    }
}
