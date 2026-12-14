using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using YoutubeExplode;
using YoutubeExplode.Search;

namespace M2UT
{
    public partial class MainWindow : Window
    {
        private readonly MediaPlayer _mediaPlayer = new MediaPlayer();
        private ObservableCollection<SearchResult> _results = new ObservableCollection<SearchResult>();
        private ObservableCollection<SearchResult> _queue = new ObservableCollection<SearchResult>();
        private readonly YoutubeClient _youtube = new YoutubeClient();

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
        private const int CurrentVersionNumber = 125;
        private readonly Dictionary<string, string> _gameFolderOverrides = new(StringComparer.OrdinalIgnoreCase);
        private const string LatestReleaseApiUrl = "https://api.github.com/repos/ricecen0/m2UT/releases/latest";
        private static readonly string[] AvailableGames =
        {
            "Grand Theft Auto V",
            "Grand Theft Auto IV",
            "Grand Theft Auto: San Andreas",
            "Grand Theft Auto III",
            "Grand Theft Auto: Vice City"
        };
        private static readonly HttpClient UpdateHttpClient = CreateUpdateHttpClient();
        private bool _isCheckingForUpdates;
        private string selectedGame = "Grand Theft Auto V";
        private static readonly string PreferencesFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "M2UT",
            "preferences.txt");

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
                UpdateQueueHeader();
                LoadPreferences();
                InitializeGameSelector();
                InitializePlaceholder();

