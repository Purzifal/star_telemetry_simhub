// The saved settings: the passphrase, encrypted, and the telemetry port.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// Saved settings, kept in settings.txt as simple "key=value" lines.
    /// The passphrase is encrypted with Windows DPAPI for this Windows user, so the file is useless on another PC or account.
    /// </summary>
    public sealed class BridgeSettings
    {
        /// <summary>Where the bridge keeps its files: settings, log, cached layout and any definition it made.</summary>
        // STAR_TELEMETRY_DATA moves this folder, for tests. It is read every time (not cached) so a test can set it first.
        public static string Folder => Environment.GetEnvironmentVariable("STAR_TELEMETRY_DATA")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarTelemetry");

        /// <summary>The settings file itself.</summary>
        public static string FilePath => Path.Combine(Folder, "settings.txt");

        /// <summary>The telemetry passphrase the player pasted, encrypted and Base64 encoded. Empty when none was saved.</summary>
        public string PassphraseEncrypted = "";

        /// <summary>The game's telemetry port. 2942 is the game's default.</summary>
        public int TelemetryPort = 2942;

        /// <summary>Reads the settings file. A missing or unreadable file gives the defaults.</summary>
        public static BridgeSettings Load()
        {
            var s = new BridgeSettings();
            try
            {
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    var eq = line.IndexOf('=');
                    if (eq < 0) continue; // Not a "key=value" line: ignore it.
                    var (key, value) = (line.Substring(0, eq).Trim(), line.Substring(eq + 1).Trim());
                    if (key == "passphrase") s.PassphraseEncrypted = value;
                    else if (key == "telemetry_port" && int.TryParse(value, out var t)) s.TelemetryPort = t;
                }
            }
            catch (IOException) { }                 // No file yet, or it is being written: use the defaults.
            catch (UnauthorizedAccessException) { } // Not allowed to read it: use the defaults.
            return s;
        }

        /// <summary>Writes the settings file. A running bridge notices the change through its file watcher.</summary>
        public void Save()
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, $"passphrase={PassphraseEncrypted}\ntelemetry_port={TelemetryPort}\n");
        }

        /// <summary>The passphrase as plain text, or "" if there is none or it cannot be decrypted.</summary>
        public string GetPassphrase()
        {
            if (string.IsNullOrEmpty(PassphraseEncrypted)) return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(PassphraseEncrypted), null, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is CryptographicException || e is FormatException) { return ""; } // From another PC or user, or damaged.
        }

        /// <summary>Encrypts and stores the passphrase. An empty value removes it.</summary>
        public void SetPassphrase(string value) => PassphraseEncrypted = string.IsNullOrEmpty(value) ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }
}
