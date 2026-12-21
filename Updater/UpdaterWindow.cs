// The updater's window: says what it is waiting for, what it is doing and how it went.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using static StarTelemetrySimHub.Theme;

namespace StarTelemetryUpdater
{
    /// <summary>Waits for SimHub to close, installs, and reports. Never closes another program itself.</summary>
    public sealed class UpdaterWindow : Window
    {
        private readonly TextBlock _title = Paragraph(""), _text = Paragraph("", 8);
        private readonly StackPanel _buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        private readonly StackPanel _panel = new StackPanel { Margin = new Thickness(18) };
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        private readonly CheckBox _reopen = new CheckBox { Content = "Open SimHub again when finished", Foreground = Text, IsChecked = true, Margin = new Thickness(0, 14, 0, 0), Visibility = Visibility.Collapsed };
        private bool _installing; // The window stays open while files are being replaced.

        /// <param name="installer">What to install, or null when the updater was opened by hand.</param>
        /// <param name="simHub">SimHub's program, to offer opening it afterwards. May not exist.</param>
        public UpdaterWindow(Installer installer, Version version, string target, string simHub)
        {
            Apply(this, 500);
            Title = "Star Telemetry updater";
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            _title.FontSize = 19;
            _title.FontWeight = FontWeights.SemiBold;
            foreach (var part in new UIElement[] { _title, _text, _reopen, _buttons }) _panel.Children.Add(part);
            Content = _panel;

            if (installer == null)
            {
                Show("This is Star Telemetry's updater", "Star Telemetry starts it when you press Update there. It replaces Star Telemetry's own files with the new version, and does nothing when opened by itself.\n\nNothing was changed.", Push("Close", Close));
                return;
            }

            void Check()
            {
                var open = installer.StillOpen();
                if (open.Count > 0)
                {
                    // Only offered if SimHub was open: it is put back the way the player had it.
                    if (open.Contains("SimHub") && File.Exists(simHub)) _reopen.Visibility = Visibility.Visible;
                    var names = string.Join(" and ", open);
                    Show($"Close {names} to finish updating", $"Star Telemetry {version} is downloaded and checked. It will be installed as soon as {names} {(open.Count > 1 ? "have" : "has")} closed."
                        + (open.Contains("SimHub") ? "\n\nSimHub can stay open next to the clock when its window is closed. Right-click its icon there and choose to exit." : "")
                        + "\n\nNothing has been changed yet.", Push("Cancel", Close));
                    return;
                }
                _timer.Stop();
                Install();
            }

            async void Install()
            {
                _installing = true;
                var reopen = _reopen.Visibility == Visibility.Visible && _reopen.IsChecked == true;
                _reopen.Visibility = Visibility.Collapsed;
                // Through Explorer, so SimHub starts as the normal user even if this updater has administrator permission.
                void OpenSimHub() { using (Process.Start("explorer.exe", "\"" + simHub + "\"")) { } }
                Show("Installing Star Telemetry " + version, "Replacing the files in " + target + "...");
                var close = Push("Close", Close);
                try
                {
                    await Task.Run(installer.Install);
                    var done = "The new version is installed in " + target + ".";
                    if (reopen) Show($"Star Telemetry is now {version}", done + " SimHub is opening again.", close);
                    else if (File.Exists(simHub)) Show($"Star Telemetry is now {version}", done, Push("Open SimHub", () => { OpenSimHub(); Close(); }), close);
                    else Show($"Star Telemetry is now {version}", done, close);
                }
                catch (RollbackFailedException e)
                {
                    reopen = false; // Star Telemetry may not work until it is installed again.
                    Show("The update did not finish", e.Message + "\n\nThe old version could not be put back completely. Download Star Telemetry again from its release page and unzip it over " + target + ". Your passphrase and settings are kept.", close);
                }
                catch (Exception e) // Whatever it was, the old files are back: say so instead of crashing.
                {
                    Show("The update did not work", e.Message + "\n\nYour old version was kept and still works.", close);
                }
                _installing = false;
                if (reopen) OpenSimHub(); // Also after a failed update: the old version still works.
            }

            _timer.Tick += (s, e) => Check();
            Loaded += (s, e) => { _timer.Start(); Check(); }; // Check stops the timer once nothing is open.
            Closing += (s, e) => e.Cancel = _installing;
            Closed += (s, e) => _timer.Stop();
        }

        // Changes what the window says. Does nothing if it already says it, so buttons are not replaced under the mouse.
        private void Show(string title, string text, params Button[] buttons)
        {
            if (_title.Text == title && _text.Text == text) return;
            _title.Text = title;
            _text.Text = text;
            _title.TextWrapping = TextWrapping.Wrap;
            _buttons.Children.Clear();
            foreach (var b in buttons) _buttons.Children.Add(b);
        }
    }
}
