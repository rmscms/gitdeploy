using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GitDeployPro.Services.Modem
{
    /// <summary>
    /// TP-Link 4G/LTE MR-series routers (TL-MR100, TL-MR150, TL-MR6400, Archer MR200/MR400/MR600…)
    /// using the GDPR-encrypted <c>/cgi_gdpr</c> TR-098 web API (AES-128-CBC + RSA-512 NoPadding).
    /// </summary>
    public sealed class TpLinkLteModemDriver : IModemDriver
    {
        private const int ActGet = 1;
        private const int ActSet = 2;
        private const int ActDel = 4;
        private const int ActGetList = 5;
        private const int ActGetSub = 6;
        private const int ActOp = 7;

        private const int HttpRetOk = 0;
        private const int HttpErrPwdNotCorrect = 71233;
        private const int HttpErrBadRequest = 71234;

        private static readonly Regex BlockHeaderRx = new(@"^\[(\d+,\d+,\d+,\d+,\d+,\d+)\](\d+)\s*$", RegexOptions.Compiled);
        private static readonly Regex ErrorLineRx = new(@"^\[error\](\d+)\s*$", RegexOptions.Compiled);
        private static readonly Regex TokenRx = new(@"var\s+token\s*=\s*""([^""]+)""", RegexOptions.Compiled);
        private static readonly Regex RetJsRx = new(@"\$\.ret\s*=\s*(\d+)", RegexOptions.Compiled);
        private static readonly Regex RetJsonRx = new(@"""ret""\s*:\s*""?(\d+)""?", RegexOptions.Compiled);
        private static readonly Regex EeRx = new(@"var\s+ee\s*=\s*""([^""]+)""", RegexOptions.Compiled);
        private static readonly Regex NnRx = new(@"var\s+nn\s*=\s*""([^""]+)""", RegexOptions.Compiled);
        private static readonly Regex SeqRx = new(@"var\s+seq\s*=\s*""?(\d+)""?", RegexOptions.Compiled);
        private static readonly Regex AuthTimesRx = new(@"var\s+currAuthTimes\s*=\s*(\d+)", RegexOptions.Compiled);
        private static readonly Regex ForbidTimeRx = new(@"var\s+currForbidTime\s*=\s*(\d+)", RegexOptions.Compiled);

        private readonly SemaphoreSlim _gate = new(1, 1);
        private Session? _session;
        private string _sessionKey = "";
        private string _failedKey = "";
        private string _failedMessage = "";
        private DateTime _failedAtUtc = DateTime.MinValue;

        public string DriverId => ModemDriverFactory.TpLinkLte;
        public string DisplayName => "TP-Link LTE (MR series)";
        public string DefaultBaseUrl => "http://192.168.1.1";

        public override string ToString() => DisplayName;

        // ---- usage --------------------------------------------------------------------------

        public async Task<ModemUsage> GetUsageAsync(ModemConnection connection, CancellationToken cancellationToken)
        {
            var baseUrl = NormalizeBaseUrl(connection.BaseUrl);
            if (baseUrl.Length == 0)
            {
                return ModemUsage.Failed("Modem URL is empty.");
            }

            if (string.IsNullOrEmpty(connection.Password))
            {
                return ModemUsage.Failed("Modem password is required for TP-Link.");
            }

            try
            {
                return await WithSessionAsync(connection, async s =>
                {
                    var intf = await ReadLteIntfCfgAsync(s, cancellationToken).ConfigureAwait(false);
                    if (intf == null)
                    {
                        throw new InvalidOperationException("TP-Link modem did not return WAN_LTE_INTF_CFG statistics.");
                    }

                    var enablePaymentDay = ParseInt(intf, "enablePaymentDay") == 1;
                    var paymentDay = ParseInt(intf, "paymentDay");
                    var totalBytes = ParseLong(intf, "totalStatistics");
                    var curBytes = ParseLong(intf, "curStatistics");
                    var rxSpeed = ParseLong(intf, "curRxSpeed");
                    var txSpeed = ParseLong(intf, "curTxSpeed");

                    // Separate RX/TX totals if a firmware exposes them; otherwise MR firmwares report combined bytes.
                    var totalRx = ParseLong(intf, "totalRx");
                    var totalTx = ParseLong(intf, "totalTx");
                    if (totalRx == 0 && totalTx == 0)
                    {
                        totalRx = ParseLong(intf, "rxBytes");
                        totalTx = ParseLong(intf, "txBytes");
                    }

                    var activeTotal = enablePaymentDay && (curBytes > 0 || totalBytes == 0)
                        ? curBytes
                        : (totalBytes > 0 ? totalBytes : curBytes);

                    long monthDown;
                    long monthUp;
                    if (totalRx > 0 || totalTx > 0)
                    {
                        monthDown = totalRx;
                        monthUp = totalTx;
                    }
                    else
                    {
                        monthDown = activeTotal;
                        monthUp = 0;
                    }

                    var deviceLimitBytes = ParseDeviceLimitBytes(intf);
                    var cycleKey = enablePaymentDay && paymentDay is >= 1 and <= 31
                        ? BuildBillingCycleKey(DateTime.Now, paymentDay)
                        : "tplink-total";

                    return new ModemUsage
                    {
                        Success = true,
                        SampledLocal = DateTime.Now,
                        MonthDownloadBytes = monthDown,
                        MonthUploadBytes = monthUp,
                        SessionDownloadBytes = curBytes,
                        SessionUploadBytes = 0,
                        DownloadRateBytesPerSec = rxSpeed,
                        UploadRateBytesPerSec = txSpeed,
                        ConnectedSeconds = FirstPositive(intf, "curConnTime", "totalConnTime", "connectedTime"),
                        DeviceLimitBytes = deviceLimitBytes,
                        CycleKey = cycleKey
                    };
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ModemUsage.Failed(ex.Message);
            }
        }

        // ---- link status --------------------------------------------------------------------

        public async Task<ModemLinkStatus> GetLinkStatusAsync(ModemConnection connection, CancellationToken cancellationToken)
        {
            var baseUrl = NormalizeBaseUrl(connection.BaseUrl);
            if (baseUrl.Length == 0)
            {
                return ModemLinkStatus.Failed("Modem URL is empty.");
            }

            if (string.IsNullOrEmpty(connection.Password))
            {
                return ModemLinkStatus.Failed("Modem password is required for TP-Link.");
            }

            try
            {
                return await WithSessionAsync(connection, async s =>
                {
                    var res = await s.ActAsync(new[]
                    {
                        new ActItem(ActGetList, "WAN_LTE_LINK_CFG")
                    }, cancellationToken).ConfigureAwait(false);

                    var linkEntry = PickActiveLteLinkEntry(res.GetEntries(0));
                    if (linkEntry == null)
                    {
                        // Fallback for firmwares that disallow GL on WAN_LTE_LINK_CFG.
                        foreach (var stack in new[] { "2,1,0,0,0,0", "1,1,0,0,0,0" })
                        {
                            var fallback = await s.ActAsync(new[]
                            {
                                new ActItem(ActGet, "WAN_LTE_LINK_CFG", stack, attrs: new[]
                                {
                                    "enable", "connectStatus", "networkType", "simStatus", "ifName"
                                })
                            }, cancellationToken).ConfigureAwait(false);
                            linkEntry = PickActiveLteLinkEntry(fallback.GetEntries(0));
                            if (linkEntry != null && linkEntry.Fields.Count > 0)
                            {
                                break;
                            }
                        }
                    }

                    if (linkEntry == null)
                    {
                        return ModemLinkStatus.Failed("TP-Link modem did not return WAN_LTE_LINK_CFG.");
                    }

                    var rawConn = GetField(linkEntry, "connectStatus");
                    var netType = DescribeNetworkType(GetField(linkEntry, "networkType"));
                    var connected = IsTpLinkConnectedStatus(rawConn);

                    return new ModemLinkStatus
                    {
                        Success = true,
                        IsConnected = connected,
                        RawStatus = rawConn,
                        Summary = connected
                            ? $"Cellular connected (status {rawConn}" + (string.IsNullOrWhiteSpace(netType) ? ")" : $", {netType})")
                            : $"Cellular down (status {rawConn})"
                    };
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ModemLinkStatus.Failed(ex.Message);
            }
        }

        // ---- SMS ----------------------------------------------------------------------------

        public async Task<IReadOnlyList<ModemSms>> GetSmsAsync(ModemConnection connection, int count, CancellationToken cancellationToken)
        {
            var page = await GetSmsPageAsync(connection, ModemSmsBox.Inbox, 1, count, cancellationToken).ConfigureAwait(false);
            return page.Items;
        }

        public Task<ModemSmsResult> GetSmsPageAsync(ModemConnection connection, ModemSmsBox box, int page, int pageSize, CancellationToken cancellationToken)
        {
            return WithSessionAsync(connection, async s =>
            {
                var safePage = Math.Max(1, page);
                var safeSize = Math.Clamp(pageSize, 1, 50);
                var startOffset = (safePage - 1) * safeSize;
                var endOffset = startOffset + safeSize;

                var boxOid = box == ModemSmsBox.Sent ? "LTE_SMS_SENDMSGBOX" : "LTE_SMS_RECVMSGBOX";
                var entryOid = box == ModemSmsBox.Sent ? "LTE_SMS_SENDMSGENTRY" : "LTE_SMS_RECVMSGENTRY";
                var entryAttrs = box == ModemSmsBox.Sent ? SentSmsAttrs : InboxSmsAttrs;
                var idPrefix = box == ModemSmsBox.Sent ? "sent:" : "inbox:";

                // TP-Link web UI initializes box count with PageNumber=0 -> GET totalNumber, and uses 8 items/page.
                var total = await ReadSmsBoxTotalAsync(s, boxOid, cancellationToken).ConfigureAwait(false);
                if (total == 0)
                {
                    return new ModemSmsResult(Array.Empty<ModemSms>(), 0);
                }

                const int perPage = 8;
                var targetFirstTpPage = (startOffset / perPage) + 1;
                var targetLastTpPage = ((endOffset - 1) / perPage) + 1;
                var maxTpPage = (int)Math.Ceiling(total / (double)perPage);
                targetLastTpPage = Math.Min(targetLastTpPage, maxTpPage);

                var collected = new List<(int GlobalIndex, ModemSms Sms)>();
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);

                var fetchedPages = 0;
                for (var tpPageNum = targetFirstTpPage; tpPageNum <= targetLastTpPage && fetchedPages < 15; tpPageNum++)
                {
                    var p = await ReadSmsNativePageAsync(s, boxOid, entryOid, entryAttrs, tpPageNum, cancellationToken).ConfigureAwait(false);
                    fetchedPages++;
                    if (p.Entries.Count == 0)
                    {
                        break;
                    }

                    var baseIdx = (tpPageNum - 1) * perPage;
                    for (var i = 0; i < p.Entries.Count; i++)
                    {
                        var sms = ParseSmsEntry(p.Entries[i], box, idPrefix);
                        var dedupeKey = sms.Id + "|" + sms.Date.Ticks + "|" + sms.From;
                        if (seenKeys.Add(dedupeKey))
                        {
                            collected.Add((baseIdx + i, sms));
                        }
                    }
                }

                var pageItems = collected
                    .Where(x => x.GlobalIndex >= startOffset && x.GlobalIndex < endOffset)
                    .Select(x => x.Sms)
                    .OrderByDescending(x => x.Date)
                    .ToList();

                var reportedTotal = Math.Max(total, startOffset + pageItems.Count);
                return new ModemSmsResult(pageItems, reportedTotal);
            }, cancellationToken);
        }

        public Task DeleteSmsAsync(ModemConnection connection, IReadOnlyList<string> ids, CancellationToken cancellationToken)
        {
            if (ids.Count == 0)
            {
                return Task.CompletedTask;
            }

            return WithSessionAsync(connection, async s =>
            {
                var inboxTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var sentTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var raw in ids)
                {
                    var id = (raw ?? "").Trim();
                    if (id.Length == 0)
                    {
                        continue;
                    }

                    if (id.StartsWith("sent:", StringComparison.OrdinalIgnoreCase))
                    {
                        sentTargets.Add(id[5..]);
                    }
                    else if (id.StartsWith("inbox:", StringComparison.OrdinalIgnoreCase))
                    {
                        inboxTargets.Add(id[6..]);
                    }
                    else
                    {
                        inboxTargets.Add(id);
                    }
                }

                if (inboxTargets.Count > 0)
                {
                    await DeleteFromBoxAsync(s, "LTE_SMS_RECVMSGBOX", "LTE_SMS_RECVMSGENTRY", InboxSmsAttrs, inboxTargets, cancellationToken).ConfigureAwait(false);
                }

                if (sentTargets.Count > 0)
                {
                    await DeleteFromBoxAsync(s, "LTE_SMS_SENDMSGBOX", "LTE_SMS_SENDMSGENTRY", SentSmsAttrs, sentTargets, cancellationToken).ConfigureAwait(false);
                }

                return true;
            }, cancellationToken);
        }

        public Task SendSmsAsync(ModemConnection connection, string phone, string text, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidOperationException("Phone number and text are required.");
            }

            var cleanPhone = phone.Trim();
            if (cleanPhone.Contains('\r') || cleanPhone.Contains('\n'))
            {
                throw new InvalidOperationException("Phone number must not contain newline characters.");
            }

            return WithSessionAsync(connection, async s =>
            {
                await s.ActAsync(new[]
                {
                    new ActItem(ActSet, "LTE_SMS_SENDNEWMSG", attrs: new[]
                    {
                        "index=1",
                        "to=" + cleanPhone,
                        "textContent=" + EscapeActValue(text)
                    })
                }, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken);
        }

        public Task RebootAsync(ModemConnection connection, CancellationToken cancellationToken)
        {
            return WithSessionAsync(connection, async s =>
            {
                await s.ActAsync(new[]
                {
                    new ActItem(ActOp, "ACT_REBOOT")
                }, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken);
        }

        // ---- internal LTE / SMS helpers -----------------------------------------------------

        private static readonly string[] InboxSmsAttrs = { "index", "from", "content", "receivedTime", "unread" };
        private static readonly string[] SentSmsAttrs = { "index", "to", "content", "sendTime" };

        private static ActEntry? PickActiveLteIntfEntry(List<ActEntry> entries)
        {
            if (entries.Count == 0)
            {
                return null;
            }

            // TP-Link LTE routers often return stack 1,0,0,0,0,0 (unused/all-zero WAN slot) before 2,0,0,0,0,0 (real LTE).
            var active = entries.FirstOrDefault(e =>
                ParseLong(e, "totalStatistics") > 0
                || ParseLong(e, "curStatistics") > 0
                || ParseLong(e, "dailyFlow") > 0
                || ParseLong(e, "curRxSpeed") > 0
                || ParseLong(e, "curTxSpeed") > 0
                || ParseLong(e, "currentDate") > 0);
            if (active != null)
            {
                return active;
            }

            return entries.FirstOrDefault(e => e.Stack == "2,0,0,0,0,0")
                   ?? entries.LastOrDefault(e => e.Fields.Count > 0);
        }

        private static ActEntry? PickActiveLteLinkEntry(List<ActEntry> entries)
        {
            if (entries.Count == 0)
            {
                return null;
            }

            // Prefer the real LTE slot (e.g. stack 2,1,0,0,0,0 with ifName=lte0 / simStatus>0 / connectStatus>0).
            var byIfName = entries.FirstOrDefault(e =>
                GetField(e, "ifName").Contains("lte", StringComparison.OrdinalIgnoreCase));
            if (byIfName != null)
            {
                return byIfName;
            }

            var byState = entries.FirstOrDefault(e =>
                ParseInt(e, "connectStatus") > 0
                || ParseInt(e, "simStatus") > 0
                || GetField(e, "ifName").Length > 0);
            if (byState != null)
            {
                return byState;
            }

            return entries.FirstOrDefault(e => e.Stack == "2,1,0,0,0,0")
                   ?? entries.LastOrDefault(e => e.Fields.Count > 0);
        }

        private static async Task<ActEntry?> ReadLteIntfCfgAsync(Session s, CancellationToken ct)
        {
            var listRes = await s.ActAsync(new[]
            {
                new ActItem(ActGetList, "WAN_LTE_INTF_CFG")
            }, ct).ConfigureAwait(false);

            var entry = PickActiveLteIntfEntry(listRes.GetEntries(0));
            if (entry != null)
            {
                return entry;
            }

            var attrs = new[]
            {
                "dataLimit", "enablePaymentDay", "paymentDay",
                "curStatistics", "totalStatistics", "dailyFlow",
                "enableDataLimit", "limitation", "curRxSpeed", "curTxSpeed",
                "curConnTime", "totalConnTime"
            };
            foreach (var stack in new[] { "2,0,0,0,0,0", "1,0,0,0,0,0" })
            {
                var getRes = await s.ActAsync(new[]
                {
                    new ActItem(ActGet, "WAN_LTE_INTF_CFG", stack, attrs: attrs)
                }, ct).ConfigureAwait(false);
                entry = PickActiveLteIntfEntry(getRes.GetEntries(0));
                if (entry != null)
                {
                    return entry;
                }
            }

            return null;
        }

        private sealed record NativeSmsPage(List<ActEntry> Entries);

        private static async Task<int> ReadSmsBoxTotalAsync(Session s, string boxOid, CancellationToken ct)
        {
            await s.ActAsync(new[]
            {
                new ActItem(ActSet, boxOid, attrs: new[] { "PageNumber=0" })
            }, ct).ConfigureAwait(false);

            var res = await s.ActAsync(new[]
            {
                new ActItem(ActGet, boxOid, attrs: new[] { "totalNumber" })
            }, ct).ConfigureAwait(false);

            var boxEntry = res.GetEntries(0).FirstOrDefault();
            return boxEntry != null ? ParseInt(boxEntry, "totalNumber") : 0;
        }

        private static async Task<NativeSmsPage> ReadSmsNativePageAsync(
            Session s,
            string boxOid,
            string entryOid,
            string[] entryAttrs,
            int tpPage,
            CancellationToken ct)
        {
            var res = await s.ActAsync(new[]
            {
                new ActItem(ActSet, boxOid, attrs: new[] { "PageNumber=" + tpPage.ToString(CultureInfo.InvariantCulture) }),
                new ActItem(ActGetList, entryOid, attrs: entryAttrs)
            }, ct).ConfigureAwait(false);

            return new NativeSmsPage(res.GetEntries(1));
        }

        private static async Task DeleteFromBoxAsync(
            Session s,
            string boxOid,
            string entryOid,
            string[] entryAttrs,
            HashSet<string> targets,
            CancellationToken ct)
        {
            var total = await ReadSmsBoxTotalAsync(s, boxOid, ct).ConfigureAwait(false);
            if (total == 0)
            {
                return;
            }

            const int perPage = 8;
            const int maxPages = 60;
            var tpPage = 1;
            var safetyPasses = 0;

            while (targets.Count > 0 && tpPage <= maxPages && safetyPasses < 120)
            {
                safetyPasses++;
                var page = await ReadSmsNativePageAsync(s, boxOid, entryOid, entryAttrs, tpPage, ct).ConfigureAwait(false);
                if (page.Entries.Count == 0)
                {
                    break;
                }

                var matches = new List<(ActEntry Entry, string MatchedTarget)>();
                foreach (var e in page.Entries)
                {
                    var idx = GetField(e, "index");
                    if (!string.IsNullOrEmpty(idx) && targets.Contains(idx))
                    {
                        matches.Add((e, idx));
                    }
                    else if (!string.IsNullOrEmpty(e.Stack) && targets.Contains("s:" + e.Stack))
                    {
                        matches.Add((e, "s:" + e.Stack));
                    }
                }

                if (matches.Count == 0)
                {
                    if (tpPage * perPage >= total)
                    {
                        break;
                    }

                    tpPage++;
                    continue;
                }

                // Delete in reverse stack order so lower stack indices don't shift while deleting.
                foreach (var m in matches.OrderByDescending(m => ParseStackLeadingInt(m.Entry.Stack)))
                {
                    await s.ActAsync(new[]
                    {
                        new ActItem(ActDel, entryOid, m.Entry.Stack)
                    }, ct).ConfigureAwait(false);
                    targets.Remove(m.MatchedTarget);
                }

                // Refresh total & re-read the same tpPage because deleting shifts subsequent items onto this page.
                total = await ReadSmsBoxTotalAsync(s, boxOid, ct).ConfigureAwait(false);
            }
        }

        private static ModemSms ParseSmsEntry(ActEntry entry, ModemSmsBox box, string idPrefix)
        {
            var idx = GetField(entry, "index");
            var id = !string.IsNullOrEmpty(idx) ? idPrefix + idx : idPrefix + "s:" + entry.Stack;

            var peer = box == ModemSmsBox.Sent
                ? FirstNonEmpty(entry, "to", "phone", "from")
                : FirstNonEmpty(entry, "from", "phone", "to");

            var rawDate = box == ModemSmsBox.Sent
                ? FirstNonEmpty(entry, "sendTime", "receivedTime", "time", "date")
                : FirstNonEmpty(entry, "receivedTime", "sendTime", "time", "date");

            var date = DateTime.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed
                : DateTime.MinValue;

            var text = UnescapeActValue(GetField(entry, "content"));
            var unread = box == ModemSmsBox.Inbox && GetField(entry, "unread") == "1";

            return new ModemSms(id, date, peer, text, unread);
        }

        private static long ParseDeviceLimitBytes(ActEntry intf)
        {
            if (ParseInt(intf, "enableDataLimit") == 0 && ParseLong(intf, "dataLimit") == 0 && ParseLong(intf, "limitation") == 0)
            {
                return 0;
            }

            var limitation = ParseLong(intf, "limitation");
            var dataLimit = ParseLong(intf, "dataLimit");
            var raw = limitation > 0 ? limitation : dataLimit;
            if (raw <= 0)
            {
                return 0;
            }

            // TP-Link MR firmwares store limitation in bytes (large values) or MB/GB when accompanied by a unit field.
            var unit = FirstNonEmpty(intf, "limitationUnit", "dataLimitUnit", "limitUnit");
            if (string.Equals(unit, "1", StringComparison.Ordinal) || string.Equals(unit, "GB", StringComparison.OrdinalIgnoreCase))
            {
                return raw * 1024L * 1024L * 1024L;
            }

            if (string.Equals(unit, "0", StringComparison.Ordinal) || string.Equals(unit, "MB", StringComparison.OrdinalIgnoreCase))
            {
                return raw < 1024L * 1024L ? raw * 1024L * 1024L : raw;
            }

            return raw;
        }

        internal static string BuildBillingCycleKey(DateTime nowLocal, int paymentDay)
        {
            var clampedDay = Math.Clamp(paymentDay, 1, DateTime.DaysInMonth(nowLocal.Year, nowLocal.Month));
            if (nowLocal.Day >= clampedDay)
            {
                return $"{nowLocal.Year}-{nowLocal.Month}-{clampedDay}";
            }

            var prev = nowLocal.AddMonths(-1);
            var prevDay = Math.Clamp(paymentDay, 1, DateTime.DaysInMonth(prev.Year, prev.Month));
            return $"{prev.Year}-{prev.Month}-{prevDay}";
        }

        internal static bool IsTpLinkConnectedStatus(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var s = raw.Trim();
            if (string.Equals(s, "4", StringComparison.Ordinal)
                || string.Equals(s, "connected", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) && code == 4;
        }

        private static string DescribeNetworkType(string raw) => raw.Trim() switch
        {
            "0" => "No Service",
            "1" => "2G GSM",
            "2" => "3G WCDMA",
            "3" => "4G LTE",
            "4" => "3G TD-SCDMA",
            "5" => "CDMA 1x",
            "6" => "CDMA Ev-Do",
            "7" => "4G+ LTE",
            "8" => "5G NR",
            _ => raw
        };

        // ---- session cache ------------------------------------------------------------------

        private async Task<T> WithSessionAsync<T>(ModemConnection c, Func<Session, Task<T>> action, CancellationToken ct)
        {
            var baseUrl = NormalizeBaseUrl(c.BaseUrl);
            if (baseUrl.Length == 0)
            {
                throw new InvalidOperationException("Modem URL is empty.");
            }

            if (string.IsNullOrEmpty(c.Password))
            {
                throw new InvalidOperationException("Modem password is required for TP-Link.");
            }

            var user = string.IsNullOrWhiteSpace(c.Username) ? "admin" : c.Username.Trim();
            var key = baseUrl + "|" + user + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(c.Password)));

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    var session = await EnsureSessionAsync(baseUrl, user, c.Password, key, ct).ConfigureAwait(false);
                    try
                    {
                        return await action(session).ConfigureAwait(false);
                    }
                    catch (ModemSessionExpiredException) when (attempt == 0)
                    {
                        DisposeSession();
                    }
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<Session> EnsureSessionAsync(string baseUrl, string user, string password, string key, CancellationToken ct)
        {
            if (_session != null && _sessionKey == key)
            {
                return _session;
            }

            // Never retry wrong credentials blindly: TP-Link locks login after 5 failed attempts.
            if (_failedKey == key && (DateTime.UtcNow - _failedAtUtc).TotalMinutes < 10)
            {
                throw new InvalidOperationException(_failedMessage);
            }

            DisposeSession();

            var handler = new HttpClientHandler { UseCookies = false };
            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            var session = new Session(http, baseUrl);
            try
            {
                await session.LoginAsync(user, password, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("login", StringComparison.OrdinalIgnoreCase))
            {
                _failedKey = key;
                _failedMessage = ex.Message;
                _failedAtUtc = DateTime.UtcNow;
                http.Dispose();
                throw;
            }
            catch
            {
                http.Dispose();
                throw;
            }

            _failedKey = "";
            _session = session;
            _sessionKey = key;
            return session;
        }

        private void DisposeSession()
        {
            try
            {
                _session?.Dispose();
            }
            catch
            {
                // best effort
            }

            _session = null;
            _sessionKey = "";
        }

        // ---- TP-Link cgi_gdpr session & crypto ----------------------------------------------

        internal sealed class ActItem
        {
            public int Type { get; }
            public string Oid { get; }
            public string Stack { get; }
            public string ParentStack { get; }
            public IReadOnlyList<string> Attrs { get; }

            public ActItem(
                int type,
                string oid,
                string stack = "0,0,0,0,0,0",
                string parentStack = "0,0,0,0,0,0",
                IReadOnlyList<string>? attrs = null)
            {
                Type = type;
                Oid = oid;
                Stack = stack;
                ParentStack = parentStack;
                Attrs = attrs ?? Array.Empty<string>();
            }
        }

        internal sealed class ActEntry
        {
            public string Stack { get; init; } = "";
            public Dictionary<string, string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        internal sealed class ActResponse
        {
            public Dictionary<int, List<ActEntry>> ByIndex { get; } = new();
            public int ErrorCode { get; set; }

            public List<ActEntry> GetEntries(int actIndex) =>
                ByIndex.TryGetValue(actIndex, out var list) ? list : new List<ActEntry>();
        }

        private sealed class Session : IDisposable
        {
            private readonly HttpClient _http;
            private readonly string _base;
            private string _cookie = "";
            private string _token = "";
            private string _nn = "";
            private string _ee = "";
            private long _seq;
            private string _hash = "";
            private string _aesKey = "";
            private string _aesIv = "";

            public Session(HttpClient http, string baseUrl)
            {
                _http = http;
                _base = baseUrl;
            }

            public async Task LoginAsync(string user, string password, CancellationToken ct)
            {
                // 1) Fetch RSA public key (nn, ee) and sequence counter (seq)
                var parmText = await SendRawAsync(HttpMethod.Post, "/cgi/getParm?_=" + NowMs(), null, ct).ConfigureAwait(false);
                var parmRet = TryParseRetCode(parmText);
                if (parmRet.HasValue && parmRet.Value != HttpRetOk)
                {
                    throw new InvalidOperationException($"TP-Link modem getParm error (code {parmRet.Value}).");
                }

                ParseRsaParams(parmText, out _nn, out _ee, out _seq);

                // 2) Prepare session AES-128-CBC key/IV + MD5(username+password)
                _aesKey = GenerateAscii16();
                _aesIv = GenerateAscii16();
                _hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(user + password))).ToLowerInvariant();

                var (sign, encData) = PreparePayload(user + "\n" + password, isLogin: true);
                var loginPath = "/cgi/login?data=" + Uri.EscapeDataString(encData)
                                + "&sign=" + sign
                                + "&Action=1&LoginStatus=0&isMobile=0&_=" + NowMs();

                var loginText = await SendRawAsync(HttpMethod.Post, loginPath, null, ct).ConfigureAwait(false);
                var loginRet = TryParseRetCode(loginText);

                if (loginRet == HttpErrPwdNotCorrect)
                {
                    var authTimes = AuthTimesRx.Match(loginText);
                    var forbid = ForbidTimeRx.Match(loginText);
                    if (forbid.Success && int.TryParse(forbid.Groups[1].Value, out var secs) && secs > 0)
                    {
                        throw new InvalidOperationException($"TP-Link modem login locked (wait {secs}s).");
                    }

                    var suffix = authTimes.Success ? $" (attempt {authTimes.Groups[1].Value}/5)" : "";
                    throw new InvalidOperationException("TP-Link modem login failed: wrong username or password" + suffix + ".");
                }

                if (loginRet == HttpErrBadRequest)
                {
                    throw new InvalidOperationException("TP-Link modem login failed (bad request, code 71234).");
                }

                if (loginRet.HasValue && loginRet.Value != HttpRetOk)
                {
                    throw new InvalidOperationException($"TP-Link modem login failed (code {loginRet.Value}).");
                }

                // 3) Fetch index page to extract TokenID
                var indexHtml = await SendRawAsync(HttpMethod.Get, "/?_=" + NowMs(), null, ct).ConfigureAwait(false);
                var tokMatch = TokenRx.Match(indexHtml);
                if (!tokMatch.Success || string.IsNullOrWhiteSpace(tokMatch.Groups[1].Value))
                {
                    throw new InvalidOperationException("TP-Link modem login failed: could not obtain TokenID.");
                }

                _token = tokMatch.Groups[1].Value;
            }

            public async Task<ActResponse> ActAsync(IReadOnlyList<ActItem> acts, CancellationToken ct)
            {
                var payload = BuildActPayload(acts);
                var (sign, encData) = PreparePayload(payload, isLogin: false);
                var body = "sign=" + sign + "\r\ndata=" + encData + "\r\n";

                string? raw = null;
                for (var retry = 0; retry < 3; retry++)
                {
                    using var req = CreateRequest(HttpMethod.Post, "/cgi_gdpr?_=" + NowMs(), body);
                    using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                    var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    CaptureCookie(resp);

                    if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        throw new ModemSessionExpiredException($"TP-Link session expired (HTTP {(int)resp.StatusCode}).");
                    }

                    var isTransient = resp.StatusCode is HttpStatusCode.InternalServerError or HttpStatusCode.NotAcceptable
                                      || text.Contains("<title>500 Internal Server Error</title>", StringComparison.OrdinalIgnoreCase)
                                      || text.Contains("<title>406 Not Acceptable</title>", StringComparison.OrdinalIgnoreCase);
                    if (!isTransient)
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            throw new InvalidOperationException($"TP-Link modem HTTP {(int)resp.StatusCode}.");
                        }

                        raw = text;
                        break;
                    }

                    if (retry < 2)
                    {
                        await Task.Delay(120, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Persistent 500 on /cgi_gdpr is also how TP-Link rejects an invalidated session
                        // (e.g. when the user logged in from a browser).
                        throw new ModemSessionExpiredException($"TP-Link session expired or rejected (HTTP {(int)resp.StatusCode}).");
                    }
                }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    return new ActResponse();
                }

                if (raw.TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    throw new ModemSessionExpiredException("TP-Link session expired (received HTML login page).");
                }

                string decrypted;
                try
                {
                    decrypted = AesDecrypt(_aesKey, _aesIv, raw.Trim());
                }
                catch
                {
                    throw new ModemSessionExpiredException("TP-Link session expired (could not decrypt response).");
                }

                var parsed = ParseActResponse(decrypted);
                if (parsed.ErrorCode is 4503 or 71233 or 71234)
                {
                    throw new ModemSessionExpiredException($"TP-Link session error (code {parsed.ErrorCode}).");
                }

                return parsed;
            }

            private async Task<string> SendRawAsync(HttpMethod method, string path, string? body, CancellationToken ct)
            {
                using var req = CreateRequest(method, path, body);
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                CaptureCookie(resp);
                var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"TP-Link modem HTTP {(int)resp.StatusCode} on {path.Split('?')[0]}.");
                }

                return text;
            }

            private HttpRequestMessage CreateRequest(HttpMethod method, string path, string? body)
            {
                var req = new HttpRequestMessage(method, _base + path);
                req.Headers.TryAddWithoutValidation("Referer", _base + "/");
                req.Headers.TryAddWithoutValidation("Accept", "*/*");
                if (_cookie.Length > 0)
                {
                    req.Headers.TryAddWithoutValidation("Cookie", _cookie);
                }

                if (_token.Length > 0)
                {
                    req.Headers.TryAddWithoutValidation("TokenID", _token);
                }

                if (body != null)
                {
                    req.Content = new StringContent(body, Encoding.UTF8, "text/plain");
                }

                return req;
            }

            private void CaptureCookie(HttpResponseMessage resp)
            {
                if (!resp.Headers.TryGetValues("Set-Cookie", out var values))
                {
                    return;
                }

                foreach (var header in values)
                {
                    var pair = header.Split(';')[0].Trim();
                    if (!pair.StartsWith("JSESSIONID=", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var val = pair["JSESSIONID=".Length..].Trim();
                    if (val.Length > 0 && !string.Equals(val, "deleted", StringComparison.OrdinalIgnoreCase))
                    {
                        _cookie = pair;
                    }
                }
            }

            private (string Sign, string Data) PreparePayload(string plain, bool isLogin)
            {
                var encData = AesEncrypt(_aesKey, _aesIv, plain);
                var seqVal = _seq + encData.Length;
                var signPlain = isLogin
                    ? $"key={_aesKey}&iv={_aesIv}&h={_hash}&s={seqVal}"
                    : $"h={_hash}&s={seqVal}";
                var sign = RsaEncryptNoPadding(signPlain, _nn, _ee);
                return (sign, encData);
            }

            public void Dispose() => _http.Dispose();
        }

        // ---- crypto & wire-format helpers (internal for testing) ----------------------------

        internal static string BuildActPayload(IReadOnlyList<ActItem> acts)
        {
            var types = new StringBuilder();
            var body = new StringBuilder();
            for (var i = 0; i < acts.Count; i++)
            {
                var a = acts[i];
                if (i > 0)
                {
                    types.Append('&');
                }

                types.Append(a.Type.ToString(CultureInfo.InvariantCulture));
                body.Append('[')
                    .Append(a.Oid).Append('#')
                    .Append(a.Stack).Append('#')
                    .Append(a.ParentStack).Append(']')
                    .Append(i.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(a.Attrs.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");

                if (a.Attrs.Count > 0)
                {
                    body.Append(string.Join("\r\n", a.Attrs));
                }

                body.Append("\r\n");
            }

            return types + "\r\n" + body;
        }

        internal static ActResponse ParseActResponse(string response)
        {
            var result = new ActResponse();
            ActEntry? current = null;

            foreach (var rawLine in response.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                if (line[0] == '[')
                {
                    var errMatch = ErrorLineRx.Match(line);
                    if (errMatch.Success && int.TryParse(errMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
                    {
                        result.ErrorCode = code;
                        current = null;
                        continue;
                    }

                    var blkMatch = BlockHeaderRx.Match(line);
                    if (blkMatch.Success && int.TryParse(blkMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actIdx))
                    {
                        current = new ActEntry { Stack = blkMatch.Groups[1].Value };
                        if (!result.ByIndex.TryGetValue(actIdx, out var list))
                        {
                            list = new List<ActEntry>();
                            result.ByIndex[actIdx] = list;
                        }

                        list.Add(current);
                        continue;
                    }
                }

                var eq = line.IndexOf('=');
                if (eq > 0 && current != null)
                {
                    var k = line[..eq].Trim();
                    var v = line[(eq + 1)..];
                    current.Fields[k] = v;
                }
            }

            return result;
        }

        internal static string AesEncrypt(string key16, string iv16, string plain)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = Encoding.UTF8.GetBytes(key16);
            aes.IV = Encoding.UTF8.GetBytes(iv16);

            using var enc = aes.CreateEncryptor();
            var bytes = Encoding.UTF8.GetBytes(plain);
            var cipher = enc.TransformFinalBlock(bytes, 0, bytes.Length);
            return Convert.ToBase64String(cipher);
        }

        internal static string AesDecrypt(string key16, string iv16, string base64)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = Encoding.UTF8.GetBytes(key16);
            aes.IV = Encoding.UTF8.GetBytes(iv16);

            using var dec = aes.CreateDecryptor();
            var cipher = Convert.FromBase64String(base64);
            var plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
            return Encoding.UTF8.GetString(plain);
        }

        internal static string RsaEncryptNoPadding(string plain, string nnHex, string eeHex)
        {
            var nnClean = nnHex.Trim();
            var eeClean = eeHex.Trim();
            if ((nnClean.Length & 1) == 1)
            {
                nnClean = "0" + nnClean;
            }

            if ((eeClean.Length & 1) == 1)
            {
                eeClean = "0" + eeClean;
            }

            var rsaByteLen = nnClean.Length / 2;
            var rsaHexLen = nnClean.Length;

            var n = new BigInteger(Convert.FromHexString(nnClean), isUnsigned: true, isBigEndian: true);
            var e = new BigInteger(Convert.FromHexString(eeClean), isUnsigned: true, isBigEndian: true);

            var dataBytes = Encoding.UTF8.GetBytes(plain);
            var sb = new StringBuilder();

            for (var pos = 0; pos < dataBytes.Length; pos += rsaByteLen)
            {
                var block = new byte[rsaByteLen];
                var count = Math.Min(rsaByteLen, dataBytes.Length - pos);
                Buffer.BlockCopy(dataBytes, pos, block, 0, count);

                var m = new BigInteger(block, isUnsigned: true, isBigEndian: true);
                var c = BigInteger.ModPow(m, e, n);
                var cHex = Convert.ToHexString(c.ToByteArray(isUnsigned: true, isBigEndian: true)).ToLowerInvariant();
                if (cHex.Length < rsaHexLen)
                {
                    cHex = cHex.PadLeft(rsaHexLen, '0');
                }

                sb.Append(cHex);
            }

            return sb.ToString();
        }

        internal static void ParseRsaParams(string text, out string nn, out string ee, out long seq)
        {
            var mEe = EeRx.Match(text);
            var mNn = NnRx.Match(text);
            var mSeq = SeqRx.Match(text);
            if (mEe.Success && mNn.Success && mSeq.Success && long.TryParse(mSeq.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out seq))
            {
                ee = mEe.Groups[1].Value.Trim();
                nn = mNn.Groups[1].Value.Trim();
                return;
            }

            // Newer MR600 v5 firmware returns JSON: {"ee":"010001","nn":"...","seq":"...","ret":0}
            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                using var doc = JsonDocument.Parse(text[start..(end + 1)]);
                var root = doc.RootElement;
                ee = root.GetProperty("ee").GetString()?.Trim() ?? "";
                nn = root.GetProperty("nn").GetString()?.Trim() ?? "";
                var seqEl = root.GetProperty("seq");
                var seqStr = seqEl.ValueKind == JsonValueKind.Number ? seqEl.GetRawText() : seqEl.GetString() ?? "";
                if (ee.Length > 0 && nn.Length >= 64 && long.TryParse(seqStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out seq))
                {
                    return;
                }
            }

            throw new InvalidOperationException("TP-Link modem did not return valid RSA parameters from /cgi/getParm.");
        }

        private static int? TryParseRetCode(string text)
        {
            var m = RetJsRx.Match(text);
            if (!m.Success)
            {
                m = RetJsonRx.Match(text);
            }

            return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                ? code
                : null;
        }

        private static string GenerateAscii16()
        {
            var ts = NowMs();
            var rnd = RandomNumberGenerator.GetInt32(100_000_000, 999_999_999).ToString(CultureInfo.InvariantCulture);
            return (ts + rnd)[..16];
        }

        private static string NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

        private static string NormalizeBaseUrl(string? raw) => (raw ?? "").Trim().TrimEnd('/');

        private static string EscapeActValue(string value) =>
            value.Replace("\r", "\x11", StringComparison.Ordinal).Replace("\n", "\x12", StringComparison.Ordinal);

        private static string UnescapeActValue(string value) =>
            value.Replace("\x11", "\r", StringComparison.Ordinal).Replace("\x12", "\n", StringComparison.Ordinal);

        private static string GetField(ActEntry entry, string key) =>
            entry.Fields.TryGetValue(key, out var v) ? v.Trim() : "";

        private static string FirstNonEmpty(ActEntry entry, params string[] keys)
        {
            foreach (var k in keys)
            {
                var v = GetField(entry, k);
                if (v.Length > 0)
                {
                    return v;
                }
            }

            return "";
        }

        private static int ParseInt(ActEntry entry, string key) =>
            int.TryParse(GetField(entry, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

        private static long ParseLong(ActEntry entry, string key)
        {
            var raw = GetField(entry, key);
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
            {
                return l;
            }

            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 0)
            {
                return (long)d;
            }

            return 0;
        }

        private static long FirstPositive(ActEntry entry, params string[] keys)
        {
            foreach (var k in keys)
            {
                var v = ParseLong(entry, k);
                if (v > 0)
                {
                    return v;
                }
            }

            return 0;
        }

        private static int ParseStackLeadingInt(string stack)
        {
            var comma = stack.IndexOf(',');
            var head = comma > 0 ? stack[..comma] : stack;
            return int.TryParse(head, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        }
    }
}
