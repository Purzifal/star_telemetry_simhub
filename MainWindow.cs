// The window shown when the user opens StarTelemetry.exe: status, passphrase box and instructions.
using System;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using static StarTelemetrySimHub.Theme;

namespace StarTelemetrySimHub
{
    /// <summary>The passphrase and the bridge's status. Built in code to keep the program to one file per part.</summary>
    public sealed class MainWindow : Window
    {
        private readonly Bridge _bridge; // null when another copy is already sending: this window only edits settings.
        private readonly FileSystemWatcher _watcher; // Tells the bridge when settings.txt changes. null with no bridge.
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) }; // Refreshes the status twice a second.
        // The passphrase box exists twice: hidden (dots) and shown (plain text). Only one is visible at a time.
        private readonly PasswordBox _hidden = new PasswordBox { MaxLength = 200 };
        private readonly TextBox _shown = new TextBox { MaxLength = 200, Visibility = Visibility.Collapsed };
        private readonly Button _show = new Button { Content = "Show", Width = 70 };
        private readonly TextBlock _note = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Dim, Margin = new Thickness(0, 6, 0, 0) }; // "Saved." and similar.
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15 };
        private readonly Ellipse _light = new Ellipse { Width = 12, Height = 12, Margin = new Thickness(0, 0, 10, 0), Fill = Brushes.Orange }; // Green, orange or red.
        private readonly TextBlock _details = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Dim, Margin = new Thickness(0, 6, 0, 0) };

        private readonly CheckBox _automatic = new CheckBox { Content = new TextBlock { Text = UpdateWindow.Automatic, FontWeight = FontWeights.SemiBold }, Foreground = Text };
        private readonly TextBlock _updateNote = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        private readonly Button _checkNow;
        private readonly string _simHubFolder;

        /// <param name="bridge">The bridge to run and show, or null if another copy is already sending.</param>
        /// <param name="simHubFolder">Passed on to the updater, so it can offer to open SimHub again.</param>
        public MainWindow(Bridge bridge, string simHubFolder)
        {
            _bridge = bridge;
            _simHubFolder = simHubFolder;
            Apply(this, 620);

            // The passphrase row: [box][Show][Save].
            foreach (var box in new Control[] { _hidden, _shown })
            {
                box.Background = Field; box.Foreground = Text; box.BorderBrush = Dim; box.Padding = new Thickness(6, 4, 6, 4);
            }
            _hidden.CaretBrush = Text; _shown.CaretBrush = Text;
            _hidden.Password = BridgeSettings.Load().GetPassphrase(); // The saved passphrase, if any.
            _show.Click += (s, e) => SetShown(_shown.Visibility != Visibility.Visible);
            var save = new Button { Content = "Save", Width = 70, Margin = new Thickness(8, 0, 0, 0), IsDefault = true }; // Enter presses Save.
            save.Click += (s, e) => Save();

            var boxes = new Grid(); // Both boxes in the same place; only one is visible.
            boxes.Children.Add(_hidden);
            boxes.Children.Add(_shown);
            var row = new DockPanel(); // The buttons dock right; the box fills the rest.
            DockPanel.SetDock(save, Dock.Right);
            DockPanel.SetDock(_show, Dock.Right);
            row.Children.Add(save);
            _show.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(_show);
            row.Children.Add(boxes);

            var statusRow = new StackPanel { Orientation = Orientation.Horizontal };
            statusRow.Children.Add(_light);
            statusRow.Children.Add(_status);

            // How to find the passphrase in the game, one line each.
            var steps = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Dim, LineHeight = 21, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var line in new[]
            {
                "1. In Star Citizen, open Options > Comms, FOIP, VR & Head Tracking.",
                "2. Set Game Telemetry to Yes. For FPS, ping and server readings, also turn on Game Telemetry Debug Info.",
                "3. Copy the Game Telemetry Passphrase, paste it above and press Save.",
                "If you press Regenerate in the game, paste the new passphrase here again.",
                "Treat it like a password. It is saved encrypted, for your Windows account only."
            }) { steps.Inlines.Add(new Run(line)); steps.Inlines.Add(new LineBreak()); }

            var simhub = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Dim, Margin = new Thickness(0, 6, 0, 0),
                Text = "Opening this program once adds Star Citizen to SimHub, unless SimHub already has it. After that, SimHub starts the bridge by itself when it needs it, so this window can be closed." };

            // The licence asks community tools to say they are independent.
            var unofficial = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Dim, Margin = new Thickness(0, 12, 0, 0),
                Text = "Star Telemetry is an independent community tool. It is not made, endorsed or supported by Roberts Space Industries, Cloud Imperium Games or SimHub. It only reads telemetry on this PC and never sends anything to the game." };

            // Updates. Everything the check does is said right here, before it is turned on.
            _automatic.IsChecked = UpdateSettings.Load().Automatic;
            _automatic.Click += (s, e) => UpdateSettings.Change(u => u.Automatic = _automatic.IsChecked == true);
            _checkNow = Push("Check for updates now", CheckNow);
            _checkNow.Margin = new Thickness(0);
            var updateRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            updateRow.Children.Add(_checkNow);
            updateRow.Children.Add(_updateNote);
            _updateNote.Text = $"You have version {Updates.Current}.";

            // Top to bottom: status, details, passphrase, note, instructions, updates, SimHub note.
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(statusRow);
            panel.Children.Add(_details);
            panel.Children.Add(new TextBlock { Text = "Game Telemetry Passphrase", Margin = new Thickness(0, 18, 0, 6) });
            panel.Children.Add(row);
            panel.Children.Add(_note);
            panel.Children.Add(steps);
            _automatic.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(_automatic);
            panel.Children.Add(Paragraph("When SimHub starts Star Telemetry, it asks GitHub for the latest version, at most once a day. GitHub can see your IP address, as any website can. Nothing about you, your passphrase or your game is sent. Nothing is downloaded unless you press Update.", 6));
            panel.Children.Add(updateRow);
            simhub.Margin = new Thickness(0, 18, 0, 0);
            panel.Children.Add(simhub);
            panel.Children.Add(unofficial);
            Content = panel;

            // This copy sends: start the bridge, log to the file and pick up settings saved from elsewhere.
            if (_bridge != null)
            {
                _bridge.Log += Program.WriteLog;
                _watcher = Program.WatchSettings(_bridge);
                _bridge.Start();
            }
            _timer.Tick += (s, e) => ShowStatus();
            _timer.Start();
            ShowStatus();
            // Closing the window stops everything this window started.
            Closed += (s, e) =>
            {
                _timer.Stop();
                _watcher?.Dispose();
                if (_bridge != null) { _bridge.Log -= Program.WriteLog; _bridge.Dispose(); }
            };
        }

        // Switches between dots and plain text, carrying the text across. The plain-text box is emptied when hidden,
        // so the passphrase is not left lying around in a hidden control.
        private void SetShown(bool show)
        {
            if (show) _shown.Text = _hidden.Password;
            else { _hidden.Password = _shown.Text; _shown.Text = ""; }
            _shown.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            _hidden.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            _show.Content = show ? "Hide" : "Show";
        }

        // Checks and saves the typed passphrase. An empty box removes the saved one.
        private void Save()
        {
            var text = (_shown.Visibility == Visibility.Visible ? _shown.Text : _hidden.Password).Trim();
            if (text.Length > 0 && !TelemetryClient.IsUsablePassphrase(text))
            {
                _note.Text = "Not saved: a passphrase has only plain letters, numbers and symbols, up to 128 characters.";
                return;
            }
            var settings = BridgeSettings.Load();
            settings.SetPassphrase(text);
            settings.Save(); // The copy that is sending notices the change.
            SetShown(false);
            _note.Text = text.Length == 0 ? "Passphrase removed." : "Saved.";
        }

        // The button: asks GitHub now, whatever the tick box says, and shows a skipped version as well.
        private async void CheckNow()
        {
            _checkNow.IsEnabled = false;
            _updateNote.Text = "Asking GitHub...";
            try
            {
                var updates = new Updates();
                var release = await updates.FindNewer();
                if (release == null) _updateNote.Text = $"You have the latest version, {Updates.Current}.";
                else
                {
                    _updateNote.Text = $"You have version {Updates.Current}. Version {release.Version} is out" + (release.Version.ToString() == UpdateSettings.Load().Skipped ? " (you skipped it)." : ".");
                    var window = new UpdateWindow(release, updates, AppDomain.CurrentDomain.BaseDirectory, _simHubFolder) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
                    window.ShowDialog();
                    _automatic.IsChecked = UpdateSettings.Load().Automatic; // It has the same tick box.
                    if (window.Started) Close(); // The updater replaces this program's files, so it has to close.
                }
            }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is Newtonsoft.Json.JsonException) { _updateNote.Text = "GitHub could not be reached. Try again later."; }
            _checkNow.IsEnabled = true;
        }

        // Copies the bridge's status into the window. Runs on the window's thread, from the timer.
        private void ShowStatus()
        {
            if (_bridge == null)
            {
                _status.Text = "Already running in the background.";
                _details.Text = "Changes saved here are picked up straight away.";
                _light.Fill = Brushes.LimeGreen;
                return;
            }
            // Green when sending, red when it cannot go on without the user, orange while waiting.
            var sending = _bridge.Status == "Sending to SimHub.";
            _status.Text = _bridge.Status;
            _light.Fill = sending ? Brushes.LimeGreen : _bridge.Client?.State == LinkState.WrongPassphrase || _bridge.Status.StartsWith("Problem") ? Brushes.Red : Brushes.Orange;
            _details.Text = _bridge.GameVersion.Length == 0 ? "" :
                $"Game {_bridge.GameVersion}: {_bridge.ReadingCount} readings. Packets sent: {_bridge.Packets:N0}." +
                (_bridge.Client?.UnknownFields.Length > 0 ? " The game sent readings its own layout does not list: " + _bridge.Client.UnknownFields : "");
        }
    }
}
