using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using YoutubeExplode;
using YoutubeExplode.Search;

namespace M2UT
{
    public partial class MainWindow : Window
    {
        private readonly MediaPlayer _mediaPlayer = new MediaPlayer();
        private static readonly Dictionary<string, System.Windows.Media.Imaging.BitmapImage?> PackImageCache = new();
        private ObservableCollection<SearchResult> _results = new ObservableCollection<SearchResult>();
        private ObservableCollection<SearchResult> _queue = new ObservableCollection<SearchResult>();
        private readonly YoutubeClient _youtube = CreateYouTubeClient();

        private static YoutubeClient CreateYouTubeClient()
        {
            // YouTube's player/stream endpoints reject requests without a
            // browser User-Agent (403 Forbidden); the default client sends
            // none, which breaks preview and downloads while search works.
            // Keep the handler settings YoutubeExplode relies on (notably
            // automatic decompression for the player JS used to decipher
            // stream URLs).
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All
            };
            var httpClient = new HttpClient(handler);
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            return new YoutubeClient(httpClient);
        }

        // FFmpeg check - deferred, not at startup to prevent freeze
        private bool ffmpegAvailable = false;
        private string? ffmpegExecutable;
        private FfmpegSource ffmpegSource = FfmpegSource.None;

        private enum FfmpegSource
        {
            None,
            Installed,
            Downloaded,
            Bundled
        }

        // Preview session state. Keeping this explicit prevents a second Preview
        // click from fighting over the same temp files or MediaPlayer source.
        private int _previewRequestId;
        private bool _isPreviewLoading;
        private System.Windows.Threading.DispatcherTimer? _previewStopTimer;
        private System.Windows.Threading.DispatcherTimer? _previewProgressTimer;
        private bool _isPreviewPlaying;
        private bool _isSeekingPreview;
        private bool _isUpdatingPreviewSlider;
        private double _widthBeforePreviewPanel = 600;
        private string? _previewSourceFile;
        private string? _previewConvertedFile;

        // GTA theme settings
        private const int CurrentVersionNumber = 200;
        private readonly Dictionary<string, string> _gameFolderOverrides = new(StringComparer.OrdinalIgnoreCase);
        private const string LatestReleaseApiUrl = "https://api.github.com/repos/ricecen0/m2UT/releases/latest";
        private static readonly string[] AvailableGames =
        {
            "Grand Theft Auto V",
            "Grand Theft Auto IV",
            "Grand Theft Auto: San Andreas",
            "Grand Theft Auto III",
            "Grand Theft Auto: Vice City",
            "Grand Theft Auto: Liberty City Stories",
            "Grand Theft Auto: Vice City Stories"
        };

        private static bool IsPspGame(string? game)
        {
            return game == "Grand Theft Auto: Liberty City Stories"
                || game == "Grand Theft Auto: Vice City Stories";
        }

