// Replaces the installed files with the new version's, or leaves everything as it was.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using StarTelemetrySimHub;

namespace StarTelemetryUpdater
{
    /// <summary>Installs a downloaded release over an existing copy. The download is checked again here, just before use.</summary>
    public sealed class Installer
    {
        private readonly string _download, _target, _publicKey;
        private readonly Version _version;

        /// <summary>Programs that use the files, and what the player knows them as.</summary>
        public Dictionary<string, string> Users = new Dictionary<string, string> { ["SimHubWPF"] = "SimHub", ["StarTelemetry"] = "Star Telemetry" };

        /// <param name="download">The folder with the zip, SHA256SUMS and SHA256SUMS.sig.</param>
        /// <param name="target">The folder Star Telemetry is installed in.</param>
        /// <param name="publicKey">For tests. Normally the key built into this program.</param>
        public Installer(string download, string target, Version version, string publicKey = null)
        {
            _download = download;
            _target = target;
            _version = version;
            _publicKey = publicKey;
        }

        /// <summary>The programs that must close first and are still open.</summary>
        public List<string> StillOpen()
        {
            var open = new List<string>();
            foreach (var user in Users)
            {
                var found = Process.GetProcessesByName(user.Key);
                if (found.Length > 0) open.Add(user.Value);
                foreach (var p in found) p.Dispose(); // Process objects hold handles.
            }
            return open;
        }

        /// <summary>Installs the new version. If anything fails, the old files are put back and the error is passed on.</summary>
        /// <remarks>
        /// The new files are first written next to the old ones, so running out of disk space or permission shows before
        /// anything is touched. Then each old file is renamed and the new one takes its name. Renaming cannot half-finish.
        /// </remarks>
        public void Install()
        {
            if (!File.Exists(Path.Combine(_target, "StarTelemetry.exe"))) throw new InvalidDataException("Star Telemetry was not found in " + _target + ".");
            var names = new List<string>();
            var swapped = new List<string>();
            string At(string name) => Path.Combine(_target, name);
            try
            {
                using (var zip = UpdateFiles.OpenChecked(_download, _version, _publicKey))
                    foreach (var entry in UpdateFiles.Files(zip))
                    {
                        names.Add(entry.Name);
                        using (var from = entry.Open())
                        using (var to = File.Create(At(entry.Name) + ".new")) from.CopyTo(to);
                    }
                foreach (var name in names)
                {
                    File.Delete(At(name) + ".old"); // Left by an earlier update.
                    if (File.Exists(At(name))) File.Move(At(name), At(name) + ".old");
                    swapped.Add(name);
                    File.Move(At(name) + ".new", At(name));
                }
            }
            catch (Exception problem)
            {
                try
                {
                    foreach (var name in Enumerable.Reverse(swapped))
                    {
                        File.Delete(At(name));
                        if (File.Exists(At(name) + ".old")) File.Move(At(name) + ".old", At(name));
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    throw new RollbackFailedException(problem.Message + " " + e.Message);
                }
                finally { Remove(names, ".new"); }
                throw;
            }
            Remove(names, ".old");
        }

        // Tidies up. A file that cannot be removed does no harm.
        private void Remove(List<string> names, string ending)
        {
            foreach (var name in names)
                try { File.Delete(Path.Combine(_target, name + ending)); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
    }

    /// <summary>The update failed and the old files could not all be put back.</summary>
    public sealed class RollbackFailedException : Exception
    {
        public RollbackFailedException(string message) : base(message) { }
    }
}
