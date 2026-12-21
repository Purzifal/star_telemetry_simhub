// Colours and small helpers for every window, shared by StarTelemetry.exe and StarTelemetryUpdater.exe.
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace StarTelemetrySimHub
{
    /// <summary>Dark colours, close to SimHub's own look, and the few building blocks the windows share.</summary>
    internal static class Theme
    {
        public static readonly Brush Back = Solid(0x1E, 0x1F, 0x22), Field = Solid(0x2B, 0x2D, 0x31), Text = Solid(0xE6, 0xE8, 0xEB),
            Dim = Solid(0x9A, 0xA0, 0xA6), Link = Solid(0x6C, 0xB4, 0xFF), Notice = Solid(0xD9, 0xA4, 0x41);

        // A brush that can never change. WPF can then share it freely without tracking changes.
        private static Brush Solid(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        /// <summary>Gives a window the common look: fixed width, as tall as its content.</summary>
        public static void Apply(Window w, double width)
        {
            w.Title = "Star Telemetry for SimHub";
            w.Width = width;
            w.SizeToContent = SizeToContent.Height;
            w.ResizeMode = ResizeMode.CanMinimize;
            w.Background = Back;
            w.Foreground = Text;
            w.FontFamily = new FontFamily("Segoe UI");
            w.FontSize = 13;
        }

        /// <summary>A paragraph that wraps.</summary>
        public static TextBlock Paragraph(string text, double top = 0, Brush colour = null) =>
            new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0), Foreground = colour ?? Text };

        /// <summary>A link that opens in the user's browser.</summary>
        public static TextBlock WebLink(string text, string url, double top = 0)
        {
            var link = new Hyperlink(new Run(text)) { Foreground = Link, ToolTip = url };
            link.Click += (s, e) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return new TextBlock(link) { Margin = new Thickness(0, top, 0, 0) };
        }

        /// <summary>A button wide enough for its text, with a gap to its left.</summary>
        public static Button Push(string text, Action click)
        {
            var b = new Button { Content = text, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0) };
            b.Click += (s, e) => click();
            return b;
        }
    }
}