        private static (string DetectPrefix, string CustomTracksFolder)[] GetPspSerialMappings(string game)
        {
            return game switch
            {
                "Grand Theft Auto: Liberty City Stories" => new[]
                {
                    ("ULUS10041", "ULUS10041CUSTOMTRACKS"),
                    ("ULES00151", "ULES00151CUSTOMTRACKS"),
                    ("ULES00182", "ULES00182CUSTOMTRACKS"),
                    ("ULJM05255", "ULJM05255CUSTOMTRACKS"),
                    ("ULJM05885", "ULJM05255CUSTOMTRACKS")
                },
                "Grand Theft Auto: Vice City Stories" => new[]
                {
                    ("ULUS10160", "ULUS10160CUSTOMTRACKS"),
                    ("ULES00502", "ULES00502CUSTOMTRACKS"),
                    ("ULES00503", "ULES00503CUSTOMTRACKS"),
                    ("ULJM05297", "ULJM05297CUSTOMTRACKS"),
                    ("ULJM05884", "ULJM05297CUSTOMTRACKS")
                },
                _ => Array.Empty<(string, string)>()
            };
        }
        private static readonly HttpClient UpdateHttpClient = CreateUpdateHttpClient();
        private static readonly Dictionary<string, string?> _pspImageDetectionCache = new(StringComparer.OrdinalIgnoreCase);
        private static string? _cachedPpssppMemStickDirectory;
        private static bool _ppssppMemStickDirectoryResolved;
        private bool _isCheckingForUpdates;
        private string selectedGame = "Grand Theft Auto V";
        private bool darkMode = false;
        private bool persistentQueuesEnabled = false;
        private static readonly string PreferencesFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "M2UT",
            "preferences.txt");

        private static readonly string PersistentQueuesFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "M2UT",
            "persistent-queues.json");

        // Legacy single-queue file from the first persistent-queue build.
        private static readonly string LegacyQueueFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "M2UT",
            "queue.json");

        private CancellationTokenSource? _downloadCancellation;
        private bool _isDownloadingQueue;

        public MainWindow()
        {
            try
            {
                InitializeComponent();
                DataContext = this;
                _mediaPlayer.MediaEnded += MediaPlayer_MediaEnded;
                SliderPreviewPosition.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(SliderPreviewPosition_DragStarted), true);
                SliderPreviewPosition.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(SliderPreviewPosition_DragCompleted), true);
                LstResults.ItemsSource = _results;
                LstQueue.ItemsSource = _queue;
                LstPersistentQueues.ItemsSource = _persistentQueueBatches;
                LoadPreferences();
                UpdateQueueHeader();
                LoadPersistentQueues();
                ApplyTheme();
                UpdatePersistentQueuesVisibility();
                InitializeGameSelector();
                InitializePlaceholder();

                // Check FFmpeg at startup - show message if missing
                CheckFfmpegAtStartup();
                UpdateStatusBar();
                Loaded += MainWindow_Loaded;
                Closing += MainWindow_Closing;
                _ = CheckForUpdatesAsync(manual: false);

            }
            catch (Exception ex)
            {
                MessageBox.Show("Startup error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                Application.Current.Shutdown();
            }
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyTheme();
            UpdatePersistentQueuesVisibility();
            if (persistentQueuesEnabled)
            {
                UpdatePersistentQueueHeader();
            }
        }

        private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_isClosingWithPersistentQueue)
                return;

            _isClosingWithPersistentQueue = true;
            ArchiveCurrentQueueOnClose();

            if (_isDownloadingQueue)
            {
                _downloadCancellation?.Cancel();
            }
        }

        private void CheckFfmpegAtStartup()
        {
            ffmpegAvailable = TryFindFfmpeg(out ffmpegExecutable, out ffmpegSource);
        }

        private static bool TryFindFfmpeg(out string? executable, out FfmpegSource source)
        {
            string baseDirectory = AppContext.BaseDirectory;
            string downloadedExecutable = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "M2UT",
                "ffmpeg",
                "ffmpeg.exe");

            // Prefer an already-installed FFmpeg from PATH. If that is unavailable,
            // use the copy downloaded by get-ffmpeg-latest.bat, then any bundled copy.
            var candidates = new[]
            {
                (Candidate: "ffmpeg", Source: FfmpegSource.Installed),
                (Candidate: downloadedExecutable, Source: FfmpegSource.Downloaded),
                (Candidate: Path.Combine(baseDirectory, "ffmpeg", "ffmpeg.exe"), Source: FfmpegSource.Bundled),
                (Candidate: Path.Combine(baseDirectory, "ffmpeg.exe"), Source: FfmpegSource.Bundled)
            };

            foreach (var (candidate, candidateSource) in candidates)
            {
                if (Path.IsPathRooted(candidate) && !File.Exists(candidate))
                    continue;

                try
                {
                    using var process = Process.Start(new ProcessStartInfo(candidate, "-version")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    if (process != null && process.WaitForExit(3000) && process.ExitCode == 0)
                    {
                        executable = candidate;
                        source = candidateSource;
                        return true;
                    }
                }
                catch
                {
                    // Try the next candidate.
                }
            }

            executable = null;
            source = FfmpegSource.None;
            return false;
        }

        private void LoadPreferences()
        {
            try
            {
                if (!File.Exists(PreferencesFilePath))
                    return;

                string[] lines = File.ReadAllLines(PreferencesFilePath);
                if (lines.Length == 0)
                    return;

                string savedGame = lines[0].Trim();
                if (AvailableGames.Contains(savedGame))
                    selectedGame = savedGame;

                darkMode = lines.Any(line => line.Trim().Equals("DarkMode=true", StringComparison.OrdinalIgnoreCase));
                persistentQueuesEnabled = !lines.Any(line => line.Trim().Equals("PersistentQueues=false", StringComparison.OrdinalIgnoreCase));

                foreach (string line in lines.Skip(1))
                {
                    const string prefix = "Override:";
                    if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    int separator = line.IndexOf('=');
                    if (separator <= prefix.Length)
                        continue;

                    string game = line.Substring(prefix.Length, separator - prefix.Length).Trim();
                    string folder = line.Substring(separator + 1).Trim().Trim('"');
                    if (AvailableGames.Contains(game) && !string.IsNullOrWhiteSpace(folder))
                        _gameFolderOverrides[game] = folder;
                }

            }
            catch
            {
                // Keep the default if preferences cannot be read.
            }
        }

        private void SavePreferences()
        {
            try
            {
                string? directory = Path.GetDirectoryName(PreferencesFilePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                var lines = new List<string>
                {
                    selectedGame,
                    "DarkMode=" + (darkMode ? "true" : "false"),
                    "PersistentQueues=" + (persistentQueuesEnabled ? "true" : "false")
                };
                foreach (string game in AvailableGames)
                {
                    if (_gameFolderOverrides.TryGetValue(game, out string? folder) && !string.IsNullOrWhiteSpace(folder))
                        lines.Add($"Override:{game}={folder}");
                }

                File.WriteAllLines(PreferencesFilePath, lines);
            }
            catch
            {
                // The app remains usable if the preference cannot be written.
            }
        }

        private void ApplyTheme()
        {
            SetThemeBrush("WindowBgBrush", darkMode ? Color.FromRgb(0x1E, 0x1E, 0x1E) : Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetThemeBrush("PanelBgBrush", darkMode ? Color.FromRgb(0x2A, 0x2A, 0x2A) : Color.FromRgb(0xF0, 0xF0, 0xF0));
            SetThemeBrush("ControlBgBrush", darkMode ? Color.FromRgb(0x33, 0x33, 0x33) : Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetThemeBrush("TextBrush", darkMode ? Colors.White : Colors.Black);
            SetThemeBrush("DimTextBrush", darkMode ? Color.FromRgb(0xAA, 0xAA, 0xAA) : Color.FromRgb(0x66, 0x66, 0x66));
            SetThemeBrush("BorderBrush", darkMode ? Color.FromRgb(0x4A, 0x4A, 0x4A) : Color.FromRgb(0xCC, 0xCC, 0xCC));
            SetThemeBrush("HoverBrush", darkMode ? Color.FromRgb(0x3A, 0x3A, 0x3A) : Color.FromRgb(0xE5, 0xE5, 0xE5));
            SetThemeBrush("ThumbBgBrush", darkMode ? Color.FromRgb(0x44, 0x44, 0x44) : Color.FromRgb(0xDD, 0xDD, 0xDD));
            UpdateTitleBarTheme();
            UpdateMenuIcons();
            UpdateStatusBar();
        }

        private static void SetThemeBrush(string key, Color color)
        {
            // XAML resource brushes may be frozen, so replace the resource
            // instead of mutating it. DynamicResource consumers then update.
            Application.Current.Resources[key] = new SolidColorBrush(color);
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private void UpdateTitleBarTheme()
        {
            // Match the Windows title bar to Dark Mode. No-op until the
            // window handle exists (ApplyTheme also runs from Loaded).
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero)
                {
                    return;
                }

                int value = darkMode ? 1 : 0;
                // DWMWA_USE_IMMERSIVE_DARK_MODE (20 on current Windows)
                DwmSetWindowAttribute(hwnd, 20, ref value, Marshal.SizeOf<int>());
            }
            catch
            {
                // Older Windows versions may not support this attribute.
            }
        }

        private static Brush GetThemeBrush(string key, Brush fallback)
        {
            return Application.Current.Resources[key] as Brush ?? fallback;
        }

        private void UpdateMenuIcons()
        {
            // The menu glyphs are black artwork; swap in the white variants
            // so they stay visible against the dark menu background.
            SetMenuIcon(ImgMiQuit, "ico-quit");
            SetMenuIcon(ImgMiPreferences, "ico-settings");
            SetMenuIcon(ImgMiCheckForUpdates, "ico-update");
            SetMenuIcon(ImgMiAbout, "ico-about");
        }

        private void SetMenuIcon(Image? image, string baseName)
        {
            if (image == null)
                return;

            string suffix = darkMode ? "-white" : string.Empty;
            var icon = LoadBitmapImageFromPackUri($"pack://application:,,,/ico/menu/{baseName}{suffix}.png");
            if (icon != null)
                image.Source = icon;
        }

        private sealed class PersistentQueueBatch : System.ComponentModel.INotifyPropertyChanged
        {
            private bool _isExpanded;

            public string Timestamp { get; set; } = string.Empty;
            public string Game { get; set; } = string.Empty;
            public List<PersistentQueueItem> Items { get; set; } = new();

            public bool IsExpanded
            {
                get => _isExpanded;
                set
                {
                    _isExpanded = value;
                    PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsExpanded)));
                }
            }

            public string Header => $"{Timestamp} • {Game} • {Items.Count} track{(Items.Count == 1 ? string.Empty : "s")}";

            public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        }

        private sealed class PersistentQueueItem
        {
            public string? Title { get; set; }
            public string? Duration { get; set; }
            public string? VideoId { get; set; }
            public string? Status { get; set; }
            public double Progress { get; set; }
            public bool IsProgressIndeterminate { get; set; } = true;
            public string? OutputPath { get; set; }
        }

        private readonly ObservableCollection<PersistentQueueBatch> _persistentQueueBatches = new();
        private bool _persistentQueuesLoaded;
        private bool _isClosingWithPersistentQueue;

        private void LoadPersistentQueues()
        {
            _persistentQueueBatches.Clear();

            try
            {
                if (!persistentQueuesEnabled)
                {
                    _persistentQueuesLoaded = true;
                    UpdatePersistentQueueHeader();
                    return;
                }

                if (File.Exists(PersistentQueuesFilePath))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(PersistentQueuesFilePath));
                    if (document.RootElement.TryGetProperty("batches", out JsonElement batches)
                        && batches.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement batch in batches.EnumerateArray())
                        {
                            var persistentBatch = new PersistentQueueBatch
                            {
                                Timestamp = batch.TryGetProperty("timestamp", out JsonElement timestampElement)
                                    ? timestampElement.GetString() ?? string.Empty
                                    : string.Empty,
                                Game = batch.TryGetProperty("game", out JsonElement gameElement)
                                    ? gameElement.GetString() ?? string.Empty
                                    : string.Empty
                            };

                            if (batch.TryGetProperty("items", out JsonElement items)
                                && items.ValueKind == JsonValueKind.Array)
                            {
                                persistentBatch.Items = items.EnumerateArray()
                                    .Select(ParsePersistentQueueItem)
                                    .Where(item => item != null)
                                    .Cast<PersistentQueueItem>()
                                    .ToList();
                            }

                            if (persistentBatch.Items.Count > 0)
                                _persistentQueueBatches.Add(persistentBatch);
                        }
                    }
                }
                else if (File.Exists(LegacyQueueFilePath))
                {
                    // Migrate the earlier single-queue format into one batch.
                    using var document = JsonDocument.Parse(File.ReadAllText(LegacyQueueFilePath));
                    if (document.RootElement.TryGetProperty("items", out JsonElement items)
                        && items.ValueKind == JsonValueKind.Array)
                    {
                        var legacyItems = items.EnumerateArray()
                            .Select(ParsePersistentQueueItem)
                            .Where(item => item != null)
                            .Cast<PersistentQueueItem>()
                            .ToList();
                        if (legacyItems.Count > 0)
                        {
                            _persistentQueueBatches.Add(new PersistentQueueBatch
                            {
                                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                                Game = selectedGame,
                                Items = legacyItems
                            });
                        }
                    }
                }
            }
            catch
            {
                _persistentQueueBatches.Clear();
            }

            _persistentQueuesLoaded = true;
            UpdatePersistentQueueHeader();
        }

        private static PersistentQueueItem? ParsePersistentQueueItem(JsonElement item)
        {
            string? videoId = item.TryGetProperty("videoId", out JsonElement idElement)
                ? idElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(videoId))
                return null;

            return new PersistentQueueItem
            {
                Title = item.TryGetProperty("title", out JsonElement titleElement) ? titleElement.GetString() : null,
                Duration = item.TryGetProperty("duration", out JsonElement durationElement) ? durationElement.GetString() : null,
                VideoId = videoId,
                Status = item.TryGetProperty("status", out JsonElement statusElement) ? statusElement.GetString() : null,
                Progress = item.TryGetProperty("progress", out JsonElement progressElement)
                    && progressElement.TryGetDouble(out double progress)
                    ? Math.Clamp(progress, 0, 100)
                    : 0,
                IsProgressIndeterminate = !(item.TryGetProperty("isProgressIndeterminate", out JsonElement indeterminateElement)
                    && indeterminateElement.ValueKind == JsonValueKind.True),
                OutputPath = item.TryGetProperty("outputPath", out JsonElement outputElement) ? outputElement.GetString() : null
            };
        }

        private void SavePersistentQueues()
        {
            if (!persistentQueuesEnabled || !_persistentQueuesLoaded)
                return;

            try
            {
                string? directory = Path.GetDirectoryName(PersistentQueuesFilePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                var payload = new
                {
                    version = 2,
                    batches = _persistentQueueBatches.Select(batch => new
                    {
                        timestamp = batch.Timestamp,
                        game = batch.Game,
                        items = batch.Items.Select(item => new
                        {
                            title = item.Title,
                            duration = item.Duration,
                            videoId = item.VideoId,
                            status = item.Status,
                            progress = item.Progress,
                            isProgressIndeterminate = item.IsProgressIndeterminate,
                            outputPath = item.OutputPath
                        }).ToList()
                    }).ToList()
                };

                File.WriteAllText(
                    PersistentQueuesFilePath,
                    JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch
            {
                // The in-memory UI remains usable if persistence fails.
            }
        }

        private void ArchiveCurrentQueueOnClose()
        {
            if (!persistentQueuesEnabled || _queue.Count == 0)
                return;

            var items = _queue.Select(item => new PersistentQueueItem
            {
                Title = item.Title,
                Duration = item.Duration,
                VideoId = item.VideoId,
                Status = item.Status == "Downloading" || item.Status == "Converting" ? "Queued" : item.Status,
                Progress = item.Status == "Completed" ? 100 : 0,
                IsProgressIndeterminate = item.Status != "Completed",
                OutputPath = item.OutputPath
            }).Where(item => !string.IsNullOrWhiteSpace(item.VideoId)).ToList();

            if (items.Count == 0)
                return;

            _persistentQueueBatches.Insert(0, new PersistentQueueBatch
            {
                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Game = selectedGame,
                Items = items
            });
            SavePersistentQueues();
        }

        private void UpdatePersistentQueuesVisibility()
        {
            if (PnlPersistentQueues != null)
                PnlPersistentQueues.Visibility = persistentQueuesEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdatePersistentQueueHeader()
        {
            if (TxtPersistentQueuesHeader == null)
                return;

            int trackCount = _persistentQueueBatches.Sum(batch => batch.Items.Count);
            TxtPersistentQueuesHeader.Text =
                $"Saved Queues ({_persistentQueueBatches.Count} batch{( _persistentQueueBatches.Count == 1 ? string.Empty : "es")}, {trackCount} tracks)";
        }

        private void BtnDeletePersistentQueue_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: PersistentQueueBatch batch })
                return;

            if (MessageBox.Show(
                    $"Delete saved queue from {batch.Timestamp} ({batch.Items.Count} track{(batch.Items.Count == 1 ? string.Empty : "s")})?",
                    "Saved Queues",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            _persistentQueueBatches.Remove(batch);
            SavePersistentQueues();
            UpdatePersistentQueueHeader();
            SbiStatus.Text = "Saved queue deleted";
        }

        private void InitializeGameSelector()
        {
            var installedByGame = AvailableGames.ToDictionary(game => game, game => IsGameInstalled(game));

            // If the saved game is not detected, fall back to the first detected
            // game so the dropdown never starts on a greyed-out entry (unless
            // no games were detected at all).
            if (!installedByGame[selectedGame] && installedByGame.Values.Any(installed => installed))
                selectedGame = AvailableGames.First(game => installedByGame[game]);

            CmbGame.Items.Clear();
            ComboBoxItem? selectedItem = null;
            bool pcSectionInserted = false;
            bool pspSectionInserted = false;
            foreach (string game in AvailableGames)
            {
                if (!pcSectionInserted)
                {
                    CmbGame.Items.Add(new ComboBoxItem
                    {
                        Content = "PC",
                        IsEnabled = false,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.Gray
                    });
                    pcSectionInserted = true;
                }

                if (IsPspGame(game) && !pspSectionInserted)
                {
                    CmbGame.Items.Add(new Separator());
                    CmbGame.Items.Add(new ComboBoxItem
                    {
                        Content = "PPSSPP (PSP)",
                        IsEnabled = false,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.Gray
                    });
                    pspSectionInserted = true;
                }

                bool installed = installedByGame[game];
                var item = new ComboBoxItem
                {
                    Content = game,
                    IsEnabled = installed,
                    ToolTip = installed ? null : "Not detected on this system"
                };
                CmbGame.Items.Add(item);
                if (game == selectedGame)
                    selectedItem = item;
            }

            // With nothing installed there is nothing valid to switch to.
            CmbGame.IsEnabled = installedByGame.Values.Any(installed => installed);

            if (selectedItem != null)
                CmbGame.SelectedItem = selectedItem;

            UpdateGameSelectionUI(selectedGame);
        }

        private bool IsGameInstalled(string game)
        {
            if (IsPspGame(game))
                return IsPspGameInstalled(game);

            if (GetEffectiveInstallFolder(game) != null)
                return true;

            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            return game switch
            {
                "Grand Theft Auto V" =>
                    Directory.Exists(Path.Combine(documents, "Rockstar Games", "GTAV"))
                    || Directory.Exists(Path.Combine(documents, "Rockstar Games", "GTA V")),
                "Grand Theft Auto IV" =>
                    Directory.Exists(Path.Combine(documents, "Rockstar Games", "GTA IV")),
                "Grand Theft Auto: San Andreas" =>
                    Directory.Exists(Path.Combine(documents, "GTA San Andreas User Files")),
                _ => false
            };
        }

        private static (string FolderName, string Keyword) GetInstallInfo(string game)
        {
            return game switch
            {
                "Grand Theft Auto IV" => ("Grand Theft Auto IV", "Grand Theft Auto IV"),
                "Grand Theft Auto: San Andreas" => ("Grand Theft Auto San Andreas", "Grand Theft Auto San Andreas"),
                "Grand Theft Auto III" => ("Grand Theft Auto III", "Grand Theft Auto III"),
                "Grand Theft Auto: Vice City" => ("Grand Theft Auto Vice City", "Grand Theft Auto Vice City"),
                "Grand Theft Auto: Liberty City Stories" => ("PPSSPP", "PPSSPP"),
                "Grand Theft Auto: Vice City Stories" => ("PPSSPP", "PPSSPP"),
                _ => ("Grand Theft Auto V", "Grand Theft Auto V")
            };
        }

        private static string? GetDetectedInstallFolder(string game)
        {
            if (IsPspGame(game))
                return ResolvePpssppMemStickDirectory();

            var (folderName, keyword) = GetInstallInfo(game);
            return GetGameInstallCandidates(folderName, keyword).FirstOrDefault(Directory.Exists);
        }

        private bool IsPspGameInstalled(string game)
        {
            string? memStickDirectory = GetEffectiveInstallFolder(game);
            if (memStickDirectory == null || !Directory.Exists(memStickDirectory))
                return false;

            // A manually pointed-at memory stick enables the entry even before
            // the first in-game save exists; otherwise require a detected save
            // for this game's serial so we pick the right region folder.
            if (_gameFolderOverrides.ContainsKey(game))
                return true;

            return DetectCustomTracksFolderName(game, memStickDirectory) != null;
        }

        private static string? ResolvePpssppMemStickDirectory()
        {
            if (_ppssppMemStickDirectoryResolved)
                return _cachedPpssppMemStickDirectory;

            _ppssppMemStickDirectoryResolved = true;
            foreach (string exeDirectory in GetPpssppExeDirectories())
            {
                string? resolved = ResolveMemStickFromExeDirectory(exeDirectory);
                if (!string.IsNullOrWhiteSpace(resolved) && Directory.Exists(resolved))
                {
                    _cachedPpssppMemStickDirectory = resolved;
                    return resolved;
                }
            }

            string documentsFallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PPSSPP");
            if (Directory.Exists(documentsFallback)
                && (Directory.Exists(Path.Combine(documentsFallback, "PSP"))
                    || File.Exists(Path.Combine(documentsFallback, "ppsspp.ini"))))
            {
                _cachedPpssppMemStickDirectory = documentsFallback;
                return documentsFallback;
            }

            _cachedPpssppMemStickDirectory = null;
            return null;
        }

        private static IEnumerable<string> GetPpssppExeDirectories()
        {
            var directories = new List<string>();

            try
            {
                string? pathVariable = Environment.GetEnvironmentVariable("PATH");
                if (!string.IsNullOrWhiteSpace(pathVariable))
                {
                    foreach (string entry in pathVariable.Split(';'))
                    {
                        string directory = entry.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(directory)
                            && (File.Exists(Path.Combine(directory, "PPSSPPWindows64.exe"))
                                || File.Exists(Path.Combine(directory, "PPSSPPWindows.exe"))))
                        {
                            directories.Add(directory);
                        }
                    }
                }
            }
            catch
            {
                // PATH lookup is best-effort.
            }

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            directories.Add(Path.Combine(programFiles, "PPSSPP"));
            directories.Add(Path.Combine(programFilesX86, "PPSSPP"));

            foreach (string steamRoot in GetSteamLibraryRoots())
                directories.Add(Path.Combine(steamRoot, "steamapps", "common", "PPSSPP"));

            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;

                string root = drive.RootDirectory.FullName;
                directories.Add(Path.Combine(root, "PPSSPP"));
                directories.Add(Path.Combine(root, "Games", "PPSSPP"));
                directories.Add(Path.Combine(root, "Emulators", "PPSSPP"));
                directories.Add(Path.Combine(root, "Emulation", "PPSSPP"));
            }

            // Last resort: shallow search of likely user/emulator locations
            // (bounded and cancellable by result count; found-by-pattern first).
            var shallowRoots = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { } profile
                    ? Path.Combine(profile, "Downloads")
                    : string.Empty,
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            shallowRoots.AddRange(
                DriveInfo.GetDrives()
                    .Where(drive => drive.IsReady && drive.DriveType == DriveType.Fixed)
                    .Select(drive => drive.RootDirectory.FullName));

            foreach (string exePath in FindFilesShallow(
                         shallowRoots,
                         path =>
                         {
                             string fileName = Path.GetFileName(path);
                             return fileName.Equals("PPSSPPWindows64.exe", StringComparison.OrdinalIgnoreCase)
                                 || fileName.Equals("PPSSPPWindows.exe", StringComparison.OrdinalIgnoreCase);
                         },
                         maxDepth: 3,
                         maxDirectoriesToVisit: 20000,
                         maxResults: 5))
            {
                string? directory = Path.GetDirectoryName(exePath);
                if (!string.IsNullOrWhiteSpace(directory))
                    directories.Add(directory);
            }

            return directories
                .Where(directory => File.Exists(Path.Combine(directory, "PPSSPPWindows64.exe"))
                    || File.Exists(Path.Combine(directory, "PPSSPPWindows.exe")))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly HashSet<string> ShallowSearchExcludedTopLevelNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "$Recycle.Bin",
            "Program Files",
            "Program Files (x86)",
            "ProgramData",
            "Recovery",
            "System Volume Information",
            "Users",
            "Windows"
        };

        private static List<string> FindFilesShallow(
            IEnumerable<string> roots,
            Func<string, bool> matches,
            int maxDepth,
            int maxDirectoriesToVisit = 20000,
            int maxResults = 50)
        {
            var results = new List<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<(string Path, int Depth)>();

            foreach (string root in roots)
            {
                if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                    queue.Enqueue((root, 0));
            }

            while (queue.Count > 0 && visited.Count < maxDirectoriesToVisit && results.Count < maxResults)
            {
                var (directory, depth) = queue.Dequeue();
                if (!visited.Add(directory))
                    continue;

                try
                {
                    foreach (string file in Directory.EnumerateFiles(directory))
                    {
                        if (matches(file))
                        {
                            results.Add(file);
                            if (results.Count >= maxResults)
                                return results;
                        }
                    }
                }
                catch
                {
                    // Skip unreadable folders.
                }

                if (depth >= maxDepth)
                    continue;

                bool isDriveRoot = depth == 0
                    && string.Equals(
                        Path.GetPathRoot(directory),
                        directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase);

                try
                {
                    foreach (string subDirectory in Directory.EnumerateDirectories(directory))
                    {
                        try
                        {
                            var attributes = File.GetAttributes(subDirectory);
                            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                                continue;

                            string name = Path.GetFileName(subDirectory);
                            if (isDriveRoot && ShallowSearchExcludedTopLevelNames.Contains(name))
                                continue;

                            queue.Enqueue((subDirectory, depth + 1));
                        }
                        catch
                        {
                            // Skip unreadable subfolders.
                        }
                    }
                }
                catch
                {
                    // Skip unreadable folders.
                }
            }

            return results;
        }

        internal static string? ResolveMemStickFromExeDirectory(string exeDirectory)
        {
            if (string.IsNullOrWhiteSpace(exeDirectory) || !Directory.Exists(exeDirectory))
                return null;

            string installedTxtPath = Path.Combine(exeDirectory, "installed.txt");
            if (File.Exists(installedTxtPath))
            {
                try
                {
                    string content = File.ReadAllText(installedTxtPath).Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        return Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PPSSPP");
                    }

                    return Path.IsPathRooted(content)
                        ? content
                        : Path.Combine(exeDirectory, content);
                }
                catch
                {
                    return Path.Combine(exeDirectory, "memstick");
                }
            }

            return Path.Combine(exeDirectory, "memstick");
        }

        private static string? DetectCustomTracksFolderName(string game, string memStickDirectory)
        {
            string saveDataDirectory = Path.Combine(memStickDirectory, "PSP", "SAVEDATA");

            try
            {
                if (Directory.Exists(saveDataDirectory))
                {
                    foreach (string directory in Directory.EnumerateDirectories(saveDataDirectory))
                    {
                        string name = Path.GetFileName(directory).ToUpperInvariant();
                        foreach (var (detectPrefix, customTracksFolder) in GetPspSerialMappings(game))
                        {
                            if (name.StartsWith(detectPrefix, StringComparison.OrdinalIgnoreCase))
                                return customTracksFolder;
                        }
                    }
                }
            }
            catch
            {
                // Fall through to disc-image detection.
            }

            return DetectCustomTracksFolderFromImages(game, memStickDirectory);
        }

        private static string? DetectCustomTracksFolderFromImages(string game, string memStickDirectory)
        {
            string cacheKey = game + "|" + memStickDirectory;
            if (_pspImageDetectionCache.TryGetValue(cacheKey, out string? cached))
                return cached;

            string? result = null;
            foreach (string candidate in GetPspImageCandidates(memStickDirectory))
            {
                string extension = Path.GetExtension(candidate).ToLowerInvariant();
                string? discId = extension == ".cso" ? null : TryGetDiscId(candidate);

                if (!string.IsNullOrWhiteSpace(discId))
                {
                    string normalized = discId.Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
                    foreach (var (detectPrefix, customTracksFolder) in GetPspSerialMappings(game))
                    {
                        if (normalized.Equals(detectPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            result = customTracksFolder;
                            break;
                        }
                    }
                    if (result != null)
                        break;
                    continue;
                }

                if (extension == ".cso")
                {
                    string fileName = Path.GetFileName(candidate).ToUpperInvariant();
                    foreach (var (detectPrefix, customTracksFolder) in GetPspSerialMappings(game))
                    {
                        if (fileName.Contains(detectPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            result = customTracksFolder;
                            break;
                        }
                    }

                    if (result == null)
                    {
                        bool titleMatches = game == "Grand Theft Auto: Liberty City Stories"
                            ? fileName.Contains("LIBERTY CITY STORIES", StringComparison.OrdinalIgnoreCase)
                            : fileName.Contains("VICE CITY STORIES", StringComparison.OrdinalIgnoreCase);
                        if (titleMatches)
                            result = GetPspSerialMappings(game).Select(mapping => mapping.CustomTracksFolder).FirstOrDefault();
                    }
                    if (result != null)
                        break;
                }
            }

            _pspImageDetectionCache[cacheKey] = result;
            return result;
        }

        private static List<string> GetPspImageCandidates(string memStickDirectory)
        {
            var candidates = new List<string>();
            void AddCandidate(string? path)
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)
                    && !candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(path);
                }
            }

            string pspIsoDirectory = Path.Combine(memStickDirectory, "PSP", "ISO");
            if (Directory.Exists(pspIsoDirectory))
            {
                try
                {
                    foreach (string file in Directory.EnumerateFiles(pspIsoDirectory))
                        AddCandidate(file);
                }
                catch { }
            }

            string[] iniPaths =
            {
                Path.Combine(memStickDirectory, "PSP", "SYSTEM", "ppsspp.ini"),
                Path.Combine(memStickDirectory, "ppsspp.ini")
            };
            foreach (string iniPath in iniPaths)
            {
                try
                {
                    if (!File.Exists(iniPath))
                        continue;

                    string iniText = File.ReadAllText(iniPath);
                    foreach (System.Text.RegularExpressions.Match match in
                        System.Text.RegularExpressions.Regex.Matches(
                            iniText,
                            "[^\\s\"']+\\.(?:iso|cso|pbp)",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    {
                        AddCandidate(match.Value.Trim().Trim('"', '\''));
                    }
                }
                catch
                {
                    // Recent-games parsing is best-effort.
                }
            }

            var shallowRoots = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };

            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;

                string root = drive.RootDirectory.FullName;
                shallowRoots.Add(Path.Combine(root, "Games"));
                shallowRoots.Add(Path.Combine(root, "Emulators"));
                shallowRoots.Add(Path.Combine(root, "ROMs"));
                shallowRoots.Add(Path.Combine(root, "ISO"));
                shallowRoots.Add(Path.Combine(root, "PPSSPP"));
            }

            foreach (string file in FindFilesShallow(
                         shallowRoots,
                         path =>
                         {
                             string extension = Path.GetExtension(path);
                             return extension.Equals(".iso", StringComparison.OrdinalIgnoreCase)
                                 || extension.Equals(".cso", StringComparison.OrdinalIgnoreCase)
                                 || extension.Equals(".pbp", StringComparison.OrdinalIgnoreCase);
                         },
                         maxDepth: 2,
                         maxDirectoriesToVisit: 8000,
                         maxResults: 50))
            {
                AddCandidate(file);
            }

            return candidates.Take(50).ToList();
        }

        private static string? TryGetDiscId(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            return extension switch
            {
                ".pbp" => TryGetDiscIdFromPbp(path),
                ".iso" => TryGetDiscIdFromIso(path),
                _ => null
            };
        }

        private static string? TryGetDiscIdFromPbp(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 0x28)
                    return null;

                byte[] header = new byte[0x28];
                if (stream.Read(header.AsSpan()) != header.Length)
                    return null;
                if (header[0] != 0x00 || header[1] != (byte)'P' || header[2] != (byte)'B' || header[3] != (byte)'P')
                    return null;

                uint paramSfoOffset = BitConverter.ToUInt32(header, 8);
                if (paramSfoOffset == 0 || paramSfoOffset >= stream.Length)
                    return null;

                stream.Seek(paramSfoOffset, SeekOrigin.Begin);
                int bytesToRead = (int)Math.Min(65536, stream.Length - paramSfoOffset);
                byte[] sfoData = new byte[bytesToRead];
                int read = stream.Read(sfoData.AsSpan());
                if (read < bytesToRead)
                    Array.Resize(ref sfoData, read);

                return ParseDiscIdFromSfo(sfoData);
            }
            catch
            {
                return null;
            }
        }

        private static string? TryGetDiscIdFromIso(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

                byte[] ReadSector(long sectorNumber)
                {
                    byte[] sector = new byte[2048];
                    stream.Seek(sectorNumber * 2048, SeekOrigin.Begin);
                    int read = 0;
                    while (read < sector.Length)
                    {
                        int count = stream.Read(sector, read, sector.Length - read);
                        if (count == 0)
                            break;
                        read += count;
                    }
                    return sector;
                }

                byte[] primaryVolumeDescriptor = ReadSector(16);
                if (primaryVolumeDescriptor.Length < 190
                    || primaryVolumeDescriptor[0] != 1
                    || Encoding.ASCII.GetString(primaryVolumeDescriptor, 1, 5) != "CD001")
                {
                    return null;
                }

                string systemId = Encoding.ASCII.GetString(primaryVolumeDescriptor, 8, 32).Trim().Trim('"');
                if (!systemId.StartsWith("PSP GAME", StringComparison.OrdinalIgnoreCase))
                    return null;

                uint rootExtent = BitConverter.ToUInt32(primaryVolumeDescriptor, 156 + 2);
                uint rootSize = BitConverter.ToUInt32(primaryVolumeDescriptor, 156 + 10);
                var rootEntries = ReadIsoDirectory(ReadSector, rootExtent, rootSize);
                var pspGameEntry = rootEntries.FirstOrDefault(entry =>
                    entry.Name != null
                    && entry.Name.Equals("PSP_GAME", StringComparison.OrdinalIgnoreCase)
                    && entry.IsDirectory);
                if (pspGameEntry.Name == null)
                    return null;

                var gameEntries = ReadIsoDirectory(ReadSector, pspGameEntry.Extent, pspGameEntry.Size);
                var paramSfoEntry = gameEntries.FirstOrDefault(entry =>
                    entry.Name != null
                    && entry.Name.Equals("PARAM.SFO", StringComparison.OrdinalIgnoreCase)
                    && !entry.IsDirectory);
                if (paramSfoEntry.Name == null)
                    return null;

                var sfoData = new List<byte>();
                long remaining = paramSfoEntry.Size;
                long sector = paramSfoEntry.Extent;
                while (remaining > 0)
                {
                    byte[] sectorData = ReadSector(sector++);
                    int take = (int)Math.Min(remaining, sectorData.Length);
                    sfoData.AddRange(sectorData.Take(take));
                    remaining -= take;
                }

                return ParseDiscIdFromSfo(sfoData.ToArray());
            }
            catch
            {
                return null;
            }
        }

        private static List<(string? Name, long Extent, uint Size, bool IsDirectory)> ReadIsoDirectory(
            Func<long, byte[]> readSector,
            long extent,
            uint size)
        {
            var entries = new List<(string?, long, uint, bool)>();
            long sectorCount = (size + 2047) / 2048;

            for (long sectorIndex = 0; sectorIndex < sectorCount; sectorIndex++)
            {
                byte[] sector = readSector(extent + sectorIndex);
                int offset = 0;
                while (offset < sector.Length)
                {
                    int recordLength = sector[offset];
                    if (recordLength == 0)
                        break;
                    if (offset + 33 <= sector.Length)
                    {
                        uint entryExtent = BitConverter.ToUInt32(sector, offset + 2);
                        uint entrySize = BitConverter.ToUInt32(sector, offset + 10);
                        bool isDirectory = (sector[offset + 25] & 2) != 0;
                        int nameLength = sector[offset + 32];
                        string name = nameLength > 0 && offset + 33 + nameLength <= sector.Length
                            ? Encoding.ASCII.GetString(sector, offset + 33, nameLength)
                            : string.Empty;
                        int versionSeparator = name.IndexOf(';');
                        if (versionSeparator >= 0)
                            name = name.Substring(0, versionSeparator);

                        entries.Add((name, entryExtent, entrySize, isDirectory));
                    }
                    offset += recordLength;
                }
            }

            return entries;
        }

        private static string? ParseDiscIdFromSfo(byte[] sfoData)
        {
            try
            {
                if (sfoData.Length < 20
                    || sfoData[0] != 0x00
                    || Encoding.ASCII.GetString(sfoData, 1, 3) != "PSF")
                {
                    return null;
                }

                uint keyTableOffset = BitConverter.ToUInt32(sfoData, 8);
                uint dataTableOffset = BitConverter.ToUInt32(sfoData, 12);
                uint entryCount = BitConverter.ToUInt32(sfoData, 16);

                for (uint i = 0; i < entryCount; i++)
                {
                    long entryOffsetLong = 0x14L + (i * 0x10L);
                    if (entryOffsetLong < 0 || entryOffsetLong + 16 > sfoData.Length)
                        break;
                    int entryOffset = (int)entryOffsetLong;

                    ushort keyOffset = BitConverter.ToUInt16(sfoData, entryOffset);
                    uint dataLength = BitConverter.ToUInt32(sfoData, entryOffset + 4);
                    uint dataOffset = BitConverter.ToUInt32(sfoData, entryOffset + 12);

                    long keyStartLong = (long)keyTableOffset + keyOffset;
                    if (keyStartLong < 0 || keyStartLong >= sfoData.Length)
                        continue;
                    int keyStart = (int)keyStartLong;
                    int keyEnd = keyStart;
                    while (keyEnd < sfoData.Length && sfoData[keyEnd] != 0)
                        keyEnd++;
                    string key = Encoding.ASCII.GetString(sfoData, keyStart, keyEnd - keyStart);
                    if (!key.Equals("DISC_ID", StringComparison.OrdinalIgnoreCase))
                        continue;

                    long valueStartLong = (long)dataTableOffset + dataOffset;
                    if (valueStartLong < 0 || valueStartLong >= sfoData.Length)
                        return null;
                    int valueStart = (int)valueStartLong;
                    int valueEnd = valueStart;
                    int maxEnd = (int)Math.Min(sfoData.Length, valueStartLong + dataLength);
                    while (valueEnd < maxEnd && sfoData[valueEnd] != 0)
                        valueEnd++;

                    string discId = Encoding.ASCII.GetString(sfoData, valueStart, valueEnd - valueStart)
                        .Replace("-", string.Empty, StringComparison.Ordinal)
                        .Trim()
                        .ToUpperInvariant();
                    return string.IsNullOrWhiteSpace(discId) ? null : discId;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        private static string ResolveCustomTracksFolderName(string game, string memStickDirectory)
        {
            return DetectCustomTracksFolderName(game, memStickDirectory)
                ?? GetPspSerialMappings(game).Select(mapping => mapping.CustomTracksFolder).FirstOrDefault()
                ?? "CUSTOMTRACKS";
        }

        private string? GetEffectiveInstallFolder(string game)
        {
            if (_gameFolderOverrides.TryGetValue(game, out string? overrideFolder)
                && Directory.Exists(overrideFolder))
            {
                return overrideFolder;
            }

            return GetDetectedInstallFolder(game);
        }

        private string GetDestinationForInstallFolder(string game, string? installFolder)
        {
            if (IsPspGame(game))
            {
                string memStickDirectory = !string.IsNullOrWhiteSpace(installFolder) && Directory.Exists(installFolder)
                    ? installFolder
                    : GetEffectiveInstallFolder(game) ?? Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PPSSPP");
                return Path.Combine(
                    memStickDirectory,
                    "PSP",
                    "SAVEDATA",
                    ResolveCustomTracksFolderName(game, memStickDirectory));
            }

            bool usesInstallMp3Folder =
                game == "Grand Theft Auto III" || game == "Grand Theft Auto: Vice City";

            if (usesInstallMp3Folder
                && !string.IsNullOrWhiteSpace(installFolder)
                && Directory.Exists(installFolder))
            {
                return Path.Combine(installFolder, "mp3");
            }

            return GetUserMusicDirectory(game);
        }

        private static IEnumerable<string> GetGameInstallCandidates(string gameFolderName, string? displayNameKeyword = null)
        {
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            var installCandidates = new List<string>();
            foreach (string steamRoot in GetSteamLibraryRoots())
                installCandidates.Add(Path.Combine(steamRoot, "steamapps", "common", gameFolderName));

            // Rockstar Games Launcher layouts.
            installCandidates.Add(Path.Combine(programFiles, "Rockstar Games", "Games", gameFolderName));
            installCandidates.Add(Path.Combine(programFilesX86, "Rockstar Games", "Games", gameFolderName));
            installCandidates.Add(Path.Combine(programFiles, "Rockstar Games", gameFolderName));
            installCandidates.Add(Path.Combine(programFilesX86, "Rockstar Games", gameFolderName));
            installCandidates.Add(Path.Combine(programFiles, gameFolderName));
            installCandidates.Add(Path.Combine(programFilesX86, gameFolderName));

            if (!string.IsNullOrWhiteSpace(displayNameKeyword))
            {
                installCandidates.AddRange(GetRegistryInstallLocations(displayNameKeyword));
                installCandidates.AddRange(GetEpicInstallLocations(displayNameKeyword));
            }

            return installCandidates
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static List<string> GetRegistryInstallLocations(string displayNameKeyword)
        {
            var locations = new List<string>();
            string[] uninstallPaths =
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };

            void Scan(Microsoft.Win32.RegistryKey? root, string subKeyPath)
            {
                try
                {
                    using var uninstallKey = root?.OpenSubKey(subKeyPath);
                    if (uninstallKey == null)
                        return;

                    foreach (string subKeyName in uninstallKey.GetSubKeyNames())
                    {
                        using var entry = uninstallKey.OpenSubKey(subKeyName);
                        string? displayName = entry?.GetValue("DisplayName") as string;
                        string? installLocation = entry?.GetValue("InstallLocation") as string;
                        if (string.IsNullOrWhiteSpace(displayName)
                            || string.IsNullOrWhiteSpace(installLocation)
                            || !displayName.Contains(displayNameKeyword, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string cleaned = installLocation.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(cleaned) && Directory.Exists(cleaned))
                            locations.Add(cleaned);
                    }
                }
                catch
                {
                    // Registry access is best-effort.
                }
            }

            Scan(Microsoft.Win32.Registry.LocalMachine, uninstallPaths[0]);
            Scan(Microsoft.Win32.Registry.LocalMachine, uninstallPaths[1]);
            Scan(Microsoft.Win32.Registry.CurrentUser, uninstallPaths[0]);
            Scan(Microsoft.Win32.Registry.CurrentUser, uninstallPaths[1]);

            return locations.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<string> GetEpicInstallLocations(string displayNameKeyword)
        {
            var locations = new List<string>();

            try
            {
                string manifestsDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Epic",
                    "EpicGamesLauncher",
                    "Data",
                    "Manifests");

                if (!Directory.Exists(manifestsDirectory))
                    return locations;

                foreach (string manifestPath in Directory.EnumerateFiles(manifestsDirectory, "*.item"))
                {
                    try
                    {
                        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                        JsonElement root = document.RootElement;
                        string? displayName = root.TryGetProperty("DisplayName", out JsonElement nameElement)
                            ? nameElement.GetString()
                            : null;
                        string? installLocation = root.TryGetProperty("InstallLocation", out JsonElement locationElement)
                            ? locationElement.GetString()
                            : null;

                        if (string.IsNullOrWhiteSpace(displayName)
                            || string.IsNullOrWhiteSpace(installLocation)
                            || !displayName.Contains(displayNameKeyword, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (Directory.Exists(installLocation))
                            locations.Add(installLocation.Trim().Trim('"'));
                    }
                    catch
                    {
                        // Skip malformed/unreadable manifests.
                    }
                }
            }
            catch
            {
                // Epic detection is best-effort.
            }

            return locations.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<string> GetSteamLibraryRoots()
        {
            var steamRoots = new List<string>();

            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                string? steamPath = key?.GetValue("SteamPath") as string;
                if (!string.IsNullOrWhiteSpace(steamPath))
                {
                    steamRoots.Add(steamPath);

                    string libraryFoldersPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
                    if (File.Exists(libraryFoldersPath))
                    {
                        foreach (string line in File.ReadLines(libraryFoldersPath))
                        {
                            if (!line.Contains("\"path\"", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string[] parts = line.Split('"');
                            if (parts.Length > 3)
                            {
                                string libraryPath = parts[3].Replace("\\\\", "\\").Trim();
                                if (!string.IsNullOrWhiteSpace(libraryPath))
                                    steamRoots.Add(libraryPath);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Fall back to the standard Steam locations below.
            }

            steamRoots.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));
            steamRoots.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam"));

            // Common Steam library layouts on other drives. These are only
            // candidate roots; downstream checks require the game folders to exist.
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                        continue;

                    string root = drive.RootDirectory.FullName;
                    steamRoots.Add(Path.Combine(root, "SteamLibrary"));
                    steamRoots.Add(Path.Combine(root, "Steam"));
                    steamRoots.Add(Path.Combine(root, "Games", "SteamLibrary"));
                    steamRoots.Add(root);
                }
            }
            catch
            {
                // Drive enumeration is best-effort.
            }

            return steamRoots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private void UpdateGameSelectionUI(string game)
        {
            bool isPsp = IsPspGame(game);
            if (RbMP3 != null) RbMP3.IsEnabled = !isPsp;
            if (RbWAV != null) RbWAV.IsEnabled = !isPsp;
            if (CmbMp3Bitrate != null) CmbMp3Bitrate.IsEnabled = !isPsp && RbMP3?.IsChecked == true;
            if (PnlPcFormat != null) PnlPcFormat.Visibility = isPsp ? Visibility.Collapsed : Visibility.Visible;
            if (TxtPspFormat != null) TxtPspFormat.Visibility = isPsp ? Visibility.Visible : Visibility.Collapsed;
            ImgGameLogo.Source = LoadGameLogo(game);
            string destination = GetUserMusicDirectory(game);
            TxtGameDestination.Text = destination;
            TxtGameDestination.ToolTip = destination;
        }

        private void CmbGame_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            string? selected = (CmbGame.SelectedItem as ComboBoxItem)?.Content as string
                ?? CmbGame.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(selected) || !AvailableGames.Contains(selected))
                return;

            selectedGame = selected;
            UpdateGameSelectionUI(selectedGame);
            SavePreferences();
            UpdateStatusBar();
        }

        private void BtnOpenUserMusicFolder_Click(object sender, RoutedEventArgs e)
        {
            string directory = GetUserMusicDirectory(selectedGame);

            try
            {
                Directory.CreateDirectory(directory);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{directory}\"",
                    UseShellExecute = true
                });
                SbiStatus.Text = "Opened: " + directory;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open folder:\n" + directory + "\n\n" + ex.Message, "User Music Folder", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static HttpClient CreateUpdateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("m2UT-UpdateChecker");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }

        private static int? ParseVersionNumber(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return null;

            string cleaned = tag.Trim().TrimStart('v', 'V');
            return int.TryParse(cleaned, out int version) ? version : null;
        }

        private async Task CheckForUpdatesAsync(bool manual)
        {
            if (_isCheckingForUpdates)
                return;

            _isCheckingForUpdates = true;
            try
            {
                string json = await UpdateHttpClient.GetStringAsync(LatestReleaseApiUrl);
                using var document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;

                string? tag = root.TryGetProperty("tag_name", out JsonElement tagElement)
                    ? tagElement.GetString()
                    : null;
                string? releaseUrl = root.TryGetProperty("html_url", out JsonElement urlElement)
                    ? urlElement.GetString()
                    : "https://github.com/ricecen0/m2UT/releases/latest";

                int? latestVersion = ParseVersionNumber(tag);
                if (latestVersion.HasValue && latestVersion.Value > CurrentVersionNumber)
                {
                    string displayTag = string.IsNullOrWhiteSpace(tag) ? $"v{latestVersion.Value}" : tag!;
                    SbiStatus.Text = $"m2UT {displayTag} is available";

                    var result = MessageBox.Show(
                        $"m2UT {displayTag} is available. You're on v{CurrentVersionNumber}.\n\nOpen the GitHub release page?",
                        "Update available",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);
                    if (result == MessageBoxResult.Yes && !string.IsNullOrWhiteSpace(releaseUrl))
                    {
                        try { Process.Start(new ProcessStartInfo(releaseUrl) { UseShellExecute = true }); } catch { }
                    }
                    else if (result == MessageBoxResult.No)
                    {
                        UpdateStatusBar();
                    }
                }
                else if (manual)
                {
                    MessageBox.Show($"You're up to date (v{CurrentVersionNumber}).", "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch
            {
                if (manual)
                {
                    MessageBox.Show(
                        "Could not check for updates. GitHub may be unreachable, or no published release is accessible.",
                        "Check for Updates",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            finally
            {
                _isCheckingForUpdates = false;
            }
        }

        private string GetUserMusicDirectory(string? game = null)
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string effectiveGame = string.IsNullOrWhiteSpace(game) ? selectedGame : game;

            if (IsPspGame(effectiveGame))
            {
                string memStickDirectory = GetEffectiveInstallFolder(effectiveGame)
                    ?? Path.Combine(documents, "PPSSPP");
                string customTracksFolder = ResolveCustomTracksFolderName(effectiveGame, memStickDirectory);
                return Path.Combine(memStickDirectory, "PSP", "SAVEDATA", customTracksFolder);
            }

            if (effectiveGame == "Grand Theft Auto: San Andreas")
            {
                // Actual classic PC San Andreas user-tracks location.
                return Path.Combine(documents, "GTA San Andreas User Files", "User Tracks");
            }

            if (effectiveGame == "Grand Theft Auto III")
            {
                // Classic GTA III reads custom MP3/WAV files from the
                // installation folder's mp3 directory.
                if (_gameFolderOverrides.TryGetValue(effectiveGame, out string? overrideFolder)
                    && Directory.Exists(overrideFolder))
                {
                    return Path.Combine(overrideFolder, "mp3");
                }

                return GetClassicMp3Directory("Grand Theft Auto III", "Grand Theft Auto III");
            }

            if (effectiveGame == "Grand Theft Auto: Vice City")
            {
                // Classic GTA Vice City uses the same installation-folder
                // mp3 convention as GTA III.
                if (_gameFolderOverrides.TryGetValue(effectiveGame, out string? overrideFolder)
                    && Directory.Exists(overrideFolder))
                {
                    return Path.Combine(overrideFolder, "mp3");
                }

                return GetClassicMp3Directory("Grand Theft Auto Vice City", "Grand Theft Auto Vice City");
            }

            string gameFolder = effectiveGame == "Grand Theft Auto IV" ? "GTA IV" : "GTA V";
            return Path.Combine(documents, "Rockstar Games", gameFolder, "User Music");
        }

        private static string GetClassicMp3Directory(string gameFolderName, string displayNameKeyword)
        {
            foreach (string installCandidate in GetGameInstallCandidates(gameFolderName, displayNameKeyword))
            {
                if (Directory.Exists(installCandidate))
                    return Path.Combine(installCandidate, "mp3");
            }

            // Default Steam library location when an installation cannot be found.
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return Path.Combine(programFilesX86, "Steam", "steamapps", "common", gameFolderName, "mp3");
        }

        private void InitializePlaceholder()
        {
            try
            {
                if (txtSearch.Tag != null && txtSearch.Tag.ToString() == "Search YouTube...")
                {
                    txtSearch.Text = "Search YouTube...";
                    txtSearch.SetResourceReference(TextElement.ForegroundProperty, "DimTextBrush");
                }
            }
            catch { }
        }

        // ----- Menu handlers -----
        private void MiQuit_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

        private void MiPreferences_Click(object sender, RoutedEventArgs e)
        {
            ShowPreferencesDialog();
        }

        private void MiAbout_Click(object sender, RoutedEventArgs e)
        {
            ShowAboutDialog();
        }

        private async void MiCheckForUpdates_Click(object sender, RoutedEventArgs e)
        {
            await CheckForUpdatesAsync(manual: true);
        }

        private void ShowAboutDialog()
        {
            var dialog = new Window
            {
                Title = "About m2UT",
                Owner = Application.Current.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                Margin = new Thickness(10)
            };
            dialog.SetResourceReference(Window.BackgroundProperty, "WindowBgBrush");
            dialog.SetResourceReference(Window.ForegroundProperty, "TextBrush");

            var stack = new StackPanel
            {
                Margin = new Thickness(24),
                HorizontalAlignment = HorizontalAlignment.Center
            };

            stack.Children.Add(new TextBlock
            {
                Text = "Made by Ryzen / ricecen with <3",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 10)
            });

            void OpenGitHub()
            {
                try { Process.Start(new ProcessStartInfo("https://github.com/ricecen0/") { UseShellExecute = true }); } catch { }
            }

            var githubIcon = new Image
            {
                Width = 36,
                Height = 36,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 16),
                Cursor = Cursors.Hand,
                ToolTip = "https://github.com/ricecen0/",
                Source = LoadBitmapImageFromPackUri(darkMode
                    ? "pack://application:,,,/ico/about/ico-gh-dark.png"
                    : "pack://application:,,,/ico/about/ico-gh-light.png")
            };
            githubIcon.MouseLeftButtonUp += (s, e) => OpenGitHub();
            stack.Children.Add(githubIcon);

            var btnOk = new Button
            {
                Content = "OK",
                Width = 80,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            btnOk.Click += (s, args) => dialog.Close();
            stack.Children.Add(btnOk);

            dialog.Content = stack;
            dialog.ShowDialog();
        }

        private static System.Windows.Media.Imaging.BitmapImage? LoadGameLogo(string game)
        {
            string fileName = game switch
            {
                "Grand Theft Auto IV" => "ico-4.png",
                "Grand Theft Auto: San Andreas" => "ico-sa.png",
                "Grand Theft Auto III" => "ico-3.png",
                "Grand Theft Auto: Vice City" => "ico-vc.png",
                "Grand Theft Auto: Liberty City Stories" => "gta-lcs.png",
                "Grand Theft Auto: Vice City Stories" => "ico-vcs.png",
                _ => "ico-5.png"
            };
            var image = LoadBitmapImageFromPackUri($"pack://application:,,,/ico/games/{fileName}");
            return image ?? LoadBitmapImageFromPackUri("pack://application:,,,/ico/app/m2ut-ico.ico");
        }

        private static System.Windows.Media.Imaging.BitmapImage? LoadBitmapImageFromPackUri(string packUri)
        {
            if (PackImageCache.TryGetValue(packUri, out var cached))
                return cached;

            System.Windows.Media.Imaging.BitmapImage? image = null;
            try
            {
                image = new System.Windows.Media.Imaging.BitmapImage();
                image.BeginInit();
                image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(packUri, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
            }
            catch
            {
                image = null;
            }

            PackImageCache[packUri] = image;
            return image;
        }

        private void ShowPreferencesDialog()
        {
            var dialog = new Window
            {
                Title = "Preferences",
                Owner = Application.Current.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                Margin = new Thickness(10)
            };
            dialog.SetResourceReference(Window.BackgroundProperty, "WindowBgBrush");
            dialog.SetResourceReference(Window.ForegroundProperty, "TextBrush");

            var stack = new StackPanel { Margin = new Thickness(20) };

            var label = new TextBlock { Text = "Game install folders:", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
            stack.Children.Add(label);

            var introText = new TextBlock
            {
                Text = "Leave a folder blank to auto-detect it. Selecting a game executable below marks that game as installed.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 10)
            };
            stack.Children.Add(introText);

            var darkModeCheckBox = new CheckBox
            {
                Content = "Dark Mode",
                IsChecked = darkMode,
                Margin = new Thickness(0, 0, 0, 14)
            };
            stack.Children.Add(darkModeCheckBox);

            var persistentQueuesCheckBox = new CheckBox
            {
                Content = "Persistent queues",
                IsChecked = persistentQueuesEnabled,
                Margin = new Thickness(0, 0, 0, 14)
            };
            stack.Children.Add(persistentQueuesCheckBox);

            var columns = new Grid();
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(390) });
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(390) });

            var pcPanel = new StackPanel();
            pcPanel.Children.Add(new TextBlock
            {
                Text = "PC",
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var pspPanel = new StackPanel { Margin = new Thickness(20, 0, 0, 0) };
            pspPanel.Children.Add(new TextBlock
            {
                Text = "PPSSPP (PSP)",
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Margin = new Thickness(0, 0, 0, 10)
            });

            Grid.SetColumn(pcPanel, 0);
            Grid.SetColumn(pspPanel, 1);
            columns.Children.Add(pcPanel);
            columns.Children.Add(pspPanel);
            stack.Children.Add(columns);

            var gameFolderRows = new List<(string Game, TextBox FolderTextBox, string? DetectedFolder)>();

            foreach (string game in AvailableGames)
            {
                bool installed = IsGameInstalled(game);
                string? detectedFolder = GetDetectedInstallFolder(game);
                string effectiveFolder = GetEffectiveInstallFolder(game) ?? string.Empty;

                var rowPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
                var targetPanel = IsPspGame(game) ? pspPanel : pcPanel;

                var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
                headerRow.Children.Add(new Image
                {
                    Width = 48,
                    Height = 36,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0),
                    Source = LoadGameLogo(game)
                });

                var infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                infoPanel.Children.Add(new TextBlock
                {
                    Text = game,
                    FontWeight = FontWeights.SemiBold
                });
                bool isPspGame = IsPspGame(game);
                bool saveDataFound = isPspGame
                    && !string.IsNullOrWhiteSpace(effectiveFolder)
                    && DetectCustomTracksFolderName(game, effectiveFolder) != null;
                bool ppssppFoundWithoutSave = isPspGame
                    && !saveDataFound
                    && !string.IsNullOrWhiteSpace(effectiveFolder);

                string statusText;
                Brush statusForeground;
                if (isPspGame)
                {
                    statusText = saveDataFound ? "✓ Save data found" : "✗ Save data not found";
                    statusForeground = saveDataFound
                        ? Brushes.SeaGreen
                        : ppssppFoundWithoutSave ? Brushes.DarkOrange : Brushes.Gray;
                }
                else
                {
                    statusText = installed ? "✓ Installed" : "✗ Not detected";
                    statusForeground = installed ? Brushes.SeaGreen : Brushes.Gray;
                }

                infoPanel.Children.Add(new TextBlock
                {
                    Text = statusText,
                    Foreground = statusForeground,
                    FontSize = 12
                });
                headerRow.Children.Add(infoPanel);
                rowPanel.Children.Add(headerRow);

                var destinationLabel = new TextBlock
                {
                    Text = "Downloads: " + GetDestinationForInstallFolder(game, effectiveFolder),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brushes.Gray,
                    FontSize = 12,
                    Margin = new Thickness(0, 0, 0, 4)
                };

                var folderRow = new StackPanel { Orientation = Orientation.Horizontal };
                var folderTextBox = new TextBox
                {
                    Text = effectiveFolder,
                    Width = 290,
                    Margin = new Thickness(0, 0, 8, 0),
                    ToolTip = IsPspGame(game)
                        ? "PPSSPP memory stick folder. Leave blank to auto-detect."
                        : "Install folder. Leave blank to auto-detect."
                };
                folderRow.Children.Add(folderTextBox);

                var btnBrowse = new Button { Content = "Browse...", Width = 80 };
                string capturedGame = game;
                btnBrowse.Click += (s, args) =>
                {
                    string currentPath = folderTextBox.Text.Trim().Trim('"');
                    bool isPspGame = IsPspGame(capturedGame);
                    var picker = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = isPspGame
                            ? "Select PPSSPPWindows64.exe (its memory stick folder will be used)"
                            : $"Select the {capturedGame} executable",
                        Filter = "Executable (*.exe)|*.exe",
                        CheckFileExists = true,
                        InitialDirectory = !string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath)
                            ? currentPath
                            : (detectedFolder ?? string.Empty)
                    };
                    if (picker.ShowDialog() == true)
                    {
                        string exeDirectory = Path.GetDirectoryName(picker.FileName) ?? string.Empty;
                        folderTextBox.Text = isPspGame
                            ? ResolveMemStickFromExeDirectory(exeDirectory) ?? exeDirectory
                            : exeDirectory;
                        destinationLabel.Text = "Downloads: " + GetDestinationForInstallFolder(capturedGame, folderTextBox.Text);
                    }
                };
                folderRow.Children.Add(btnBrowse);
                rowPanel.Children.Add(folderRow);
                rowPanel.Children.Add(destinationLabel);
                targetPanel.Children.Add(rowPanel);

                gameFolderRows.Add((game, folderTextBox, detectedFolder));
            }

            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnApply = new Button { Content = "Apply", Width = 80, Margin = new Thickness(0, 10, 10, 0) };
            btnApply.Click += (s, args) =>
            {
                var invalidFolders = new List<string>();
                var newOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var (game, folderTextBox, detectedFolder) in gameFolderRows)
                {
                    string path = folderTextBox.Text.Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(path))
                        continue;

                    if (!Directory.Exists(path))
                    {
                        invalidFolders.Add($"{game}: {path}");
                        continue;
                    }

                    // A path equal to the auto-detected folder needs no override.
                    if (!string.Equals(path, detectedFolder, StringComparison.OrdinalIgnoreCase))
                        newOverrides[game] = path;
                }

                if (invalidFolders.Count > 0)
                {
                    MessageBox.Show(
                        "These install folders don't exist:\n\n" + string.Join("\n", invalidFolders),
                        "Preferences",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                _gameFolderOverrides.Clear();
                foreach (var (game, path) in newOverrides)
                    _gameFolderOverrides[game] = path;

                darkMode = darkModeCheckBox.IsChecked ?? false;
                persistentQueuesEnabled = persistentQueuesCheckBox.IsChecked ?? true;
                SavePreferences();
                ApplyTheme();
                if (persistentQueuesEnabled)
                {
                    LoadPersistentQueues();
                }

                UpdatePersistentQueuesVisibility();
                InitializeGameSelector();
                UpdateStatusBar();
                dialog.Close();
            };
            btnPanel.Children.Add(btnApply);

            var btnClose = new Button { Content = "Close", Width = 80, Margin = new Thickness(0, 10, 0, 0) };
            btnClose.Click += (s, args) => dialog.Close();
            btnPanel.Children.Add(btnClose);

            stack.Children.Add(btnPanel);
            dialog.Content = stack;
            dialog.ShowDialog();
        }

        // ----- Search / pasted links with Enter key support -----
        private const int MaxPlaylistTracks = 500;

        private static bool TryGetYouTubeIdsFromUrl(string text, out string? playlistId, out string? videoId)
        {
            playlistId = null;
            videoId = null;

            bool looksLikeUrl = text.Contains("youtu", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
            if (!looksLikeUrl)
            {
                return false;
            }

            var playlistMatch = Regex.Match(text, @"[?&]list=([A-Za-z0-9_-]+)");
            if (playlistMatch.Success)
            {
                playlistId = playlistMatch.Groups[1].Value;
            }

            var videoMatch = Regex.Match(text, @"(?:[?&]v=|youtu\.be/|/(?:shorts|embed|live)/)([A-Za-z0-9_-]{11})");
            if (videoMatch.Success)
            {
                videoId = videoMatch.Groups[1].Value;
            }

            return !string.IsNullOrEmpty(playlistId) || !string.IsNullOrEmpty(videoId);
        }

        private async void BtnSearch_Click(object sender, RoutedEventArgs e)
        {
            string operation = "Search";
            try
            {
                if (txtSearch.Text == "Search YouTube...")
                    txtSearch.Text = "";

                string query = txtSearch.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(query)) return;

                _results.Clear();

                if (TryGetYouTubeIdsFromUrl(query, out string? playlistId, out string? videoId))
                {
                    if (!string.IsNullOrEmpty(playlistId))
                    {
                        operation = "Playlist load";
                        SbiStatus.Text = "Loading playlist...";

                        string? playlistTitle = null;
                        try
                        {
                            playlistTitle = (await _youtube.Playlists.GetAsync(playlistId)).Title;
                        }
                        catch
                        {
                            // The title is only used for the status text.
                        }

                        int count = 0;
                        bool capped = false;
                        await foreach (var video in _youtube.Playlists.GetVideosAsync(playlistId))
                        {
                            if (count >= MaxPlaylistTracks)
                            {
                                capped = true;
                                break;
                            }

                            _results.Add(new SearchResult
                            {
                                Title = video.Title ?? "",
                                Duration = video.Duration?.ToString() ?? string.Empty,
                                VideoId = video.Id.ToString()
                            });
                            count++;
                        }

                        string prefix = string.IsNullOrWhiteSpace(playlistTitle)
                            ? "Playlist"
                            : $"Playlist \"{playlistTitle}\"";
                        SbiStatus.Text = capped
                            ? $"{prefix}: showing first {count} tracks (limit {MaxPlaylistTracks}) — Ctrl+A, then Add to Queue"
                            : $"{prefix}: loaded {count} track{(count == 1 ? string.Empty : "s")} — Ctrl+A, then Add to Queue";
                        return;
                    }

                    operation = "Video load";
                    SbiStatus.Text = "Loading video from link...";
                    var singleVideo = await _youtube.Videos.GetAsync(videoId!);
                    _results.Add(new SearchResult
                    {
                        Title = singleVideo.Title ?? "",
                        Duration = singleVideo.Duration?.ToString() ?? string.Empty,
                        VideoId = singleVideo.Id.ToString()
                    });
                    SbiStatus.Text = "Loaded 1 video from link";
                    return;
                }

                SbiStatus.Text = "Searching...";

                int searchCount = 0;
                await foreach (var result in _youtube.Search.GetVideosAsync(query))
                {
                    _results.Add(new SearchResult
                    {
                        Title = result.Title ?? "",
                        Duration = result.Duration.ToString(),
                        VideoId = result.Id.ToString()
                    });
                    if (++searchCount >= 20) break;
                }
                SbiStatus.Text = "Found " + _results.Count + " results";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"{operation} error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                SbiStatus.Text = operation == "Search" ? "Search failed" : $"{operation} failed";
            }
        }

        private void TxtSearch_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                BtnSearch_Click(sender, e);
            }
        }

        // ----- Download queue handlers -----
        private void BtnAddToQueue_Click(object sender, RoutedEventArgs e) => AddSelectedSearchResultToQueue();

        private void LstResults_MouseDoubleClick(object sender, MouseButtonEventArgs e) => AddSelectedSearchResultToQueue();

        private void AddSelectedSearchResultToQueue()
        {
            var selectedItems = LstResults.SelectedItems.Cast<SearchResult>()
                .Where(item => !string.IsNullOrWhiteSpace(item.VideoId))
                .ToList();
            if (selectedItems.Count == 0)
            {
                MessageBox.Show("Select one or more search results first, then add them to the queue.", "Download Queue", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int added = 0;
            SearchResult? lastAdded = null;
            foreach (var selected in selectedItems)
            {
                if (_queue.Any(item => item.VideoId == selected.VideoId))
                {
                    continue;
                }

                var queueItem = new SearchResult
                {
                    Title = selected.Title,
                    Duration = selected.Duration,
                    VideoId = selected.VideoId
                };
                _queue.Add(queueItem);
                lastAdded = queueItem;
                added++;
            }

            if (added == 0)
            {
                SbiStatus.Text = "Already in download queue";
                return;
            }

            LstQueue.SelectedItem = lastAdded;
            LstQueue.ScrollIntoView(lastAdded);
            UpdateQueueHeader();
            SbiStatus.Text = added == 1
                ? $"Added to download queue ({_queue.Count})"
                : $"Added {added} tracks to download queue ({_queue.Count})";
        }

        private void BtnRemoveFromQueue_Click(object sender, RoutedEventArgs e)
        {
            var selectedItems = LstQueue.SelectedItems.Cast<SearchResult>().ToList();
            if (selectedItems.Count == 0)
            {
                MessageBox.Show("Select one or more queue entries to remove.", "Download Queue", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            foreach (var item in selectedItems)
                _queue.Remove(item);

            UpdateQueueHeader();
            SbiStatus.Text = $"Removed {selectedItems.Count} item(s) from queue ({_queue.Count} remaining)";
        }

        private void BtnClearQueue_Click(object sender, RoutedEventArgs e)
        {
            if (_queue.Count == 0)
                return;

            _queue.Clear();
            UpdateQueueHeader();
            SbiStatus.Text = "Download queue cleared";
        }

        private void UpdateQueueHeader()
        {
            TxtQueueHeader.Text = $"Download Queue ({_queue.Count})";
        }

        private void BtnMoveQueueUp_Click(object sender, RoutedEventArgs e) => MoveQueueSelection(-1);

        private void BtnMoveQueueDown_Click(object sender, RoutedEventArgs e) => MoveQueueSelection(1);

        private void MoveQueueSelection(int delta)
        {
            var selectedItems = LstQueue.SelectedItems.Cast<SearchResult>().ToList();
            if (selectedItems.Count == 0)
                return;

            var selectedSet = new HashSet<SearchResult>(selectedItems);
            var ordered = _queue.ToList();

            if (delta < 0)
            {
                for (int i = 1; i < ordered.Count; i++)
                {
                    if (!selectedSet.Contains(ordered[i]) || selectedSet.Contains(ordered[i - 1]))
                        continue;
                    (ordered[i - 1], ordered[i]) = (ordered[i], ordered[i - 1]);
                }
            }
            else
            {
                for (int i = ordered.Count - 2; i >= 0; i--)
                {
                    if (!selectedSet.Contains(ordered[i]) || selectedSet.Contains(ordered[i + 1]))
                        continue;
                    (ordered[i + 1], ordered[i]) = (ordered[i], ordered[i + 1]);
                }
            }

            _queue.Clear();
            foreach (var item in ordered)
                _queue.Add(item);

            foreach (var item in selectedItems)
            {
                int index = LstQueue.Items.IndexOf(item);
                LstQueue.SelectedItems.Add(item);
                _ = index;
            }
            UpdateQueueHeader();
        }

        private void BtnDedupeQueue_Click(object sender, RoutedEventArgs e)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new List<SearchResult>();
            foreach (var item in _queue)
            {
                if (string.IsNullOrWhiteSpace(item.VideoId) || !seen.Add(item.VideoId))
                    duplicates.Add(item);
            }

            foreach (var duplicate in duplicates)
                _queue.Remove(duplicate);

            UpdateQueueHeader();
            SbiStatus.Text = duplicates.Count == 0
                ? "No duplicate queue entries found"
                : $"Removed {duplicates.Count} duplicate queue entr{(duplicates.Count == 1 ? "y" : "ies")} ({_queue.Count} remaining)";
        }

        private void BtnRetryFailed_Click(object sender, RoutedEventArgs e)
        {
            var failed = _queue.Where(item => item.Status?.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) == true).ToList();
            if (failed.Count == 0)
            {
                SbiStatus.Text = "No failed downloads to retry";
                return;
            }

            foreach (var item in failed)
            {
                item.Status = "Queued";
                item.Progress = 0;
                item.IsProgressIndeterminate = true;
            }
            UpdateQueueHeader();
            SbiStatus.Text = $"Queued {failed.Count} failed item(s) for download";
            BtnDownload_Click(sender, e);
        }

        private void BtnRevealSelected_Click(object sender, RoutedEventArgs e)
        {
            var selected = LstQueue.SelectedItem as SearchResult;
            if (selected == null)
            {
                MessageBox.Show("Select a completed queue entry first.", "Download Queue", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            RevealOutputFile(selected);
        }

        private void RevealOutputFile(SearchResult item)
        {
            string? outputPath = item.OutputPath;
            if (string.IsNullOrWhiteSpace(outputPath) || !File.Exists(outputPath))
            {
                MessageBox.Show("No downloaded file is recorded for this queue entry yet.", "Download Queue", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{outputPath}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not reveal file:\n" + outputPath + "\n\n" + ex.Message, "Download Queue", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CmbMp3Bitrate_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            bool isMp3Format = RbMP3.IsChecked == true;
            CmbMp3Bitrate.IsEnabled = isMp3Format && !IsPspGame(selectedGame);
        }

        private void RbFormat_Checked(object sender, RoutedEventArgs e)
        {
            if (CmbMp3Bitrate == null)
                return;
            CmbMp3Bitrate.IsEnabled = RbMP3.IsChecked == true && !IsPspGame(selectedGame) && !_isDownloadingQueue;
        }

        // ----- Download handler (download queue) -----
        private async void BtnDownload_Click(object sender, RoutedEventArgs e)
        {
            if (_isDownloadingQueue)
                return;

            var queuedTracks = _queue
                .Where(track => !string.IsNullOrWhiteSpace(track.VideoId)
                    && track.Status != "Completed")
                .ToList();

            if (queuedTracks.Count == 0)
            {
                // Completed entries stay visible for Reveal; only pending
                // entries are downloadable.
                MessageBox.Show("Add at least one search result to the download queue first.", "Download Queue", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!CheckFfmpeg())
            {
                SbiStatus.Text = "FFmpeg is not available";
                return;
            }

            bool isPspGame = IsPspGame(selectedGame);
            string? atracEncoder = null;
            bool atracEncoderIsKaiTool = true;
            if (isPspGame && !TryFindAtracEncoder(out atracEncoder, out atracEncoderIsKaiTool))
            {
                SbiStatus.Text = "ATRAC encoder not found";
                return;
            }

            bool isMp3 = RbMP3.IsChecked == true;
            string extension = isPspGame ? ".gta" : isMp3 ? ".mp3" : ".wav";
            string destinationDirectory = GetUserMusicDirectory(selectedGame);
            var completedTracks = new List<SearchResult>();
            var completedFiles = new List<string>();
            var failures = new List<string>();
            bool cancelled = false;

            _isDownloadingQueue = true;
            _downloadCancellation = new CancellationTokenSource();
            SetQueueControlsEnabled(false);
            BtnCancelDownload.IsEnabled = true;
            Cursor = System.Windows.Input.Cursors.Wait;

            try
            {
                Directory.CreateDirectory(destinationDirectory);

                for (int index = 0; index < queuedTracks.Count; index++)
                {
                    var track = queuedTracks[index];
                    string uniqueId = Guid.NewGuid().ToString("N");
                    string sourceFile = Path.Combine(Path.GetTempPath(), $"yt_{uniqueId}.source");
                    string convertedFile = Path.Combine(Path.GetTempPath(), $"yt_{uniqueId}{extension}");
                    string? wavFile = isPspGame
                        ? Path.Combine(Path.GetTempPath(), $"yt_{uniqueId}.wav")
                        : null;

                    try
                    {
                        track.Status = "Downloading";
                        track.Progress = 0;
                        track.IsProgressIndeterminate = true;
                        // Current queue is archived only when the window closes.

                        SbiStatus.Text = $"Downloading {index + 1}/{queuedTracks.Count}: {track.Title}";
                        var manifest = await _youtube.Videos.Streams.GetManifestAsync(track.VideoId!, _downloadCancellation.Token);
                        var audioStreams = manifest.GetAudioOnlyStreams();
                        if (!audioStreams.Any())
                            throw new InvalidOperationException("No audio-only streams were found for this video.");

                        var bestStream = audioStreams.OrderByDescending(stream => stream.Bitrate).First();
                        var progress = new Progress<double>(value =>
                        {
                            if (track.Status != "Downloading")
                                return;
                            track.IsProgressIndeterminate = false;
                            track.Progress = Math.Clamp(value * 100, 0, 100);
                        });
                        await _youtube.Videos.Streams.DownloadAsync(bestStream, sourceFile, progress, _downloadCancellation.Token);

                        string fileName = isPspGame
                            ? GetNextPspAudioFileName(destinationDirectory)
                            : SanitizeFileName(track.Title) + extension;
                        string destinationFile = GetUniqueFilePath(Path.Combine(destinationDirectory, fileName));

                        track.Status = "Converting";
                        track.Progress = 100;
                        track.IsProgressIndeterminate = true;
                        // Current queue is archived only when the window closes.

                        SbiStatus.Text = $"Converting {index + 1}/{queuedTracks.Count}: {track.Title}";
                        if (isPspGame)
                        {
                            // PSP GTA games read ATRAC3 audio in a WAV/RIFF
                            // container renamed to .gta. FFmpeg produces the
                            // required 44.1 kHz 16-bit stereo WAV first.
                            await RunFfmpegConversionAsync(
                                sourceFile,
                                wavFile!,
                                new[] { "-ar", "44100", "-ac", "2", "-acodec", "pcm_s16le" },
                                null,
                                _downloadCancellation.Token);
                            _downloadCancellation.Token.ThrowIfCancellationRequested();
                            await RunAtracEncodeAsync(wavFile!, convertedFile, atracEncoder!, atracEncoderIsKaiTool, _downloadCancellation.Token);
                        }
                        else
                        {
                            string[] codecArguments = isMp3
                                ? new[] { "-codec:a", "libmp3lame", "-b:a", GetSelectedMp3Bitrate() }
                                : new[] { "-codec:a", "pcm_s16le" };
                            await RunFfmpegConversionAsync(sourceFile, convertedFile, codecArguments, null, _downloadCancellation.Token);
                        }

                        _downloadCancellation.Token.ThrowIfCancellationRequested();
                        File.Move(convertedFile, destinationFile);

                        track.Status = "Completed";
                        track.Progress = 100;
                        track.IsProgressIndeterminate = false;
                        track.OutputPath = destinationFile;
                        completedTracks.Add(track);
                        completedFiles.Add(destinationFile);
                        // Current queue is archived only when the window closes.
                    }
                    catch (OperationCanceledException) when (_downloadCancellation.IsCancellationRequested)
                    {
                        cancelled = true;
                        track.Status = "Queued";
                        track.Progress = 0;
                        track.IsProgressIndeterminate = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        track.Status = "Failed";
                        track.Progress = 0;
                        track.IsProgressIndeterminate = false;
                        failures.Add($"{track.Title}: {ex.Message}");
                        // Current queue is archived only when the window closes.
                    }
                    finally
                    {
                        try { if (File.Exists(sourceFile)) File.Delete(sourceFile); } catch { }
                        try { if (File.Exists(convertedFile)) File.Delete(convertedFile); } catch { }
                        if (wavFile != null)
                        {
                            try { if (File.Exists(wavFile)) File.Delete(wavFile); } catch { }
                        }
                    }
                }

                // Current queue is archived only when the window closes.
                UpdateQueueHeader();
                BtnRetryFailed.IsEnabled = _queue.Any(track => track.Status?.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) == true);

                if (cancelled)
                {
                    SbiStatus.Text = $"Download cancelled ({completedTracks.Count}/{queuedTracks.Count} finished)";
                }
                else if (failures.Count == 0)
                {
                    SbiStatus.Text = queuedTracks.Count == 1
                        ? "Saved to: " + completedFiles[0]
                        : $"Downloaded {completedTracks.Count} tracks to {destinationDirectory}";

                    if (queuedTracks.Count == 1 && !isPspGame)
                        TryPlayPreview(completedFiles[0], null, completedTracks[0].Title, completedTracks[0].VideoId);
                }
                else
                {
                    SbiStatus.Text = $"Downloaded {completedTracks.Count}/{queuedTracks.Count}; {failures.Count} failed";
                    MessageBox.Show(
                        "Some queue items could not be downloaded:\n\n" + string.Join("\n\n", failures),
                        "Download Queue",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            catch (OperationCanceledException) when (_downloadCancellation?.IsCancellationRequested == true)
            {
                cancelled = true;
                SbiStatus.Text = "Download cancelled";
            }
            catch (Exception ex)
            {
                MessageBox.Show("Download error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                SbiStatus.Text = "Download error";
            }
            finally
            {
                _downloadCancellation?.Dispose();
                _downloadCancellation = null;
                _isDownloadingQueue = false;
                SetQueueControlsEnabled(true);
                BtnCancelDownload.IsEnabled = false;
                BtnRetryFailed.IsEnabled = _queue.Any(track => track.Status?.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) == true);
                UpdateQueueHeader();
                Cursor = System.Windows.Input.Cursors.Arrow;
            }
        }

        private void BtnCancelDownload_Click(object sender, RoutedEventArgs e)
        {
            if (_downloadCancellation?.IsCancellationRequested == true)
                return;

            _downloadCancellation?.Cancel();
            SbiStatus.Text = "Cancelling download...";
        }

        private void SetQueueControlsEnabled(bool enabled)
        {
            BtnAddToQueue.IsEnabled = enabled;
            BtnRemoveFromQueue.IsEnabled = enabled;
            BtnClearQueue.IsEnabled = enabled;
            BtnMoveQueueUp.IsEnabled = enabled;
            BtnMoveQueueDown.IsEnabled = enabled;
            BtnDedupeQueue.IsEnabled = enabled;
            BtnDownload.IsEnabled = enabled;
            BtnPlayPreview.IsEnabled = enabled;
            BtnRevealSelected.IsEnabled = enabled;
            RbMP3.IsEnabled = enabled && !IsPspGame(selectedGame);
            RbWAV.IsEnabled = enabled && !IsPspGame(selectedGame);
            CmbMp3Bitrate.IsEnabled = enabled && RbMP3.IsChecked == true && !IsPspGame(selectedGame);
        }

        private string GetSelectedMp3Bitrate()
        {
            string? selected = (CmbMp3Bitrate.SelectedItem as ComboBoxItem)?.Content?.ToString();
            return selected switch
            {
                "128 kbps" => "128k",
                "192 kbps" => "192k",
                _ => "320k"
            };
        }

        private static string SanitizeFileName(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
                return "YouTube Audio";

            char[] invalidChars = Path.GetInvalidFileNameChars();
            char[] sanitized = title.Trim().Select(ch => invalidChars.Contains(ch) ? ' ' : ch).ToArray();
            string compact = string.Join(" ", new string(sanitized).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            return string.IsNullOrWhiteSpace(compact) ? "YouTube Audio" : compact;
        }

        // PSP custom tracks use short sequential names (Audio01.gta, Audio02.gta, ...)
        // so they never overflow the in-game track list like long video titles do.
        private static string GetNextPspAudioFileName(string destinationDirectory)
        {
            for (int number = 1; ; number++)
            {
                string candidate = $"Audio{number:D2}.gta";
                if (!File.Exists(Path.Combine(destinationDirectory, candidate)))
                    return candidate;
            }
        }

        private static string GetUniqueFilePath(string requestedPath)
        {
            if (!File.Exists(requestedPath))
                return requestedPath;

            string directory = Path.GetDirectoryName(requestedPath) ?? string.Empty;
            string fileName = Path.GetFileNameWithoutExtension(requestedPath);
            string extension = Path.GetExtension(requestedPath);

            for (int i = 1; ; i++)
            {
                string candidate = Path.Combine(directory, $"{fileName}_{i}{extension}");
                if (!File.Exists(candidate))
                    return candidate;
            }
        }

        private async System.Threading.Tasks.Task RunFfmpegConversionAsync(string inputFile, string outputFile, string[] codecArguments, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegExecutable ?? "ffmpeg",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(inputFile);
            foreach (string argument in codecArguments)
                startInfo.ArgumentList.Add(argument);
            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add(outputFile);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start FFmpeg.");

            Task<string> standardErrorTask = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout.HasValue)
                linkedCts.CancelAfter(timeout.Value);
            try
            {
                await process.WaitForExitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException) when (timeout.HasValue && cancellationToken.IsCancellationRequested == false)
            {
                try { process.Kill(true); } catch { }
                throw new TimeoutException("FFmpeg timed out while preparing the preview.");
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                throw;
            }

            if (process.ExitCode != 0)
            {
                string error = await standardErrorTask;
                string lastLines = string.Join(
                    Environment.NewLine,
                    error.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).TakeLast(8));
                throw new InvalidOperationException("FFmpeg could not convert the audio." +
                    (string.IsNullOrWhiteSpace(lastLines) ? string.Empty : Environment.NewLine + lastLines));
            }
        }

        private static bool TryFindAtracEncoder(out string? executable, out bool isKaiTool)
        {
            string baseDirectory = AppContext.BaseDirectory;
            string downloadedExecutable = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "M2UT",
                "atrac",
                "atrac3.exe");

            var candidates = new[]
            {
                (Candidate: Path.Combine(baseDirectory, "atrac", "atrac3.exe"), IsKaiTool: true),
                (Candidate: Path.Combine(baseDirectory, "atrac3.exe"), IsKaiTool: true),
                (Candidate: downloadedExecutable, IsKaiTool: true),
                (Candidate: "atrac3", IsKaiTool: true),
                (Candidate: "atracdenc", IsKaiTool: false)
            };

            foreach (var (candidate, candidateIsKaiTool) in candidates)
            {
                if (Path.IsPathRooted(candidate) && !File.Exists(candidate))
                    continue;

                try
                {
                    using var process = Process.Start(new ProcessStartInfo(candidate, "--help")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    });
                    if (process != null)
                    {
                        process.WaitForExit(3000);
                        executable = candidate;
                        isKaiTool = candidateIsKaiTool;
                        return true;
                    }
                }
                catch
                {
                    // Try the next candidate.
                }
            }

            executable = null;
            isKaiTool = true;
            return false;
        }

        private static async System.Threading.Tasks.Task RunAtracEncodeAsync(
            string inputWavFile,
            string outputAt3File,
            string encoderExecutable,
            bool isKaiTool,
            CancellationToken cancellationToken = default)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = encoderExecutable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            if (isKaiTool)
            {
                // kai-h/atrac3: atrac3 -e -br 132 in.wav out.at3 (LP2, 132 kbps)
                startInfo.ArgumentList.Add("-e");
                startInfo.ArgumentList.Add("-br");
                startInfo.ArgumentList.Add("132");
                startInfo.ArgumentList.Add(inputWavFile);
                startInfo.ArgumentList.Add(outputAt3File);
            }
            else
            {
                // dcherednik/atracdenc: atracdenc -e atrac3 --container riff -i in.wav -o out.at3
                startInfo.ArgumentList.Add("-e");
                startInfo.ArgumentList.Add("atrac3");
                startInfo.ArgumentList.Add("--container");
                startInfo.ArgumentList.Add("riff");
                startInfo.ArgumentList.Add("-i");
                startInfo.ArgumentList.Add(inputWavFile);
                startInfo.ArgumentList.Add("-o");
                startInfo.ArgumentList.Add(outputAt3File);
            }

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start the ATRAC encoder.");

            Task<string> standardErrorTask = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                throw;
            }

            if (process.ExitCode != 0)
            {
                string error = await standardErrorTask;
                string lastLines = string.Join(
                    Environment.NewLine,
                    error.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).TakeLast(8));
                throw new InvalidOperationException("ATRAC encoding failed." +
                    (string.IsNullOrWhiteSpace(lastLines) ? string.Empty : Environment.NewLine + lastLines));
            }
        }

        // ----- Preview handler - plays audio from YouTube (requires FFmpeg conversion to MP3) -----
        private async void BtnPlayPreview_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_isPreviewLoading)
                {
                    SbiStatus.Text = "Preview is already loading...";
                    return;
                }

                // Preview remains a single-track action: prefer the selected search
                // result, but allow previewing a selected queue entry as a fallback.
                var selected = LstResults.SelectedItem as SearchResult
                    ?? LstQueue.SelectedItem as SearchResult;
                if (selected == null || string.IsNullOrWhiteSpace(selected.VideoId))
                {
                    MessageBox.Show("Please select a result first.", "Preview", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                if (!CheckFfmpeg())
                {
                    SbiStatus.Text = "FFmpeg is not available";
                    return;
                }

                // Re-pressing Preview while audio is playing restarts cleanly:
                // close the old source first, then use fresh temp filenames.
                StopCurrentPreview();
                int requestId = _previewRequestId;
                _isPreviewLoading = true;

                SbiStatus.Text = "Preparing preview...";
                string uniqueId = Guid.NewGuid().ToString("N");
                string tempMp3File = Path.Combine(Path.GetTempPath(), $"yt_preview_{uniqueId}.mp3");
                _previewSourceFile = null;
                _previewConvertedFile = tempMp3File;
                ShowPreviewPanel(selected.Title ?? "Untitled preview", selected.VideoId, "Preparing first minute...", requestId);

                try
                {
                    var manifest = await _youtube.Videos.Streams.GetManifestAsync(selected.VideoId);
                    var audioStreams = manifest.GetAudioOnlyStreams();
                    if (!audioStreams.Any())
                    {
                        MessageBox.Show("No audio streams available for preview.", "Preview", MessageBoxButton.OK, MessageBoxImage.Information);
                        CleanupPreviewFiles();
                        HidePreviewPanel();
                        return;
                    }

                    var bestStream = audioStreams.First();
                    if (string.IsNullOrWhiteSpace(bestStream.Url))
                        throw new InvalidOperationException("No playable audio stream URL was available for preview.");

                    string streamUrl = bestStream.Url;

                    // Stream only the first minute through FFmpeg. This avoids
                    // downloading the whole track just to preview 30 seconds.
                    SbiStatus.Text = "Preparing first minute...";
                    TxtPreviewStatus.Text = "Preparing first minute...";
                    await RunFfmpegConversionAsync(
                        streamUrl,
                        tempMp3File,
                        new[] { "-t", "60", "-codec:a", "libmp3lame", "-qscale:a", "2" },
                        TimeSpan.FromSeconds(45));
                    if (requestId != _previewRequestId)
                        return;

                    // Play preview from MP3. The shared MediaEnded handler cleans up
                    // these temp files when playback finishes or is replaced.
                    TryPlayPreview(tempMp3File, requestId, selected.Title, selected.VideoId);
                }
                catch (OperationCanceledException)
                {
                    if (requestId == _previewRequestId)
                    {
                        MessageBox.Show("Preview preparation timed out.", "Preview", MessageBoxButton.OK, MessageBoxImage.Information);
                        CleanupPreviewFiles();
                        HidePreviewPanel();
                    }
                    else
                    {
                        DeleteFileQuietly(tempMp3File);
                    }
                }
                catch (Exception ex)
                {
                    if (requestId == _previewRequestId)
                    {
                        MessageBox.Show("Preview error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                        CleanupPreviewFiles();
                        HidePreviewPanel();
                    }
                    else
                    {
                        DeleteFileQuietly(tempMp3File);
                    }
                }
                finally
                {
                    if (requestId == _previewRequestId)
                    {
                        _isPreviewLoading = false;
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Preview error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void MediaPlayer_MediaEnded(object? sender, EventArgs e)
        {
            _previewStopTimer?.Stop();
            _previewStopTimer = null;
            _previewProgressTimer?.Stop();
            _previewProgressTimer = null;
            _isPreviewPlaying = false;
            CleanupPreviewFiles();
            HidePreviewPanel();
            SbiStatus.Text = "Preview finished";
        }

        private void StopCurrentPreview()
        {
            _previewRequestId++;
            _isPreviewPlaying = false;
            _isSeekingPreview = false;
            _isUpdatingPreviewSlider = false;

            _previewStopTimer?.Stop();
            _previewStopTimer = null;
            _previewProgressTimer?.Stop();
            _previewProgressTimer = null;

            try
            {
                _mediaPlayer.Stop();
                _mediaPlayer.Close();
            }
            catch
            {
                // Closing an already-closed player is harmless here.
            }

            CleanupPreviewFiles();
        }

        private void CleanupPreviewFiles()
        {
            DeleteFileQuietly(_previewSourceFile);
            DeleteFileQuietly(_previewConvertedFile);
            _previewSourceFile = null;
            _previewConvertedFile = null;
        }

        private static void DeleteFileQuietly(string? filePath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                    File.Delete(filePath);
            }
            catch
            {
                // Temp-file cleanup should never interrupt playback.
            }
        }

        private void ShowPreviewPanel(string title, string? videoId, string status, int? requestId = null)
        {
            if (PreviewPanel.Visibility != Visibility.Visible)
            {
                _widthBeforePreviewPanel = Width;
                PreviewPanel.Visibility = Visibility.Visible;
                if (Width < 840)
                    Width = 840;
            }

            TxtPreviewTitle.Text = string.IsNullOrWhiteSpace(title) ? "Untitled preview" : title;
            TxtPreviewStatus.Text = status;
            TxtPreviewPosition.Text = "0:00";
            TxtPreviewDuration.Text = "--:--";
            _isUpdatingPreviewSlider = true;
            try
            {
                SliderPreviewPosition.Maximum = 0;
                SliderPreviewPosition.Value = 0;
            }
            finally
            {
                _isUpdatingPreviewSlider = false;
            }
            SliderPreviewPosition.IsEnabled = false;
            BtnPreviewPlayPause.Content = "Play";
            BtnPreviewPlayPause.IsEnabled = false;
            BtnPreviewStop.IsEnabled = false;
            _isPreviewPlaying = false;
            LoadPreviewThumbnail(videoId, requestId);
        }

        private void HidePreviewPanel()
        {
            if (PreviewPanel.Visibility != Visibility.Visible)
                return;

            PreviewPanel.Visibility = Visibility.Collapsed;
            Width = _widthBeforePreviewPanel;

            _isPreviewPlaying = false;
            _isSeekingPreview = false;
            _isUpdatingPreviewSlider = false;
            ImgPreviewThumbnail.Source = null;
            TxtPreviewTitle.Text = "No preview loaded";
            TxtPreviewStatus.Text = string.Empty;
            SliderPreviewPosition.Maximum = 0;
            SliderPreviewPosition.Value = 0;
            SliderPreviewPosition.IsEnabled = false;
            TxtPreviewPosition.Text = "0:00";
            TxtPreviewDuration.Text = "--:--";
            BtnPreviewPlayPause.Content = "Play";
            BtnPreviewPlayPause.IsEnabled = false;
            BtnPreviewStop.IsEnabled = false;
        }

        private void LoadPreviewThumbnail(string? videoId, int? requestId = null)
        {
            ImgPreviewThumbnail.Source = LoadBitmapImageFromPackUri("pack://application:,,,/ico/app/m2ut-ico.ico");
            if (string.IsNullOrWhiteSpace(videoId))
                return;

            try
            {
                var image = new System.Windows.Media.Imaging.BitmapImage();
                image.DownloadCompleted += (s, e) =>
                {
                    if (PreviewPanel.Visibility != Visibility.Visible)
                        return;
                    if (requestId.HasValue && requestId.Value != _previewRequestId)
                        return;
                    ImgPreviewThumbnail.Source = image;
                };
                image.BeginInit();
                image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
                image.UriSource = new Uri($"https://i.ytimg.com/vi/{Uri.EscapeDataString(videoId)}/hqdefault.jpg", UriKind.Absolute);
                image.EndInit();
            }
            catch
            {
                // Keep the app-icon fallback already assigned above.
            }
        }

        private void BtnPreviewPlayPause_Click(object sender, RoutedEventArgs e)
        {
            if (_mediaPlayer.Source == null)
                return;

            try
            {
                if (_isPreviewPlaying)
                {
                    _mediaPlayer.Pause();
                    _isPreviewPlaying = false;
                    _previewProgressTimer?.Stop();
                    _previewStopTimer?.Stop();
                    BtnPreviewPlayPause.Content = "Play";
                    TxtPreviewStatus.Text = "Paused";
                    SbiStatus.Text = "Preview paused";
                }
                else
                {
                    _mediaPlayer.Play();
                    _isPreviewPlaying = true;
                    BtnPreviewPlayPause.Content = "Pause";
                    _previewProgressTimer?.Start();
                    _previewStopTimer?.Start();
                    TxtPreviewStatus.Text = "Playing preview";
                    SbiStatus.Text = "Preview playing...";
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Cannot play audio: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnPreviewStop_Click(object sender, RoutedEventArgs e)
        {
            StopCurrentPreview();
            HidePreviewPanel();
            SbiStatus.Text = "Preview stopped";
        }

        private void SliderPreviewPosition_DragStarted(object sender, DragStartedEventArgs e)
        {
            _isSeekingPreview = true;
        }

        private void SliderPreviewPosition_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            SeekPreviewToSliderPosition();
            _isSeekingPreview = false;
        }

        private void SliderPreviewPosition_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingPreviewSlider || !_isSeekingPreview)
                return;

            SeekPreviewToSliderPosition();
        }

        private void SeekPreviewToSliderPosition()
        {
            try
            {
                if (!_mediaPlayer.NaturalDuration.HasTimeSpan)
                    return;

                double totalSeconds = _mediaPlayer.NaturalDuration.TimeSpan.TotalSeconds;
                double position = Math.Clamp(SliderPreviewPosition.Value, 0, totalSeconds);
                _mediaPlayer.Position = TimeSpan.FromSeconds(position);
                TxtPreviewPosition.Text = FormatPreviewTime(position);
            }
            catch
            {
                // Seeking can fail briefly while the player is opening/closing.
            }
        }

        private void UpdatePreviewProgress(int capturedRequestId)
        {
            if (capturedRequestId != _previewRequestId || !_isPreviewPlaying)
                return;

            try
            {
                if (!_mediaPlayer.NaturalDuration.HasTimeSpan)
                    return;

                double totalSeconds = _mediaPlayer.NaturalDuration.TimeSpan.TotalSeconds;
                if (totalSeconds <= 0)
                    return;

                if (Math.Abs(SliderPreviewPosition.Maximum - totalSeconds) > 0.25)
                    SliderPreviewPosition.Maximum = totalSeconds;

                SliderPreviewPosition.IsEnabled = true;

                if (!_isSeekingPreview)
                {
                    _isUpdatingPreviewSlider = true;
                    try
                    {
                        SliderPreviewPosition.Value = Math.Min(_mediaPlayer.Position.TotalSeconds, totalSeconds);
                    }
                    finally
                    {
                        _isUpdatingPreviewSlider = false;
                    }
                }

                TxtPreviewPosition.Text = FormatPreviewTime(_mediaPlayer.Position.TotalSeconds);
                TxtPreviewDuration.Text = FormatPreviewTime(totalSeconds);
            }
            catch
            {
                // The progress timer should never crash the UI.
            }
        }

        private static string FormatPreviewTime(double totalSeconds)
        {
            if (!double.IsFinite(totalSeconds) || totalSeconds < 0)
                return "--:--";

            var time = TimeSpan.FromSeconds(totalSeconds);
            return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
        }

        private void TryPlayPreview(string filePath, int? requestId = null, string? title = null, string? videoId = null)
        {
            if (requestId.HasValue && requestId.Value != _previewRequestId)
                return;

            if (!File.Exists(filePath))
            {
                if (!requestId.HasValue || requestId.Value == _previewRequestId)
                {
                    HidePreviewPanel();
                    MessageBox.Show("Preview file not found.\n(Download may have failed.)", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return;
            }

            try
            {
                _previewStopTimer?.Stop();
                _previewStopTimer = null;
                _previewProgressTimer?.Stop();
                _previewProgressTimer = null;
                _isPreviewPlaying = false;

                // Close releases the previous file handle before opening the next one.
                _mediaPlayer.Stop();
                _mediaPlayer.Close();

                int capturedRequestId = requestId ?? _previewRequestId;
                ShowPreviewPanel(title ?? Path.GetFileNameWithoutExtension(filePath), videoId, "Playing preview...", capturedRequestId);

                _mediaPlayer.Open(new Uri(filePath));
                _mediaPlayer.Play();
                _isPreviewPlaying = true;

                BtnPreviewPlayPause.Content = "Pause";
                BtnPreviewPlayPause.IsEnabled = true;
                BtnPreviewStop.IsEnabled = true;
                SbiStatus.Text = "Preview playing...";

                _previewProgressTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                _previewProgressTimer.Tick += (s, args) => UpdatePreviewProgress(capturedRequestId);
                _previewProgressTimer.Start();

                _previewStopTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(30)
                };
                _previewStopTimer.Tick += (s, args) =>
                {
                    if (capturedRequestId != _previewRequestId)
                        return;

                    StopCurrentPreview();
                    HidePreviewPanel();
                    SbiStatus.Text = "Preview finished";
                };
                _previewStopTimer.Start();
            }
            catch (Exception ex)
            {
                if (!requestId.HasValue || requestId.Value == _previewRequestId)
                {
                    CleanupPreviewFiles();
                    HidePreviewPanel();
                    MessageBox.Show("Cannot play audio: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        // ----- FFmpeg availability check (deferred) -----
        private bool CheckFfmpeg()
        {
            if (!ffmpegAvailable)
            {
                // Retry while unavailable so running get-ffmpeg-latest.bat
                // while m2UT is open is picked up on the next action.
                ffmpegAvailable = TryFindFfmpeg(out ffmpegExecutable, out ffmpegSource);
                UpdateStatusBar();
            }
            return ffmpegAvailable;
        }

        // ----- Placeholder events -----
        private void TxtSearch_GotFocus(object sender, RoutedEventArgs e)
        {
            if (txtSearch.Text == "Search YouTube...")
            {
                txtSearch.Text = "";
                txtSearch.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
            }
        }

        private void TxtSearch_LostFocus(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(txtSearch.Text))
            {
                txtSearch.Text = "Search YouTube...";
                txtSearch.SetResourceReference(TextElement.ForegroundProperty, "DimTextBrush");
            }
        }

        private void UpdateStatusBar()
        {
            Color statusColor = (selectedGame, darkMode) switch
            {
                ("Grand Theft Auto IV", true) => Color.FromRgb(0xF7, 0xB6, 0x43),
                ("Grand Theft Auto IV", false) => Color.FromRgb(0xF5, 0xA6, 0x23),
                ("Grand Theft Auto: San Andreas", true) => Colors.White,
                ("Grand Theft Auto: San Andreas", false) => Color.FromRgb(0x2B, 0x2B, 0x2B),
                ("Grand Theft Auto III", true) => Color.FromRgb(0x7F, 0xA6, 0xC9),
                ("Grand Theft Auto III", false) => Color.FromRgb(0x34, 0x49, 0x5E),
                ("Grand Theft Auto: Vice City", true) => Color.FromRgb(0xFF, 0x7E, 0xB6),
                ("Grand Theft Auto: Vice City", false) => Color.FromRgb(0xD6, 0x33, 0x84),
                ("Grand Theft Auto: Liberty City Stories", true) => Color.FromRgb(0x8E, 0xB4, 0xD6),
                ("Grand Theft Auto: Liberty City Stories", false) => Color.FromRgb(0x5B, 0x7C, 0x99),
                ("Grand Theft Auto: Vice City Stories", true) => Color.FromRgb(0xFF, 0x7E, 0xB6),
                ("Grand Theft Auto: Vice City Stories", false) => Color.FromRgb(0xE0, 0x4A, 0x9A),
                (_, true) => Color.FromRgb(0x6A, 0xB0, 0xF2),
                _ => Color.FromRgb(0x4A, 0x90, 0xE2)
            };

            SbiStatus.Foreground = new SolidColorBrush(statusColor);
            SbiStatus.Background = Brushes.Transparent;

            if (!ffmpegAvailable)
                SbiStatus.Text = "FFmpeg is not installed";
            else if (ffmpegSource == FfmpegSource.Downloaded)
                SbiStatus.Text = "Ready - using downloaded FFmpeg";
            else if (ffmpegSource == FfmpegSource.Bundled)
                SbiStatus.Text = "Ready - using bundled FFmpeg";
            else
                SbiStatus.Text = "Ready - FFmpeg available";
        }

        // NOTE: InitializeComponent is generated by XAML compiler
    }

    public class SearchResult : System.ComponentModel.INotifyPropertyChanged
    {
        private string? _status;
        private double _progress;
        private bool _isProgressIndeterminate = true;
        private string? _outputPath;

        public string? Title { get; set; }
        public string? Duration { get; set; }
        public string? VideoId { get; set; }

        public string? Status
        {
            get => _status;
            set { _status = value; OnPropertyChanged(nameof(Status)); }
        }

        public double Progress
        {
            get => _progress;
            set { _progress = value; OnPropertyChanged(nameof(Progress)); }
        }

        public bool IsProgressIndeterminate
        {
            get => _isProgressIndeterminate;
            set { _isProgressIndeterminate = value; OnPropertyChanged(nameof(IsProgressIndeterminate)); }
        }

        public string? OutputPath
        {
            get => _outputPath;
            set { _outputPath = value; OnPropertyChanged(nameof(OutputPath)); }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
        }
    }
}
