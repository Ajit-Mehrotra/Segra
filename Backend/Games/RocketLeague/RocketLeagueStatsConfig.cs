using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Serilog;

namespace Segra.Backend.Games.RocketLeague
{
    /// <summary>
    /// Locates and configures Rocket League's official Stats API INI file (<c>TAStatsAPI.ini</c> / <c>DefaultStatsAPI.ini</c>)
    /// and resolves local Steam account IDs from <c>loginusers.vdf</c>.
    /// </summary>
    internal static class RocketLeagueStatsConfig
    {
        public const int DefaultPort = 49123;
        public const int DefaultPacketSendRate = 10;
        public const string SectionHeader = "[TAGame.MatchStatsExporter_TA]";

        public sealed record ConfigSetupResult(int Port, bool EnabledNow, bool RestartRequired, string? ActiveIniPath);

        /// <summary>
        /// Ensures Rocket League's official Stats API has a positive <c>PacketSendRate</c> and returns the TCP port to connect to.
        /// </summary>
        public static ConfigSetupResult EnsureEnabled(string? exePath)
        {
            var iniPaths = FindConfigPaths(exePath);
            int port = DefaultPort;
            bool anyAlreadyEnabled = false;
            bool updatedAny = false;
            string? activePath = iniPaths.FirstOrDefault();

            foreach (var path in iniPaths)
            {
                try
                {
                    string content = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
                    int parsedPort = ParsePort(content);
                    if (path == activePath)
                        port = parsedPort;

                    double currentRate = ParsePacketSendRate(content);
                    if (currentRate > 0)
                    {
                        anyAlreadyEnabled = true;
                        continue;
                    }

                    string updated = SetPacketSendRate(content, DefaultPacketSendRate);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, updated);
                    updatedAny = true;
                    Log.Information($"[RL] Enabled Rocket League Stats API (PacketSendRate={DefaultPacketSendRate}, Port={parsedPort}) in {path}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    Log.Warning($"[RL] Could not update {path} due to permissions (set PacketSendRate={DefaultPacketSendRate} under {SectionHeader} as administrator): {ex.Message}");
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RL] Failed reading/updating Stats API config at {path}: {ex.Message}");
                }
            }

            if (iniPaths.Count == 0)
            {
                Log.Warning("[RL] Could not find Rocket League config directory for TAStatsAPI.ini; attempting default port 49123");
            }

            bool restartRequired = updatedAny && !anyAlreadyEnabled;
            return new ConfigSetupResult(port, anyAlreadyEnabled || updatedAny, restartRequired, activePath);
        }

        public static List<string> FindConfigPaths(string? exePath)
        {
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddCandidate(string path)
            {
                if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
                    results.Add(path);
            }

            // 1. Install directory derived from the running RocketLeague.exe (<InstallDir>\Binaries\Win64\RocketLeague.exe)
            if (!string.IsNullOrEmpty(exePath))
            {
                var installDir = ResolveInstallDirFromExe(exePath);
                if (installDir != null)
                {
                    var configDir = Path.Combine(installDir, "TAGame", "Config");
                    var taPath = Path.Combine(configDir, "TAStatsAPI.ini");
                    var defaultPath = Path.Combine(configDir, "DefaultStatsAPI.ini");
                    if (File.Exists(taPath))
                        AddCandidate(taPath);
                    else if (File.Exists(defaultPath))
                        AddCandidate(defaultPath);
                    else if (Directory.Exists(configDir))
                        AddCandidate(taPath);
                }
            }

            // 2. Epic Games Launcher manifest ("Sugar" is Rocket League's Epic AppName)
            var epicDir = FindEpicInstallDir();
            if (epicDir != null)
            {
                var configDir = Path.Combine(epicDir, "TAGame", "Config");
                var taPath = Path.Combine(configDir, "TAStatsAPI.ini");
                var defaultPath = Path.Combine(configDir, "DefaultStatsAPI.ini");
                if (File.Exists(taPath))
                    AddCandidate(taPath);
                else if (File.Exists(defaultPath))
                    AddCandidate(defaultPath);
                else if (Directory.Exists(configDir))
                    AddCandidate(taPath);
            }

            // 3. Documents\My Games\Rocket League\TAGame\Config\TAStatsAPI.ini (including OneDrive Documents)
            foreach (var docsDir in GetDocumentsFolders())
            {
                var rlConfigDir = Path.Combine(docsDir, "My Games", "Rocket League", "TAGame", "Config");
                var taPath = Path.Combine(rlConfigDir, "TAStatsAPI.ini");
                if (File.Exists(taPath) || Directory.Exists(rlConfigDir))
                    AddCandidate(taPath);
            }

            return results;
        }

