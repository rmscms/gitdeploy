using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GitDeployPro.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GitDeployPro.Services
{
    public class ConfigurationService
    {
        private const string GlobalConfigFile = "global_config.json";
        private const string ConnectionsFile = "connections.json"; // New file for stored connections
        private const string SessionFoldersFile = "session_folders.json"; // Session Manager folder structure
        private const string ProjectConfigFile = ".gitdeploy.config";

        /// <summary>How many recent project folders to keep in global config.</summary>
        public const int MaxRecentProjects = 100;

        /// <summary>How many recent projects the title-bar popup shows before "More…".</summary>
        public const int RecentProjectsPopupVisible = 10;

        public string GetAppDataFolder() => GetAppDataPath();

        private string GetAppDataPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string folder = Path.Combine(appData, "GitDeployPro");
            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
            }
            return folder;
        }

        public class GlobalConfig
        {
            public string LastProjectPath { get; set; } = "";
            public List<RecentProjectEntry> RecentProjects { get; set; } = new();
            public string DefaultSshKeyPath { get; set; } = "";
            public List<TerminalCommandPreset> TerminalPresets { get; set; } = new();

            /// <summary>Trusted Telegram SSH presets (inline buttons, per project).</summary>
            public List<TelegramTerminalCommand> TelegramTerminalCommands { get; set; } = new();

            /// <summary>Multi-group / topic Telegram Ops &amp; fixed-project routing rules.</summary>
            public List<TelegramGroupRule> TelegramGroupRules { get; set; } = new();

            /// <summary>
            /// Saved-commands UI: "dock" (strip above terminal) or "float" (helper tool window).
            /// </summary>
            public string TerminalPresetsUiMode { get; set; } = "dock";

            /// <summary>
            /// When a file opens on Deploy: "dock" (center overlay) or "float" (separate window).
            /// </summary>
            public string DeployEditorOpenMode { get; set; } = "dock";

            /// <summary>xterm font size for all terminals (10–20). Default matches the toolbar.</summary>
            public double TerminalFontSize { get; set; } = 14;

            /// <summary>xterm foreground hex for all terminals. Default Gray (#D4D4D4).</summary>
            public string TerminalForeground { get; set; } = "#D4D4D4";

            /// <summary>Terminal command autocomplete (ghost text + Tab).</summary>
            public bool TerminalAutocompleteEnabled { get; set; } = true;

            /// <summary>Highlight unknown commands in terminal (prefix not in dictionary).</summary>
            public bool TerminalDictionaryModeEnabled { get; set; }

            /// <summary>Suggestion catalog for terminal autocomplete (global + per-project).</summary>
            public List<TerminalSuggestion> TerminalSuggestions { get; set; } = new();

            public List<BackupSchedule> BackupSchedules { get; set; } = new();
            public List<BackupHistoryEntry> BackupHistory { get; set; } = new();
            public bool LaunchOnStartup { get; set; }

            /// <summary>
            /// One-time notice after migrating portable EXE into the install folder.
            /// </summary>
            public bool HasShownInstallMigrationNotice { get; set; }

            /// <summary>
            /// Mirror of HKCU install directory for About/Settings display.
            /// </summary>
            public string InstallDirectory { get; set; } = "";

            public bool ShowBackupSchedulerLocalhostWarning { get; set; } = true;
            public bool MinimizeToTray { get; set; } = true;
            public bool EnablePerformanceSampling { get; set; }
            public DateTime? LastUpdateCheckUtc { get; set; }

            /// <summary>Last version for which the What's New modal was shown.</summary>
            public string LastSeenWhatsNewVersion { get; set; } = "";

            /// <summary>
            /// App-wide theme id (default | dark | custom pack ids). Persists across pages and restarts.
            /// </summary>
            public string AppThemeId { get; set; } = "midnight-blue";

            /// <summary>
            /// UI language code: <c>en</c> (default) or <c>fa</c>.
            /// </summary>
            public string UiLanguage { get; set; } = "en";

            /// <summary>
            /// Default parallel FTP/SFTP workers for Commit + Deploy uploads (1–8).
            /// </summary>
            public int DeployDefaultWorkers { get; set; } = 8;

            /// <summary>
            /// Deploy page auto-refresh interval in seconds. Default 10 (current behavior).
            /// Allowed: 10, 30, 60, or 0 = off. Full remote fetch still runs less often.
            /// </summary>
            public int DeployAutoRefreshSeconds { get; set; } = 10;

            /// <summary>
            /// Legacy alias kept in sync with <see cref="AppThemeId"/> for older configs / Deploy UI.
            /// </summary>
            public string DeployThemeId { get; set; } = "default";

            /// <summary>
            /// Custom theme pack filenames under %AppData%\GitDeployPro\Themes\.
            /// </summary>
            public List<string> CustomThemeFiles { get; set; } = new();

            /// <summary>When true, the Telegram long-poller runs while the app is open.</summary>
            public bool TelegramEnabled { get; set; }

            /// <summary>Bot token from BotFather, stored via DPAPI.</summary>
            public string TelegramBotToken { get; set; } = "";

            /// <summary>Comma-separated Telegram user ids allowed to talk to the bot.</summary>
            public string TelegramAllowedUserIds { get; set; } = "";

            /// <summary>Project path that inbound Telegram messages attach to.</summary>
            public string TelegramActiveProjectPath { get; set; } = "";

            /// <summary>When true, real project-chat messages are sent to Cursor CLI agent.</summary>
            public bool CursorAgentEnabled { get; set; }

            /// <summary>Optional full path to agent / cursor-agent executable.</summary>
            public string CursorAgentPath { get; set; } = "";

            /// <summary>Optional model id passed to Cursor CLI (--model).</summary>
            public string CursorAgentModel { get; set; } = "";

            /// <summary>
            /// Max minutes for one Cursor agent turn (ACP <c>session/prompt</c> or one-shot CLI).
            /// Default 30; clamped to 5–180 when applied.
            /// </summary>
            public int CursorAgentTurnTimeoutMinutes { get; set; } = 30;

            /// <summary>Clamped turn timeout (5–180 minutes, default 30).</summary>
            public TimeSpan GetCursorAgentTurnTimeout()
            {
                var minutes = CursorAgentTurnTimeoutMinutes;
                if (minutes <= 0)
                {
                    minutes = 30;
                }

                minutes = Math.Clamp(minutes, 5, 180);
                return TimeSpan.FromMinutes(minutes);
            }

            /// <summary>Daily auto-clean of Cursor chats + disk cache while GitDeployPro is open.</summary>
            public bool CursorAutoCleanEnabled { get; set; }

            /// <summary>Delete chats older than this many days (1–3650).</summary>
            public int CursorAutoCleanOlderThanDays { get; set; } = 30;

            /// <summary>Local time of day to run, e.g. 03:30.</summary>
            public string CursorAutoCleanTimeLocal { get; set; } = "03:30";

            /// <summary>Purge orphan agentKv blobs / composer.content.</summary>
            public bool CursorAutoCleanPurgeOrphans { get; set; } = true;

            /// <summary>VACUUM state.vscdb after chat cleanup.</summary>
            public bool CursorAutoCleanVacuum { get; set; } = true;

            /// <summary>Also run Safe disk clear (caches + DB backups).</summary>
            public bool CursorAutoCleanDiskCache { get; set; } = true;

            /// <summary>If true, force-quit Cursor when auto-clean needs the DB. Default false = skip that day.</summary>
            public bool CursorAutoCleanForceQuit { get; set; }

            public DateTime? CursorAutoCleanLastRunUtc { get; set; }

            public string CursorAutoCleanLastResult { get; set; } = "";

            /// <summary>
            /// When true, Telegram only gets "Still working" every ~30s for any agent engine
            /// (Cursor / Claude). Tool and thinking detail stay in the in-app chat.
            /// </summary>
            public bool TelegramQuietProgress { get; set; }

            /// <summary>Legacy JSON key — migrated into <see cref="TelegramQuietProgress"/>.</summary>
            public bool CursorTelegramQuietProgress { get; set; }

            /// <summary>Active AI agent engine for Telegram turns: cursor | claude | google.</summary>
            public string AgentEngine { get; set; } = "cursor";

            /// <summary>When true, Claude Code CLI bridge can run project chats (when AgentEngine=claude).</summary>
            public bool ClaudeAgentEnabled { get; set; }

            /// <summary>Optional full path to the claude executable.</summary>
            public string ClaudeCliPath { get; set; } = "";

            /// <summary>Optional model alias/id passed to Claude Code (--model), e.g. sonnet | opus | haiku.</summary>
            public string ClaudeAgentModel { get; set; } = "";

            /// <summary>Claude Code permission mode: acceptEdits | bypassPermissions.</summary>
            public string ClaudePermissionMode { get; set; } = "bypassPermissions";

            /// <summary>Max minutes for one Claude Code turn. Default 30; clamped to 5–180 when applied.</summary>
            public int ClaudeAgentTurnTimeoutMinutes { get; set; } = 30;

            /// <summary>Clamped Claude turn timeout (5–180 minutes, default 30).</summary>
            public TimeSpan GetClaudeAgentTurnTimeout()
            {
                var minutes = ClaudeAgentTurnTimeoutMinutes;
                if (minutes <= 0)
                {
                    minutes = 30;
                }

                return TimeSpan.FromMinutes(Math.Clamp(minutes, 5, 180));
            }

            /// <summary>When true, Google Antigravity CLI (agy) bridge can run project chats (when AgentEngine=google).</summary>
            public bool GoogleAgentEnabled { get; set; } = true;

            /// <summary>Optional full path to the agy executable.</summary>
            public string GoogleCliPath { get; set; } = "";

            /// <summary>Default model id passed to Google Antigravity CLI (--model). Default: gemini-helium.</summary>
            public string GoogleAgentModel { get; set; } = "gemini-helium";

            /// <summary>Default reasoning effort passed to agy (--effort): low | medium | high | xhigh | max. Default: medium.</summary>
            public string GoogleAgentEffort { get; set; } = "medium";

            /// <summary>Google Antigravity CLI execution mode: bypassPermissions | accept-edits | auto | plan.</summary>
            public string GooglePermissionMode { get; set; } = "bypassPermissions";

            /// <summary>Max minutes for one Google AI turn. Default 30; clamped to 5–180 when applied.</summary>
            public int GoogleAgentTurnTimeoutMinutes { get; set; } = 30;

            /// <summary>Clamped Google AI turn timeout (5–180 minutes, default 30).</summary>
            public TimeSpan GetGoogleAgentTurnTimeout()
            {
                var minutes = GoogleAgentTurnTimeoutMinutes;
                if (minutes <= 0)
                {
                    minutes = 30;
                }

                return TimeSpan.FromMinutes(Math.Clamp(minutes, 5, 180));
            }

            /// <summary>Password for encrypted server-config export/import (DPAPI at rest).</summary>
            public string ServerBackupPassword { get; set; } = "";

            /// <summary>When true, VPN keep-alive / connect helpers are active.</summary>
            public bool VpnEnabled { get; set; }

            /// <summary>VPN provider id: OpenVpnConnect (default) or OpenVpn (community GUI).</summary>
            public string VpnProvider { get; set; } = "OpenVpnConnect";

            /// <summary>Optional full path to openvpn-gui.exe (community).</summary>
            public string VpnOpenVpnGuiPath { get; set; } = "";

            /// <summary>Optional full path to OpenVPNConnect.exe.</summary>
            public string VpnOpenVpnConnectPath { get; set; } = "";

            /// <summary>Selected OpenVPN profile name (without or with .ovpn).</summary>
            public string VpnProfileName { get; set; } = "";

            /// <summary>Connect the selected profile when GitDeployPro starts.</summary>
            public bool VpnConnectOnStartup { get; set; }

            /// <summary>When the tunnel drops, try reconnect automatically.</summary>
            public bool VpnAutoReconnect { get; set; } = true;

            /// <summary>Seconds between health checks.</summary>
            public int VpnHealthIntervalSeconds { get; set; } = 30;

            /// <summary>
            /// Burst size before a cool-down pause. 0 = default soft burst (8).
            /// Never permanently stops — after cool-down it keeps trying (48h+ VPN outages OK).
            /// </summary>
            public int VpnMaxReconnectAttempts { get; set; }

            /// <summary>Optional host/IP to ping as VPN health probe.</summary>
            public string VpnHealthProbeHost { get; set; } = "";

            /// <summary>When true, auto-reconnect waits until WAN/internet probes succeed.</summary>
            public bool VpnRequireWanForReconnect { get; set; } = true;

            /// <summary>Comma-separated hosts for underlay probes (domestic first recommended).</summary>
            public string VpnWanProbeHosts { get; set; } = "178.22.122.100,185.51.200.2,1.1.1.1,8.8.8.8";

            /// <summary>When true, the SIM modem data-usage monitor polls the modem and raises alerts.</summary>
            public bool ModemEnabled { get; set; }

            /// <summary>Modem driver id (see ModemDriverFactory), e.g. HuaweiHiLink.</summary>
            public string ModemDriver { get; set; } = "HuaweiHiLink";

            /// <summary>Modem admin base URL, e.g. http://192.168.8.1</summary>
            public string ModemBaseUrl { get; set; } = "http://192.168.8.1";

            public string ModemUsername { get; set; } = "admin";

            /// <summary>Modem admin password, stored via DPAPI.</summary>
            public string ModemPassword { get; set; } = "";

            /// <summary>Plan size in GB (0 = use the limit configured in the modem, if any).</summary>
            public double ModemPlanGb { get; set; }

            /// <summary>Seconds between polls (clamped 15–3600).</summary>
            public int ModemPollSeconds { get; set; } = 60;

            /// <summary>Comma-separated usage percentages that raise an alert once per cycle.</summary>
            public string ModemAlertThresholds { get; set; } = "70,80,90,100";

            public bool ModemAlertTelegram { get; set; } = true;

            public bool ModemAlertToast { get; set; } = true;

            /// <summary>Count upload in usage (most operators bill both directions).</summary>
            public bool ModemCountUpload { get; set; } = true;

            /// <summary>Cycle key + highest threshold already alerted (so each alert fires once per cycle).</summary>
            public string ModemLastAlertCycle { get; set; } = "";

            public int ModemLastAlertPercent { get; set; }

            /// <summary>Read the modem inbox (needs the modem password) and alert on operator usage SMS.</summary>
            public bool ModemReadSms { get; set; } = true;

            /// <summary>Modem counter value (bytes) at the last "reset": usage shown = counter − baseline (same cycle only).</summary>
            public long ModemBaselineBytes { get; set; }

            /// <summary>Local agent API (127.0.0.1 only). Off by default; keys are managed in Settings → Agent API.</summary>
            public bool AgentApiEnabled { get; set; }

            public int AgentApiPort { get; set; } = 47821;

            public string ModemBaselineCycle { get; set; } = "";

            /// <summary>Date of the newest SMS already processed (ISO 8601).</summary>
            public string ModemSmsLastDate { get; set; } = "";

            /// <summary>Package activations already added to the plan (date|GB|days) so each counts once.</summary>
            public List<string> ModemAppliedPackages { get; set; } = new();

            /// <summary>Modem SMS ids that already triggered package/top-up reboot/VPN (prevents repeat alerts).</summary>
            public List<string> ModemHandledRestoreSmsIds { get; set; } = new();

            /// <summary>When true, reboot the HiLink modem if LAN works but WAN stays down.</summary>
            public bool ModemAutoRebootEnabled { get; set; }

            /// <summary>Consecutive WAN-fail polls (while modem LAN is reachable) before reboot.</summary>
            public int ModemWanFailBeforeReboot { get; set; } = 5;

            /// <summary>Hard cap: modem reboots per rolling hour.</summary>
            public int ModemAutoRebootMaxPerHour { get; set; } = 1;

            /// <summary>Hard cap: modem reboots per rolling day.</summary>
            public int ModemAutoRebootMaxPerDay { get; set; } = 3;

            /// <summary>ISO-8601 UTC timestamps of recent auto-reboots (semicolon-separated).</summary>
            public string ModemRebootHistoryUtc { get; set; } = "";
        }

        public class RecentProjectEntry
        {
            public string Path { get; set; } = "";
            public DateTime LastOpenedUtc { get; set; } = AppTimeService.UtcNow;
        }

        // --- Connection Profiles Management ---

        public static event EventHandler? ConnectionsChanged;

        public List<ConnectionProfile> LoadConnections()
        {
            try
            {
                var path = Path.Combine(GetAppDataPath(), ConnectionsFile);
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var list = JsonConvert.DeserializeObject<List<ConnectionProfile>>(json);
                    if (list != null)
                    {
                        foreach (var profile in list)
                        {
                            profile.PathMappings ??= new List<PathMapping>();
                        }
                    }
                    return list ?? new List<ConnectionProfile>();
                }
            }
            catch { }
            return new List<ConnectionProfile>();
        }

        public void SaveConnections(List<ConnectionProfile> profiles)
        {
            try
            {
                var path = Path.Combine(GetAppDataPath(), ConnectionsFile);
                File.WriteAllText(path, JsonConvert.SerializeObject(profiles, Formatting.Indented));
                ConnectionsChanged?.Invoke(null, EventArgs.Empty);
            }
            catch { }
        }

        public void AddOrUpdateConnection(ConnectionProfile profile)
        {
            var connections = LoadConnections();
            var existing = connections.FirstOrDefault(x => x.Id == profile.Id);
            
            if (existing != null)
            {
                connections.Remove(existing);
            }
            connections.Add(profile);
            SaveConnections(connections);
        }

        public void DeleteConnection(string id)
        {
            var connections = LoadConnections();
            var existing = connections.FirstOrDefault(x => x.Id == id);
            if (existing != null)
            {
                connections.Remove(existing);
                SaveConnections(connections);
            }
        }

        // --- Session Folders Management (Tree Structure) ---

        public List<SessionFolder> LoadSessionFolders()
        {
            try
            {
                var path = Path.Combine(GetAppDataPath(), SessionFoldersFile);
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var list = JsonConvert.DeserializeObject<List<SessionFolder>>(json);
                    return list ?? new List<SessionFolder>();
                }
            }
            catch { }
            return new List<SessionFolder>();
        }

        public void SaveSessionFolders(List<SessionFolder> folders)
        {
            try
            {
                var path = Path.Combine(GetAppDataPath(), SessionFoldersFile);
                File.WriteAllText(path, JsonConvert.SerializeObject(folders, Formatting.Indented));
            }
            catch { }
        }

        public void AddOrUpdateSessionFolder(SessionFolder folder)
        {
            var folders = LoadSessionFolders();
            var existing = folders.FirstOrDefault(x => x.Id == folder.Id);
            
            if (existing != null)
            {
                folders.Remove(existing);
            }
            folders.Add(folder);
            SaveSessionFolders(folders);
        }

        public void DeleteSessionFolder(string id)
        {
            var folders = LoadSessionFolders();
            var existing = folders.FirstOrDefault(x => x.Id == id);
            if (existing != null)
            {
                // Move all connections from this folder to root (null folder)
                var connections = LoadConnections();
                foreach (var conn in connections.Where(c => c.FolderId == id))
                {
                    conn.FolderId = null;
                }
                SaveConnections(connections);

                // Delete child folders (move them to parent or root)
                var childFolders = folders.Where(f => f.ParentFolderId == id).ToList();
                foreach (var child in childFolders)
                {
                    child.ParentFolderId = existing.ParentFolderId;
                }
                SaveSessionFolders(folders);

                folders.Remove(existing);
                SaveSessionFolders(folders);
            }
        }

        // --- Global Config Management ---
        public GlobalConfig LoadGlobalConfig()
        {
            try
            {
                // Try AppData first
                var appDataPath = Path.Combine(GetAppDataPath(), GlobalConfigFile);
                if (File.Exists(appDataPath))
                {
                    return LoadConfigFromFile(appDataPath);
                }

                // Fallback to local directory (migration logic)
                var localPath = Path.Combine(AppContext.BaseDirectory, GlobalConfigFile);
                if (File.Exists(localPath))
                {
                    var config = LoadConfigFromFile(localPath);
                    // Save to AppData immediately to migrate
                    SaveGlobalConfig(config);
                    return config;
                }
            }
            catch { }
            return new GlobalConfig();
        }

        private GlobalConfig LoadConfigFromFile(string path)
        {
            var json = File.ReadAllText(path);
            var token = JToken.Parse(json);
            var config = token.ToObject<GlobalConfig>() ?? new GlobalConfig();

            if ((config.RecentProjects == null || config.RecentProjects.Count == 0) &&
                token["RecentProjects"] is JArray legacyArray)
            {
                var now = AppTimeService.UtcNow;
                int offset = 0;
                var migrated = legacyArray
                    .Where(t => t.Type == JTokenType.String)
                    .Select(t => t.Value<string>() ?? string.Empty)
                    .Where(pathValue => !string.IsNullOrWhiteSpace(pathValue))
                    .Select(pathValue => new RecentProjectEntry
                    {
                        Path = pathValue,
                        LastOpenedUtc = now.AddSeconds(-(offset++))
                    })
                    .ToList();

                if (migrated.Count > 0)
                {
                    config.RecentProjects = migrated;
                }
            }

            config.RecentProjects ??= new List<RecentProjectEntry>();
            config.TerminalPresets ??= new List<TerminalCommandPreset>();
            config.TerminalSuggestions ??= new List<TerminalSuggestion>();
            config.TelegramTerminalCommands ??= new List<TelegramTerminalCommand>();
            config.BackupSchedules ??= new List<BackupSchedule>();
            config.BackupHistory ??= new List<BackupHistoryEntry>();
            MigrateAppThemeId(config, token);
            MigrateTelegramQuietProgress(config, token);
            if (string.Equals(config.AgentEngine?.Trim(), "codex", StringComparison.OrdinalIgnoreCase))
            {
                // Codex engine was removed; fall back to the default.
                config.AgentEngine = "cursor";
            }

            return config;
        }

        /// <summary>
        /// Prefer TelegramQuietProgress; copy from legacy CursorTelegramQuietProgress when needed.
        /// Keeps both fields aligned on save for older readers.
        /// </summary>
        private static void MigrateTelegramQuietProgress(GlobalConfig config, JToken token)
        {
            var hasNew = token is JObject jo && jo.Property("TelegramQuietProgress", StringComparison.OrdinalIgnoreCase) != null;
            if (!hasNew && config.CursorTelegramQuietProgress)
            {
                config.TelegramQuietProgress = true;
            }

            // Keep legacy field in sync so older code / partial configs still work.
            config.CursorTelegramQuietProgress = config.TelegramQuietProgress;
        }

        /// <summary>
        /// Prefer AppThemeId; migrate from DeployThemeId when the new field was absent.
        /// Keeps both ids aligned for backward compatibility.
        /// </summary>
        private static void MigrateAppThemeId(GlobalConfig config, JToken token)
        {
            var appThemeToken = token["AppThemeId"];
            var hasAppTheme = appThemeToken != null && appThemeToken.Type != JTokenType.Null
                              && !string.IsNullOrWhiteSpace(appThemeToken.ToString());

            if (!hasAppTheme && !string.IsNullOrWhiteSpace(config.DeployThemeId))
            {
                config.AppThemeId = config.DeployThemeId;
            }

            if (string.IsNullOrWhiteSpace(config.AppThemeId))
            {
                config.AppThemeId = "dark";
            }

            config.DeployThemeId = config.AppThemeId;
        }

        public string ResolveAppThemeId()
        {
            var config = LoadGlobalConfig();
            return string.IsNullOrWhiteSpace(config.AppThemeId) ? "dark" : config.AppThemeId;
        }

        public void SetAppThemeId(string themeId)
        {
            var id = string.IsNullOrWhiteSpace(themeId) ? "dark" : themeId.Trim();
            UpdateGlobalConfig(cfg =>
            {
                cfg.AppThemeId = id;
                cfg.DeployThemeId = id;
            });
        }

        public void SaveGlobalConfig(GlobalConfig config)
        {
            try
            {
            config ??= new GlobalConfig();
            config.RecentProjects ??= new List<RecentProjectEntry>();
            config.TerminalPresets ??= new List<TerminalCommandPreset>();
            config.TerminalSuggestions ??= new List<TerminalSuggestion>();
            config.TelegramTerminalCommands ??= new List<TelegramTerminalCommand>();
            config.BackupSchedules ??= new List<BackupSchedule>();
            config.BackupHistory ??= new List<BackupHistoryEntry>();

                var path = Path.Combine(GetAppDataPath(), GlobalConfigFile);
                File.WriteAllText(path, JsonConvert.SerializeObject(config, Formatting.Indented));
            }
            catch { }
        }

        public void AddRecentProject(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            var config = LoadGlobalConfig();
            config.RecentProjects ??= new List<RecentProjectEntry>();

            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(path);
            }
            catch
            {
                normalizedPath = path;
            }

            var existing = config.RecentProjects.FirstOrDefault(p =>
                string.Equals(p.Path, normalizedPath, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                existing.LastOpenedUtc = AppTimeService.UtcNow;
            }
            else
            {
                config.RecentProjects.Add(new RecentProjectEntry
                {
                    Path = normalizedPath,
                    LastOpenedUtc = AppTimeService.UtcNow
                });
            }

            config.RecentProjects = config.RecentProjects
                .OrderByDescending(p => p.LastOpenedUtc)
                .Take(MaxRecentProjects)
                .ToList();

            config.LastProjectPath = normalizedPath;
            SaveGlobalConfig(config);
        }

        /// <summary>
        /// Removes a project from the app recent list / last project only.
        /// Does not delete any files on disk.
        /// </summary>
        /// <returns>The next LastProjectPath after removal (may be empty).</returns>
        public string RemoveRecentProject(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return LoadGlobalConfig().LastProjectPath ?? string.Empty;
            }

            var config = LoadGlobalConfig();
            config.RecentProjects ??= new List<RecentProjectEntry>();

            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(path);
            }
            catch
            {
                normalizedPath = path;
            }

            config.RecentProjects = config.RecentProjects
                .Where(p => !string.Equals(p.Path, normalizedPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.LastOpenedUtc)
                .Take(MaxRecentProjects)
                .ToList();

            if (string.Equals(config.LastProjectPath, normalizedPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(TryNormalizePath(config.LastProjectPath), normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                config.LastProjectPath = config.RecentProjects.FirstOrDefault()?.Path ?? string.Empty;
            }

            SaveGlobalConfig(config);
            return config.LastProjectPath ?? string.Empty;
        }

        private static string TryNormalizePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        public void UpdateGlobalConfig(Action<GlobalConfig> update)
        {
            if (update == null) return;

            var config = LoadGlobalConfig();
            update(config);
            SaveGlobalConfig(config);
        }

        // Project Config Management
        public bool HasProjectConfigFile(string projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
            {
                return false;
            }

            try
            {
                return File.Exists(Path.Combine(projectPath, ProjectConfigFile));
            }
            catch
            {
                return false;
            }
        }

        public ProjectConfig LoadProjectConfig(string projectPath)
        {
            try
            {
                if (string.IsNullOrEmpty(projectPath) || !Directory.Exists(projectPath))
                    return new ProjectConfig();

                var path = Path.Combine(projectPath, ProjectConfigFile);
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var config = JsonConvert.DeserializeObject<ProjectConfig>(json) ?? new ProjectConfig();
                    config.LocalProjectPath = string.IsNullOrWhiteSpace(config.LocalProjectPath) ? projectPath : config.LocalProjectPath;
                    if (string.IsNullOrWhiteSpace(config.DefaultSourceBranch))
                    {
                        config.DefaultSourceBranch = "master";
                    }

                    if (string.IsNullOrWhiteSpace(config.DefaultTargetBranch) ||
                        string.Equals(config.DefaultSourceBranch, config.DefaultTargetBranch, StringComparison.OrdinalIgnoreCase))
                    {
                        config.DefaultTargetBranch = ResolveDefaultTargetBranch(config.DefaultSourceBranch);
                    }

                    return config;
                }
            }
            catch { }
            
            // Return default config with the path set
            return new ProjectConfig { LocalProjectPath = projectPath };
        }

        public void SaveProjectConfig(ProjectConfig config)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(config.DefaultSourceBranch))
                {
                    config.DefaultSourceBranch = "master";
                }

                if (string.IsNullOrWhiteSpace(config.DefaultTargetBranch) ||
                    string.Equals(config.DefaultSourceBranch, config.DefaultTargetBranch, StringComparison.OrdinalIgnoreCase))
                {
                    config.DefaultTargetBranch = ResolveDefaultTargetBranch(config.DefaultSourceBranch);
                }

                if (string.IsNullOrEmpty(config.LocalProjectPath) || !Directory.Exists(config.LocalProjectPath))
                    return;

                var path = Path.Combine(config.LocalProjectPath, ProjectConfigFile);
                
                // Ensure we can write to it if it exists (handle Hidden/ReadOnly)
                if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    FileAttributes attributes = fi.Attributes;
                    bool changed = false;

                    if ((attributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
                    {
                        attributes &= ~FileAttributes.ReadOnly;
                        changed = true;
                    }
                    if ((attributes & FileAttributes.Hidden) == FileAttributes.Hidden)
                    {
                        attributes &= ~FileAttributes.Hidden;
                        changed = true;
                    }

                    if (changed)
                    {
                        fi.Attributes = attributes;
                    }
                }

                File.WriteAllText(path, JsonConvert.SerializeObject(config, Formatting.Indented));
                
                // Hide the config file
                try
                {
                    var fileInfo = new FileInfo(path);
                    fileInfo.Attributes |= FileAttributes.Hidden;
                }
                catch { }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save project config: {ex.Message}");
            }
        }

        private static string ResolveDefaultTargetBranch(string sourceBranch)
        {
            foreach (var candidate in new[] { "production", "master", "main", "release" })
            {
                if (!string.Equals(sourceBranch, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            return string.IsNullOrWhiteSpace(sourceBranch) ? "production" : $"{sourceBranch}-deploy";
        }
    }
}