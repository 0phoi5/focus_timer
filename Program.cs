using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Media;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FocusTimer
{
    [DataContract]
    public sealed class AppSettings
    {
        [DataMember] public int Minutes { get; set; }
        [DataMember] public List<string> Applications { get; set; }
        [DataMember] public List<string> Websites { get; set; }
        [DataMember] public string SoundFile { get; set; }

        public AppSettings()
        {
            Minutes = 60;
            Applications = new List<string>();
            Websites = new List<string>();
            SoundFile = "";
        }
    }

    public static class SettingsStore
    {
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FocusTimer");
        public static readonly string FilePath = Path.Combine(Folder, "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new AppSettings();
                using (var stream = File.OpenRead(FilePath))
                {
                    var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                    var settings = (AppSettings)serializer.ReadObject(stream);
                    if (settings.Applications == null) settings.Applications = new List<string>();
                    if (settings.Websites == null) settings.Websites = new List<string>();
                    if (settings.Minutes < 1) settings.Minutes = 60;
                    return settings;
                }
            }
            catch { return new AppSettings(); }
        }

        public static void Save(AppSettings settings)
        {
            Directory.CreateDirectory(Folder);
            using (var stream = File.Create(FilePath))
            {
                var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                serializer.WriteObject(stream, settings);
            }
        }
    }

    public static class BlockManager
    {
        private const string Marker = "# FocusTimer-managed";
        private static readonly string HostsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");

        public static void ApplyWebsites(IEnumerable<string> websites)
        {
            RemoveWebsites(false);
            var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in websites)
            {
                var domain = NormalizeDomain(value);
                if (String.IsNullOrWhiteSpace(domain)) continue;
                domains.Add(domain);
                if (!domain.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                    domains.Add("www." + domain);
            }
            if (domains.Count == 0) return;

            var lines = File.Exists(HostsPath) ? File.ReadAllLines(HostsPath).ToList() : new List<string>();
            lines.Add("");
            lines.AddRange(domains.OrderBy(x => x).Select(x => "0.0.0.0 " + x + " " + Marker));
            File.WriteAllLines(HostsPath, lines, Encoding.ASCII);
            FlushDns();
        }

        public static void RemoveWebsites(bool flush)
        {
            if (!File.Exists(HostsPath)) return;
            var lines = File.ReadAllLines(HostsPath);
            if (!lines.Any(x => x.Contains(Marker))) return;
            File.WriteAllLines(HostsPath, lines.Where(x => !x.Contains(Marker)).ToArray(), Encoding.ASCII);
            if (flush) FlushDns();
        }

        public static void CloseBlockedApplications(IEnumerable<string> applications)
        {
            var blocked = new HashSet<string>(
                applications.Select(NormalizeProcessName).Where(x => x.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            if (blocked.Count == 0) return;

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.Id == Process.GetCurrentProcess().Id) continue;
                    if (blocked.Contains(process.ProcessName))
                    {
                        process.Kill();
                        continue;
                    }
                    string fileName = "";
                    try { fileName = Path.GetFileNameWithoutExtension(process.MainModule.FileName); }
                    catch { }
                    if (blocked.Contains(fileName)) process.Kill();
                }
                catch { }
                finally { process.Dispose(); }
            }
        }

        private static string NormalizeProcessName(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return "";
            var trimmed = value.Trim().Trim('"');
            try { return Path.GetFileNameWithoutExtension(trimmed); }
            catch { return trimmed.Replace(".exe", ""); }
        }

        private static string NormalizeDomain(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return "";
            var text = value.Trim().ToLowerInvariant();
            Uri uri;
            if (Uri.TryCreate(text.Contains("://") ? text : "https://" + text, UriKind.Absolute, out uri))
                text = uri.Host;
            else
                text = text.Split('/')[0];
            if (text.StartsWith("www.")) text = text.Substring(4);
            return text.Trim().Trim('.');
        }

        private static void FlushDns()
        {
            try
            {
                Process.Start(new ProcessStartInfo("ipconfig", "/flushdns")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch { }
        }
    }

    public sealed class MainWindow : Window
    {
        private readonly DispatcherTimer clock = new DispatcherTimer();
        private readonly DispatcherTimer blocker = new DispatcherTimer();
        private AppSettings settings;
        private TextBlock timeText;
        private TextBlock stateText;
        private TextBlock summaryText;
        private Button playButton;
        private Button pauseButton;
        private DateTime finishAt;
        private TimeSpan remaining;
        private bool running;
        private bool paused;
        private MediaPlayer mediaPlayer;

        private static readonly SolidColorBrush BackgroundBrush = Brush("#10141C");
        private static readonly SolidColorBrush PanelBrush = Brush("#181E29");
        private static readonly SolidColorBrush TextBrush = Brush("#F5F7FB");
        private static readonly SolidColorBrush MutedBrush = Brush("#8993A4");
        private static readonly SolidColorBrush AccentBrush = Brush("#79E0B3");

        public MainWindow()
        {
            settings = SettingsStore.Load();
            remaining = TimeSpan.FromMinutes(settings.Minutes);

            Title = "Focus Timer";
            Width = 390;
            Height = 260;
            MinWidth = 390;
            MinHeight = 260;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            Background = BackgroundBrush;
            AllowsTransparency = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;

            BuildUi();
            UpdateDisplay();
            UpdateSummary();

            clock.Interval = TimeSpan.FromMilliseconds(200);
            clock.Tick += ClockTick;
            blocker.Interval = TimeSpan.FromMilliseconds(600);
            blocker.Tick += delegate { if (running) BlockManager.CloseBlockedApplications(settings.Applications); };

            Loaded += delegate
            {
                try { BlockManager.RemoveWebsites(true); } catch { }
                var handle = new WindowInteropHelper(this).Handle;
                var source = HwndSource.FromHwnd(handle);
                if (source != null) source.AddHook(WindowHook);
            };
            Closing += delegate { ReleaseBlocks(); };
        }

        private void BuildUi()
        {
            var root = new Border
            {
                Background = BackgroundBrush,
                BorderBrush = Brush("#2A3342"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(22, 14, 22, 18)
            };
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });
            root.Child = grid;

            var titleBar = new Grid { Background = Brushes.Transparent };
            titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleBar.MouseLeftButtonDown += delegate { if (Mouse.LeftButton == MouseButtonState.Pressed) DragMove(); };
            var appTitle = new TextBlock
            {
                Text = "FOCUS",
                Foreground = AccentBrush,
                FontFamily = new FontFamily("Segoe UI Semibold"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleBar.Children.Add(appTitle);
            var settingsButton = IconButton("⚙", "Settings");
            settingsButton.Click += OpenSettings;
            Grid.SetColumn(settingsButton, 1);
            titleBar.Children.Add(settingsButton);
            var closeButton = IconButton("×", "Close");
            closeButton.Margin = new Thickness(4, 0, 0, 0);
            closeButton.Click += delegate { Close(); };
            Grid.SetColumn(closeButton, 2);
            titleBar.Children.Add(closeButton);
            Grid.SetRow(titleBar, 0);
            grid.Children.Add(titleBar);

            var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stateText = new TextBlock
            {
                Text = "READY",
                Foreground = MutedBrush,
                FontSize = 11,
                FontFamily = new FontFamily("Segoe UI Semibold"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            };
            timeText = new TextBlock
            {
                Foreground = TextBrush,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 54,
                FontWeight = FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Cursor = Cursors.Hand,
                ToolTip = "Open settings to change the duration"
            };
            timeText.MouseLeftButtonDown += delegate { if (!running && !paused) OpenSettings(null, null); };
            summaryText = new TextBlock
            {
                Foreground = MutedBrush,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 3)
            };
            center.Children.Add(stateText);
            center.Children.Add(timeText);
            center.Children.Add(summaryText);
            Grid.SetRow(center, 1);
            grid.Children.Add(center);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            playButton = ActionButton("▶", AccentBrush, Brush("#12281F"));
            playButton.ToolTip = "Play";
            playButton.Click += Play;
            pauseButton = ActionButton("Ⅱ", TextBrush, PanelBrush);
            pauseButton.ToolTip = "Pause";
            pauseButton.Click += Pause;
            pauseButton.IsEnabled = false;
            var stopButton = ActionButton("■", TextBrush, PanelBrush);
            stopButton.ToolTip = "Stop and reset";
            stopButton.Click += Stop;
            actions.Children.Add(playButton);
            actions.Children.Add(pauseButton);
            actions.Children.Add(stopButton);
            Grid.SetRow(actions, 2);
            grid.Children.Add(actions);

            Content = root;
        }

        private void Play(object sender, RoutedEventArgs e)
        {
            if (running) return;
            if (!paused && remaining.TotalSeconds < 1)
                remaining = TimeSpan.FromMinutes(settings.Minutes);

            finishAt = DateTime.Now.Add(remaining);
            running = true;
            paused = false;
            stateText.Text = "FOCUSING";
            stateText.Foreground = AccentBrush;
            playButton.IsEnabled = false;
            pauseButton.IsEnabled = true;

            try
            {
                BlockManager.ApplyWebsites(settings.Websites);
                BlockManager.CloseBlockedApplications(settings.Applications);
                summaryText.Text = BlockSummary() + " • blocking active";
            }
            catch (Exception ex)
            {
                summaryText.Text = "Website blocking error: " + ex.Message;
            }
            clock.Start();
            blocker.Start();
        }

        private void Pause(object sender, RoutedEventArgs e)
        {
            if (!running) return;
            remaining = finishAt - DateTime.Now;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            running = false;
            paused = true;
            clock.Stop();
            blocker.Stop();
            ReleaseBlocks();
            stateText.Text = "PAUSED";
            stateText.Foreground = Brush("#F7C96B");
            playButton.IsEnabled = true;
            pauseButton.IsEnabled = false;
            UpdateDisplay();
            UpdateSummary();
        }

        private void Stop(object sender, RoutedEventArgs e)
        {
            running = false;
            paused = false;
            clock.Stop();
            blocker.Stop();
            ReleaseBlocks();
            remaining = TimeSpan.FromMinutes(settings.Minutes);
            stateText.Text = "READY";
            stateText.Foreground = MutedBrush;
            playButton.IsEnabled = true;
            pauseButton.IsEnabled = false;
            UpdateDisplay();
            UpdateSummary();
        }

        private void ClockTick(object sender, EventArgs e)
        {
            remaining = finishAt - DateTime.Now;
            if (remaining <= TimeSpan.Zero)
            {
                remaining = TimeSpan.Zero;
                running = false;
                paused = false;
                clock.Stop();
                blocker.Stop();
                ReleaseBlocks();
                stateText.Text = "COMPLETE";
                stateText.Foreground = AccentBrush;
                playButton.IsEnabled = true;
                pauseButton.IsEnabled = false;
                UpdateDisplay();
                UpdateSummary();
                PlaySound();
                Topmost = true;
                Activate();
                return;
            }
            UpdateDisplay();
        }

        private void PlaySound()
        {
            try
            {
                if (String.IsNullOrWhiteSpace(settings.SoundFile) || !File.Exists(settings.SoundFile))
                {
                    SystemSounds.Exclamation.Play();
                    return;
                }
                mediaPlayer = new MediaPlayer();
                mediaPlayer.Open(new Uri(settings.SoundFile, UriKind.Absolute));
                mediaPlayer.Volume = 1;
                mediaPlayer.Play();
            }
            catch { SystemSounds.Exclamation.Play(); }
        }

        private void OpenSettings(object sender, RoutedEventArgs e)
        {
            if (running)
            {
                MessageBox.Show(this, "Pause or stop the timer before changing settings.",
                    "Focus Timer", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dialog = new SettingsWindow(settings) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                settings = dialog.Result;
                SettingsStore.Save(settings);
                if (!paused) remaining = TimeSpan.FromMinutes(settings.Minutes);
                UpdateDisplay();
                UpdateSummary();
            }
        }

        private void ReleaseBlocks()
        {
            try { BlockManager.RemoveWebsites(true); } catch { }
            if (!running) UpdateSummary();
        }

        private void UpdateDisplay()
        {
            var totalSeconds = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
            var hours = totalSeconds / 3600;
            var minutes = (totalSeconds % 3600) / 60;
            var seconds = totalSeconds % 60;
            timeText.Text = hours > 0
                ? String.Format("{0:00}:{1:00}:{2:00}", hours, minutes, seconds)
                : String.Format("{0:00}:{1:00}", minutes, seconds);
        }

        private string BlockSummary()
        {
            return String.Format("{0} app{1} • {2} site{3}",
                settings.Applications.Count, settings.Applications.Count == 1 ? "" : "s",
                settings.Websites.Count, settings.Websites.Count == 1 ? "" : "s");
        }

        private void UpdateSummary() { summaryText.Text = BlockSummary(); }

        private static Button IconButton(string content, string tooltip)
        {
            return new Button
            {
                Content = content,
                ToolTip = tooltip,
                Width = 30,
                Height = 28,
                Padding = new Thickness(0),
                FontFamily = new FontFamily("Segoe UI Symbol"),
                FontSize = 16,
                Foreground = MutedBrush,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
        }

        private static Button ActionButton(string content, System.Windows.Media.Brush foreground, System.Windows.Media.Brush background)
        {
            return new Button
            {
                Content = content,
                Width = 58,
                Height = 42,
                Margin = new Thickness(5, 0, 5, 0),
                Foreground = foreground,
                Background = background,
                BorderBrush = Brush("#303A49"),
                BorderThickness = new Thickness(1),
                FontFamily = new FontFamily("Segoe UI Symbol"),
                FontSize = 17,
                Cursor = Cursors.Hand
            };
        }

        private static SolidColorBrush Brush(string hex)
        {
            return new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(hex));
        }

        private IntPtr WindowHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_NCHITTEST = 0x0084;
            const int HTCLIENT = 1;
            if (msg == WM_NCHITTEST && wParam.ToInt32() == HTCLIENT) return new IntPtr(HTCLIENT);
            return IntPtr.Zero;
        }
    }

    public sealed class SettingsWindow : Window
    {
        private TextBox minutes;
        private TextBox applications;
        private TextBox websites;
        private TextBox sound;
        public AppSettings Result { get; private set; }

        public SettingsWindow(AppSettings current)
        {
            Title = "Focus Timer settings";
            Width = 520;
            Height = 600;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 20, 28));
            Foreground = Brushes.White;
            FontFamily = new FontFamily("Segoe UI");

            var root = new Grid { Margin = new Thickness(26, 20, 26, 22) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var heading = new TextBlock
            {
                Text = "Settings",
                FontSize = 24,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 16)
            };
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            minutes = LabeledTextBox(root, 1, "Timer length (minutes)", current.Minutes.ToString(), 36);
            applications = LabeledTextBox(root, 2,
                "Applications to block — one executable name or full path per line",
                String.Join(Environment.NewLine, current.Applications), 92);
            applications.ToolTip = "Examples: spotify.exe, Discord.exe";
            websites = LabeledTextBox(root, 3,
                "Websites to block — one domain per line",
                String.Join(Environment.NewLine, current.Websites), 92);
            websites.ToolTip = "Examples: youtube.com, reddit.com";

            var soundPanel = new StackPanel { Margin = new Thickness(0, 10, 0, 18) };
            soundPanel.Children.Add(Label("Completion sound (blank uses the Windows notification sound)"));
            var soundRow = new Grid();
            soundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            soundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            sound = TextBoxStyle(current.SoundFile);
            Grid.SetColumn(sound, 0);
            soundRow.Children.Add(sound);
            var browse = new Button
            {
                Content = "Browse…",
                Height = 36,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(14, 0, 14, 0)
            };
            browse.Click += delegate
            {
                var picker = new OpenFileDialog
                {
                    Title = "Choose completion sound",
                    Filter = "Audio files|*.wav;*.mp3;*.wma;*.m4a|All files|*.*"
                };
                if (picker.ShowDialog(this) == true) sound.Text = picker.FileName;
            };
            Grid.SetColumn(browse, 1);
            soundRow.Children.Add(browse);
            soundPanel.Children.Add(soundRow);
            Grid.SetRow(soundPanel, 4);
            root.Children.Add(soundPanel);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var cancel = new Button { Content = "Cancel", Width = 86, Height = 38, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
            var save = new Button { Content = "Save", Width = 86, Height = 38, IsDefault = true };
            save.Click += Save;
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            Grid.SetRow(buttons, 5);
            root.Children.Add(buttons);
            Content = root;
        }

        private void Save(object sender, RoutedEventArgs e)
        {
            int duration;
            if (!Int32.TryParse(minutes.Text.Trim(), out duration) || duration < 1 || duration > 10080)
            {
                MessageBox.Show(this, "Enter a timer length between 1 and 10,080 minutes.",
                    "Invalid timer length", MessageBoxButton.OK, MessageBoxImage.Warning);
                minutes.Focus();
                return;
            }
            Result = new AppSettings
            {
                Minutes = duration,
                Applications = Lines(applications.Text),
                Websites = Lines(websites.Text),
                SoundFile = sound.Text.Trim().Trim('"')
            };
            DialogResult = true;
        }

        private static List<string> Lines(string text)
        {
            return text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static TextBox LabeledTextBox(Grid parent, int row, string label, string value, double minHeight)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            panel.Children.Add(Label(label));
            var box = TextBoxStyle(value);
            box.MinHeight = minHeight;
            box.AcceptsReturn = minHeight > 50;
            box.VerticalScrollBarVisibility = minHeight > 50 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
            panel.Children.Add(box);
            Grid.SetRow(panel, row);
            parent.Children.Add(panel);
            return box;
        }

        private static TextBlock Label(string text)
        {
            return new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(160, 170, 186)),
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 6)
            };
        }

        private static TextBox TextBoxStyle(string value)
        {
            return new TextBox
            {
                Text = value,
                Foreground = Brushes.White,
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 30, 41)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 58, 73)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 7, 9, 7),
                FontSize = 13
            };
        }
    }

    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, @"Local\FocusTimer-SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("Focus Timer is already running.", "Focus Timer");
                    return;
                }
                var app = new Application
                {
                    ShutdownMode = ShutdownMode.OnMainWindowClose
                };
                app.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e)
                {
                    try { BlockManager.RemoveWebsites(true); } catch { }
                    MessageBox.Show(e.Exception.Message, "Focus Timer error", MessageBoxButton.OK, MessageBoxImage.Error);
                    e.Handled = true;
                };
                app.Run(new MainWindow());
            }
        }
    }
}
