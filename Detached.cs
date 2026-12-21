// Starts a program that goes on running after SimHub has closed.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// SimHub puts the programs it starts in a Windows "job" that ends with SimHub, together with everything they start
    /// in turn. An updater that waits for SimHub to close would be ended by that very thing. So Windows' own desktop
    /// (Explorer) is asked to start the program, the same as if the player had opened it.
    /// </summary>
    public static class Detached
    {
        /// <summary>Starts a program outside SimHub's job. Without Explorer it is started normally.</summary>
        public static void Start(string exe, string arguments)
        {
            try
            {
                const int desktop = 8, needDispatch = 1; // SWC_DESKTOP, SWFO_NEEDDISPATCH.
                dynamic windows = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"))); // ShellWindows
                dynamic explorer = windows.FindWindowSW(0, 0, desktop, 0, needDispatch);
                explorer.Document.Application.ShellExecute(exe, arguments, "", "open", 1); // 1: a normal window.
            }
            catch (Exception e) when (e is COMException || e is InvalidCastException || e is NullReferenceException || e is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                using (Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true })) { }
            }
        }
    }
}