                // Check FFmpeg at startup - show message if missing
                CheckFfmpegAtStartup();
                UpdateStatusBar();
                _ = CheckForUpdatesAsync(manual: false);

            }
            catch (Exception ex)
            {
                MessageBox.Show("Startup error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                Application.Current.Shutdown();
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

                var lines = new List<string> { selectedGame };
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
            foreach (string game in AvailableGames)
            {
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
                _ => ("Grand Theft Auto V", "Grand Theft Auto V")
            };
        }

        private static string? GetDetectedInstallFolder(string game)
        {
            var (folderName, keyword) = GetInstallInfo(game);
            return GetGameInstallCandidates(folderName, keyword).FirstOrDefault(Directory.Exists);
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
                    txtSearch.Foreground = Brushes.Gray;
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
                Margin = new Thickness(10),
                Background = Brushes.White,
                Foreground = Brushes.Black
            };

            var stack = new StackPanel
            {
                Margin = new Thickness(24),
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var avatarBorder = new Border
            {
                Width = 128,
                Height = 128,
                CornerRadius = new CornerRadius(64),
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 14),
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(1)
            };

            var avatar = new Image
            {
                Width = 128,
                Height = 128,
                Stretch = Stretch.UniformToFill,
                Clip = new EllipseGeometry(new Rect(0, 0, 128, 128)),
                Source = LoadAboutImage()
            };
            avatarBorder.Child = avatar;
            stack.Children.Add(avatarBorder);

            stack.Children.Add(new TextBlock
            {
                Text = "Made by Ryzen / ricecen with <3",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var linkText = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 16)
            };
            var link = new Hyperlink(new Run("https://github.com/ricecen0/"))
            {
                NavigateUri = new Uri("https://github.com/ricecen0/"),
                Foreground = Brushes.Blue,
                TextDecorations = TextDecorations.Underline
            };
            link.RequestNavigate += (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
                e.Handled = true;
            };
            linkText.Inlines.Add(link);
            stack.Children.Add(linkText);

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
                "Grand Theft Auto IV" => "ico-4.jpg",
                "Grand Theft Auto: San Andreas" => "ico-sa.jpg",
                "Grand Theft Auto III" => "ico-3.jpg",
                "Grand Theft Auto: Vice City" => "ico-vc.jpg",
                _ => "ico-5.jpg"
            };
            return LoadBitmapImageFromPackUri($"pack://application:,,,/ico/games/{fileName}");
        }

        private static System.Windows.Media.Imaging.BitmapImage? LoadAboutImage()
        {
            return LoadBitmapImageFromPackUri("pack://application:,,,/ico/about/ico.me.png");
        }

        private static System.Windows.Media.Imaging.BitmapImage? LoadBitmapImageFromPackUri(string packUri)
        {
            try
            {
                var image = new System.Windows.Media.Imaging.BitmapImage();
                image.BeginInit();
                image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(packUri, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                return null;
            }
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
                Margin = new Thickness(10),
                Background = Brushes.White,
                Foreground = Brushes.Black
            };

            var stack = new StackPanel { Margin = new Thickness(20), MaxWidth = 440 };

            var label = new TextBlock { Text = "Game install folders:", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
            stack.Children.Add(label);

            var introText = new TextBlock
            {
                Text = "Leave a folder blank to auto-detect it. Selecting a game executable below marks that game as installed.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 14)
            };
            stack.Children.Add(introText);

            var gameFolderRows = new List<(string Game, TextBox FolderTextBox, string? DetectedFolder)>();

            foreach (string game in AvailableGames)
            {
                bool installed = IsGameInstalled(game);
                string? detectedFolder = GetDetectedInstallFolder(game);
                string effectiveFolder = GetEffectiveInstallFolder(game) ?? string.Empty;

                var rowPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };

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
                infoPanel.Children.Add(new TextBlock
                {
                    Text = installed ? "✓ Installed" : "✗ Not detected",
                    Foreground = installed ? Brushes.SeaGreen : Brushes.Gray,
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
                    Width = 310,
                    Margin = new Thickness(0, 0, 8, 0),
                    ToolTip = "Install folder. Leave blank to auto-detect."
                };
                folderRow.Children.Add(folderTextBox);

                var btnBrowse = new Button { Content = "Browse...", Width = 80 };
                string capturedGame = game;
                btnBrowse.Click += (s, args) =>
                {
                    string currentPath = folderTextBox.Text.Trim().Trim('"');
                    var picker = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = $"Select the {capturedGame} executable",
                        Filter = "Game executable (*.exe)|*.exe",
                        CheckFileExists = true,
                        InitialDirectory = !string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath)
                            ? currentPath
                            : (detectedFolder ?? string.Empty)
                    };
                    if (picker.ShowDialog() == true)
                    {
                        folderTextBox.Text = Path.GetDirectoryName(picker.FileName) ?? string.Empty;
                        destinationLabel.Text = "Downloads: " + GetDestinationForInstallFolder(capturedGame, folderTextBox.Text);
                    }
                };
                folderRow.Children.Add(btnBrowse);
                rowPanel.Children.Add(folderRow);
                rowPanel.Children.Add(destinationLabel);
                stack.Children.Add(rowPanel);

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

                SavePreferences();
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

        // ----- Search with Enter key support -----
        private async void BtnSearch_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (txtSearch.Text == "Search YouTube...")
                    txtSearch.Text = "";

                string query = txtSearch.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(query)) return;

                _results.Clear();
                SbiStatus.Text = "Searching...";

                int count = 0;
                await foreach (var result in _youtube.Search.GetVideosAsync(query))
                {
                    _results.Add(new SearchResult
                    {
                        Title = result.Title ?? "",
                        Duration = result.Duration.ToString(),
                        VideoId = result.Id.ToString()
                    });
                    if (++count >= 20) break;
                }
                SbiStatus.Text = "Found " + _results.Count + " results";
            }
            catch (Exception ex)
            {
                MessageBox.Show("Search error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                SbiStatus.Text = "Search failed";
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
            var selected = LstResults.SelectedItem as SearchResult;
            if (selected == null || string.IsNullOrWhiteSpace(selected.VideoId))
            {
                MessageBox.Show("Select a search result first, then add it to the queue.", "Download Queue", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (_queue.Any(item => item.VideoId == selected.VideoId))
            {
                SbiStatus.Text = "Already in download queue";
                return;
            }

            var queueItem = new SearchResult
            {
                Title = selected.Title,
                Duration = selected.Duration,
                VideoId = selected.VideoId
            };
            _queue.Add(queueItem);
            LstQueue.SelectedItem = queueItem;
            LstQueue.ScrollIntoView(queueItem);
            UpdateQueueHeader();
            SbiStatus.Text = $"Added to download queue ({_queue.Count})";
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

        // ----- Download handler (download queue) -----
        private async void BtnDownload_Click(object sender, RoutedEventArgs e)
        {
            var queuedTracks = _queue
                .Where(track => !string.IsNullOrWhiteSpace(track.VideoId))
                .ToList();

            if (queuedTracks.Count == 0)
            {
                MessageBox.Show("Add at least one search result to the download queue first.", "Download Queue", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!CheckFfmpeg())
            {
                SbiStatus.Text = "FFmpeg is not available";
                return;
            }

            bool isMp3 = RbMP3.IsChecked == true;
            string extension = isMp3 ? ".mp3" : ".wav";
            string destinationDirectory = GetUserMusicDirectory(selectedGame);
            var completedTracks = new List<SearchResult>();
            var completedFiles = new List<string>();
            var failures = new List<string>();

            BtnAddToQueue.IsEnabled = false;
            BtnRemoveFromQueue.IsEnabled = false;
            BtnClearQueue.IsEnabled = false;
            BtnDownload.IsEnabled = false;
            BtnPlayPreview.IsEnabled = false;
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

                    try
                    {
                        SbiStatus.Text = $"Downloading {index + 1}/{queuedTracks.Count}: {track.Title}";
                        var manifest = await _youtube.Videos.Streams.GetManifestAsync(track.VideoId!);
                        var audioStreams = manifest.GetAudioOnlyStreams();
                        if (!audioStreams.Any())
                            throw new InvalidOperationException("No audio-only streams were found for this video.");

                        var bestStream = audioStreams.First();
                        await _youtube.Videos.Streams.DownloadAsync(bestStream, sourceFile);

                        string fileName = SanitizeFileName(track.Title) + extension;
                        string destinationFile = GetUniqueFilePath(Path.Combine(destinationDirectory, fileName));

                        SbiStatus.Text = $"Converting {index + 1}/{queuedTracks.Count}: {track.Title}";
                        await RunFfmpegConversionAsync(
                            sourceFile,
                            convertedFile,
                            isMp3 ? new[] { "-codec:a", "libmp3lame", "-qscale:a", "2" } : new[] { "-codec:a", "pcm_s16le" });

                        File.Move(convertedFile, destinationFile);
                        completedTracks.Add(track);
                        completedFiles.Add(destinationFile);
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{track.Title}: {ex.Message}");
                    }
                    finally
                    {
                        try { if (File.Exists(sourceFile)) File.Delete(sourceFile); } catch { }
                        try { if (File.Exists(convertedFile)) File.Delete(convertedFile); } catch { }
                    }
                }

                foreach (var completedTrack in completedTracks)
                    _queue.Remove(completedTrack);
                UpdateQueueHeader();

                if (failures.Count == 0)
                {
                    SbiStatus.Text = queuedTracks.Count == 1
                        ? "Saved to: " + completedFiles[0]
                        : $"Downloaded {completedTracks.Count} tracks to {destinationDirectory}";

                    if (queuedTracks.Count == 1)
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
            catch (Exception ex)
            {
                MessageBox.Show("Download error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                SbiStatus.Text = "Download error";
            }
            finally
            {
                BtnAddToQueue.IsEnabled = true;
                BtnRemoveFromQueue.IsEnabled = true;
                BtnClearQueue.IsEnabled = true;
                BtnDownload.IsEnabled = true;
                BtnPlayPreview.IsEnabled = true;
                Cursor = System.Windows.Input.Cursors.Arrow;
            }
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

        private async System.Threading.Tasks.Task RunFfmpegConversionAsync(string inputFile, string outputFile, string[] codecArguments, TimeSpan? timeout = null)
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

            if (timeout.HasValue)
            {
                using var timeoutCts = new CancellationTokenSource(timeout.Value);
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch { }
                    throw new TimeoutException("FFmpeg timed out while preparing the preview.");
                }
            }
            else
            {
                await process.WaitForExitAsync();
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

                    // Stream only the first minute through FFmpeg. This avoids
                    // downloading the whole track just to preview 30 seconds.
                    SbiStatus.Text = "Preparing first minute...";
                    TxtPreviewStatus.Text = "Preparing first minute...";
                    await RunFfmpegConversionAsync(
                        bestStream.Url,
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
                txtSearch.Foreground = Brushes.Black;
            }
        }

        private void TxtSearch_LostFocus(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(txtSearch.Text))
            {
                txtSearch.Text = "Search YouTube...";
                txtSearch.Foreground = Brushes.Gray;
            }
        }

        private void UpdateStatusBar()
        {
            Color statusColor = selectedGame switch
            {
                "Grand Theft Auto IV" => Color.FromRgb(0xF5, 0xA6, 0x23),             // GTA IV orange
                "Grand Theft Auto: San Andreas" => Color.FromRgb(0x2B, 0x2B, 0x2B), // GTA SA black/white logo
                "Grand Theft Auto III" => Color.FromRgb(0x34, 0x49, 0x5E),          // GTA III slate
                "Grand Theft Auto: Vice City" => Color.FromRgb(0xD6, 0x33, 0x84),    // Vice City pink
                _ => Color.FromRgb(0x4A, 0x90, 0xE2)                                   // GTA V blue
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

    public class SearchResult { public string? Title { get; set; } public string? Duration { get; set; } public string? VideoId { get; set; } }
}