        public static string? ResolveInstallDirFromExe(string exePath)
        {
            try
            {
                var dir = Path.GetDirectoryName(exePath);
                for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
                {
                    if (Directory.Exists(Path.Combine(dir, "TAGame", "Config")))
                        return dir;
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch
            {
                // ignore invalid paths
            }
            return null;
        }

        public static int ParsePort(string iniContent)
        {
            if (string.IsNullOrEmpty(iniContent))
                return DefaultPort;

            bool inSection = false;
            foreach (var rawLine in iniContent.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inSection = line.Equals(SectionHeader, StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inSection)
                    continue;

                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;

                var key = line[..eq].Trim();
                if (key.Equals("Port", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line[(eq + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) &&
                    port is > 0 and <= 65535)
                {
                    return port;
                }
            }

            return DefaultPort;
        }

        public static double ParsePacketSendRate(string iniContent)
        {
            if (string.IsNullOrEmpty(iniContent))
                return 0;

            bool inSection = false;
            foreach (var rawLine in iniContent.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inSection = line.Equals(SectionHeader, StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inSection)
                    continue;

                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;

                var key = line[..eq].Trim();
                if (key.Equals("PacketSendRate", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(line[(eq + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double rate))
                {
                    return rate;
                }
            }

            return 0;
        }

        public static string SetPacketSendRate(string iniContent, int rate)
        {
            string nl = iniContent.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            if (string.IsNullOrWhiteSpace(iniContent))
                return $"{SectionHeader}{nl}Port={DefaultPort}{nl}PacketSendRate={rate}{nl}";

            var lines = iniContent.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            var output = new List<string>(lines.Length + 2);
            bool inSection = false;
            bool written = false;

            foreach (var rawLine in lines)
            {
                var trimmed = rawLine.Trim();
                if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                {
                    if (inSection && !written)
                    {
                        output.Add($"PacketSendRate={rate}");
                        written = true;
                    }
                    inSection = trimmed.Equals(SectionHeader, StringComparison.OrdinalIgnoreCase);
                    output.Add(rawLine);
                    continue;
                }

                if (inSection)
                {
                    int eq = trimmed.IndexOf('=');
                    if (eq > 0 && trimmed[..eq].Trim().Equals("PacketSendRate", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!written)
                        {
                            output.Add($"PacketSendRate={rate}");
                            written = true;
                        }
                        continue;
                    }
                }

                output.Add(rawLine);
            }

            if (!written)
            {
                if (!inSection)
                    output.Add(SectionHeader);
                output.Add($"PacketSendRate={rate}");
            }

            return string.Join(nl, output) + nl;
        }

        /// <summary>
        /// Reads local Steam64 and Epic account IDs from Steam's <c>loginusers.vdf</c> and Rocket League's
        /// <c>Launch.log</c> / Epic Games Launcher config so the local Rocket League player can be matched by
        /// <c>PrimaryId</c> on both Steam and Epic installs even when no camera target is reported.
        /// </summary>
        public static HashSet<string> FindLocalPlayerIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var vdfPath in GetSteamLoginUsersPaths())
            {
                try
                {
                    if (!File.Exists(vdfPath))
                        continue;
                    var content = File.ReadAllText(vdfPath);
                    foreach (var id in ParseSteamLoginUsersIds(content))
                        ids.Add(id);
                }
                catch
                {
                    // ignore unreadable steam files
                }
            }

            foreach (var docsDir in GetDocumentsFolders())
            {
                var launchLog = Path.Combine(docsDir, "My Games", "Rocket League", "TAGame", "Logs", "Launch.log");
                try
                {
                    if (!File.Exists(launchLog))
                        continue;
                    using var stream = new FileStream(launchLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    // Only scan the first ~256 KB where login/account IDs are written at startup
                    var buffer = new char[262144];
                    int read = reader.Read(buffer, 0, buffer.Length);
                    if (read > 0)
                    {
                        foreach (var id in ParseLaunchLogAccountIds(new string(buffer, 0, read)))
                            ids.Add(id);
                    }
                }
                catch
                {
                    // ignore unreadable log
                }
            }

            return ids;
        }

        public static IEnumerable<string> ParseLaunchLogAccountIds(string logContent)
        {
            if (string.IsNullOrEmpty(logContent))
                yield break;

            // Matches Epic|<32-hex>|0, Steam|<17-digits>|0, or EpicAccountId=<32-hex>
            foreach (Match match in Regex.Matches(logContent, @"(?:Epic|Steam)\|([A-Fa-f0-9]{32}|7656119\d{10})\|"))
            {
                if (match.Groups.Count > 1)
                    yield return match.Groups[1].Value;
            }

            foreach (Match match in Regex.Matches(logContent, @"EpicAccountId[=:\s""]+([A-Fa-f0-9]{32})", RegexOptions.IgnoreCase))
            {
                if (match.Groups.Count > 1)
                    yield return match.Groups[1].Value;
            }
        }

        public static IEnumerable<string> ParseSteamLoginUsersIds(string vdfContent)
        {
            if (string.IsNullOrEmpty(vdfContent))
                yield break;

            // SteamID64 keys are 17-digit numbers starting with 7656119
            foreach (Match match in Regex.Matches(vdfContent, "\"(7656119\\d{10})\"\\s*\\{"))
            {
                if (match.Groups.Count > 1)
                    yield return match.Groups[1].Value;
            }
        }

        private static string? FindEpicInstallDir()
        {
            try
            {
                var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (string.IsNullOrEmpty(programData))
                    return null;

                var manifestsDir = Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
                if (!Directory.Exists(manifestsDir))
                    return null;

                foreach (var file in Directory.EnumerateFiles(manifestsDir, "*.item"))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(file));
                        if (doc.RootElement.TryGetProperty("AppName", out var appName) &&
                            string.Equals(appName.GetString(), "Sugar", StringComparison.OrdinalIgnoreCase) &&
                            doc.RootElement.TryGetProperty("InstallLocation", out var installLoc))
                        {
                            var path = installLoc.GetString();
                            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                                return path;
                        }
                    }
                    catch
                    {
                        // ignore malformed manifest
                    }
                }
            }
            catch
            {
                // ignore
            }
            return null;
        }

        private static IEnumerable<string> GetDocumentsFolders()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var myDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrEmpty(myDocs) && seen.Add(myDocs))
                yield return myDocs;

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
            {
                var docs = Path.Combine(userProfile, "Documents");
                if (seen.Add(docs))
                    yield return docs;

                var oneDriveDocs = Path.Combine(userProfile, "OneDrive", "Documents");
                if (seen.Add(oneDriveDocs))
                    yield return oneDriveDocs;
            }
        }

        private static IEnumerable<string> GetSteamLoginUsersPaths()
        {
            var candidates = new List<string>();
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(programFilesX86))
                candidates.Add(Path.Combine(programFilesX86, "Steam", "config", "loginusers.vdf"));

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(programFiles))
                candidates.Add(Path.Combine(programFiles, "Steam", "config", "loginusers.vdf"));

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                candidates.Add(Path.Combine(home, ".steam", "steam", "config", "loginusers.vdf"));
                candidates.Add(Path.Combine(home, ".local", "share", "Steam", "config", "loginusers.vdf"));
            }

            return candidates;
        }
    }
}
