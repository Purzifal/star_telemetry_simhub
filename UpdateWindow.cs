// The "update available" message.
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using static StarTelemetrySimHub.Theme;

namespace StarTelemetrySimHub
{
    /// <summary>
    /// Says that there is a new version, what is in it and exactly what will happen, and lets the player choose.
    /// Nothing is downloaded until they press Update.
    /// </summary>
    public sealed class UpdateWindow : Window
    {
        /// <summary>The tick box's text, the same wherever it is shown.</summary>
        public const string Automatic = "Check for updates automatically";

        private readonly Release _release;
        private readonly Updates _updates;
        private readonly string _installFolder, _simHubFolder;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource(); // Cancelled when the window closes.
        private readonly TextBlock _note = Paragraph("", 14); // Progress and problems.
        private readonly Button _update, _later, _skip;

        /// <summary>True once the updater has been started: this program must now close.</summary>
        public bool Started { get; private set; }

        public UpdateWindow(Release release, Updates updates, string installFolder, string simHubFolder)
        {
            _release = release; _updates = updates; _installFolder = installFolder.TrimEnd('\\'); _simHubFolder = simHubFolder;
            Apply(this, 560);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var title = Paragraph("Star Telemetry update available");
            title.FontSize = 19;
            title.FontWeight = FontWeights.SemiBold;

            var notes = new ScrollViewer { MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12, 9, 12, 9),
                Content = Paragraph(release.Notes.Length > 0 ? release.Notes : "No notes were written for this release.") };

            var admin = new TextBlock { TextWrapping = TextWrapping.Wrap };
            admin.Inlines.Add(new Bold(new Run("Administrator permission may be required")));
            admin.Inlines.Add(new Run(", depending on where Star Telemetry is installed. If it is, Windows will ask first and may show \"Unknown publisher\", because Star Telemetry is not code-signed."));

            var automatic = new CheckBox { Content = Automatic, Foreground = Text, IsChecked = UpdateSettings.Load().Automatic, Margin = new Thickness(0, 16, 0, 0) };
            automatic.Click += (s, e) => UpdateSettings.Change(u => u.Automatic = automatic.IsChecked == true);

            _update = Push("Update", Update);
            _later = Push("Not now", Close);
            _skip = Push("Skip this version", () => { UpdateSettings.Change(u => u.Skipped = _release.Version.ToString()); Close(); });
            _skip.Margin = new Thickness(0);
            var buttons = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 18, 0, 0) };
            DockPanel.SetDock(_update, Dock.Right);
            DockPanel.SetDock(_later, Dock.Right);
            foreach (var b in new[] { _skip, _update, _later }) buttons.Children.Add(b);

            var panel = new StackPanel { Margin = new Thickness(18) };
            foreach (var part in new UIElement[]
            {
                title,
                Paragraph($"You have {Updates.Current}. Version {release.Version} is out." + (updates.IsDownloaded(release) ? " It is already downloaded and ready to install." : ""), 6, Dim),
                Paragraph("What's new", 16),
                new Border { Background = Field, Margin = new Thickness(0, 6, 0, 0), Child = notes },
                WebLink("View the release on GitHub", release.Page, 10),
                Paragraph("If you press Update, Star Telemetry will download the update from GitHub, check it, and replace its own files in:", 16),
                Paragraph(_installFolder, 4, Dim),
                Paragraph("SimHub needs to be closed to finish. Your passphrase and settings are kept.", 8),
                new Border { Background = Field, BorderBrush = Notice, BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 14, 0, 0), Child = admin },
                automatic, _note, buttons
            }) panel.Children.Add(part);
            _note.Visibility = Visibility.Collapsed;
            Content = panel;
            Closed += (s, e) => _stop.Cancel();
        }

        private void Say(string text)
        {
            _note.Text = text;
            _note.Visibility = Visibility.Visible;
        }

        private async void Update()
        {
            _update.IsEnabled = _skip.IsEnabled = false;
            _later.Content = "Cancel"; // Closing the window stops the download.
            try
            {
                Say("Downloading from GitHub...");
                await _updates.Download(_release, new Progress<double>(p => { if (!_stop.IsCancellationRequested) Say($"Downloading from GitHub... {p:P0}"); }), _stop.Token);
                if (_updates.StartUpdater(_release, _installFolder, _simHubFolder))
                {
                    Started = true;
                    Close();
                    return;
                }
                Say("Administrator permission was refused, so nothing was changed. You can try again, or install the new version by hand from the release page.");
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; } // The window was closed.
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException) { Say("GitHub could not be reached. Nothing was changed."); }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException || e is System.ComponentModel.Win32Exception)
            {
                Say(e.Message + " Nothing was changed. You can install the new version by hand from the release page.");
            }
            _update.IsEnabled = _skip.IsEnabled = true;
            _later.Content = "Not now";
        }
    }
}
