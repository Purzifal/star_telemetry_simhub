// What makes a downloaded release trustworthy. Shared by StarTelemetry.exe and StarTelemetryUpdater.exe.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// A release is three files: StarTelemetry-(version).zip, SHA256SUMS with the zip's checksum, and SHA256SUMS.sig,
    /// the developer's signature of SHA256SUMS.
    /// </summary>
    /// <remarks>
    /// The checksum shows the zip is not damaged. The signature shows it came from the developer: it can only be made
    /// with the private key, which is not on GitHub, so taking over the GitHub account is not enough to push an update.
    /// The version is part of the signed zip name, so an old release cannot be passed off as a new one.
    /// </remarks>
    internal static class UpdateFiles
    {
        public const string Sums = "SHA256SUMS", Signature = "SHA256SUMS.sig", Updater = "StarTelemetryUpdater.exe";
        private const string Folder = "StarTelemetry/"; // The one folder inside the zip.

        public static string ZipName(Version v) => $"StarTelemetry-{v}.zip";

        /// <summary>Opens the zip in a folder, after checking it. Nobody can change it until the archive is disposed.</summary>
        /// <param name="publicKey">For tests. Normally the key built into this program.</param>
        /// <exception cref="InvalidDataException">The files are damaged or not from the developer.</exception>
        public static ZipArchive OpenChecked(string folder, Version version, string publicKey = null)
        {
            var zip = new FileStream(Path.Combine(folder, ZipName(version)), FileMode.Open, FileAccess.Read, FileShare.Read); // Shared for reading only: no swapping after the check.
            try
            {
                var sums = File.ReadAllBytes(Path.Combine(folder, Sums));
                if (!Signed(sums, File.ReadAllText(Path.Combine(folder, Signature)), publicKey ?? BuiltInKey()))
                    throw new InvalidDataException("The download is not signed by Star Telemetry's developer.");
                // "checksum  file name", one line for each file.
                var expected = Encoding.UTF8.GetString(sums).Split('\n').Select(l => l.Trim().Split(new[] { ' ', '*' }, 2, StringSplitOptions.RemoveEmptyEntries))
                    .Where(p => p.Length == 2 && p[1].Trim(' ', '*') == ZipName(version)).Select(p => p[0]).FirstOrDefault();
                string actual;
                using (var sha = SHA256.Create()) actual = BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", "");
                if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The download is damaged.");
                zip.Position = 0;
                return new ZipArchive(zip, ZipArchiveMode.Read); // Closes the file when disposed.
            }
            catch { zip.Dispose(); throw; }
        }

        /// <summary>The program's files in the zip: plain names straight inside the StarTelemetry folder, nothing else.</summary>
        public static List<ZipArchiveEntry> Files(ZipArchive zip)
        {
            var files = zip.Entries.Where(e => e.Name.Length > 0).ToList(); // Folders have no name.
            if (files.Any(e => e.FullName != Folder + e.Name || e.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) || files.All(e => e.Name != "StarTelemetry.exe"))
                throw new InvalidDataException("The download does not look like Star Telemetry.");
            return files;
        }

        private static bool Signed(byte[] data, string signature, string publicKey)
        {
            using (var rsa = new RSACng())
                try
                {
                    rsa.FromXmlString(publicKey);
                    return rsa.VerifyData(data, Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }
                catch (Exception e) when (e is FormatException || e is CryptographicException) { return false; } // Not a signature at all.
        }

        // update-key.xml: the public half of the release key. It can check signatures, not make them.
        private static string BuiltInKey()
        {
            using (var s = typeof(UpdateFiles).Assembly.GetManifestResourceStream("update-key.xml"))
            using (var r = new StreamReader(s)) return r.ReadToEnd();
        }
    }
}
