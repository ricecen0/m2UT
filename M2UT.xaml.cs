using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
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
        private CancellationTokenSource? _previewCancellation;
        private System.Windows.Threading.DispatcherTimer? _previewStopTimer;
        private EventHandler? _previewSeekHandler;
        private string? _previewSourceFile;
        private string? _previewConvertedFile;

        // GTA theme settings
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
                LstResults.ItemsSource = _results;
                LstQueue.ItemsSource = _queue;
                UpdateQueueHeader();
                LoadPreferences();
                InitializePlaceholder();

                // Check FFmpeg at startup - show message if missing
                CheckFfmpegAtStartup();
                UpdateStatusBar();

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

                string savedGame = File.ReadAllText(PreferencesFilePath).Trim();
                if (savedGame == "Grand Theft Auto IV" || savedGame == "Grand Theft Auto V")
                    selectedGame = savedGame;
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

                File.WriteAllText(PreferencesFilePath, selectedGame);
            }
            catch
            {
                // The app remains usable if the preference cannot be written.
            }
        }

        private static string GetUserMusicDirectory(string? game = null)
        {
            string gameFolder = game == "Grand Theft Auto IV" ? "GTA IV" : "GTA V";
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(documents, "Rockstar Games", gameFolder, "User Music");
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
            string fileName = game == "Grand Theft Auto IV" ? "ico-4.jpg" : "ico-5.jpg";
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
                Margin = new Thickness(10)
            };

            var stack = new StackPanel { Margin = new Thickness(20), MaxWidth = 400 };

            var label = new TextBlock { Text = "Game:", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
            stack.Children.Add(label);

            var gameLogo = new Image
            {
                Width = 56,
                Height = 42,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 8),
                Source = LoadGameLogo(selectedGame)
            };

            var gameCombo = new ComboBox
            {
                ItemsSource = new[] { "Grand Theft Auto V", "Grand Theft Auto IV" },
                SelectedItem = selectedGame,
                Width = 230,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 8)
            };

            var gameRow = new Grid { Margin = new Thickness(0, 0, 0, 0) };
            gameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            gameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(gameLogo, 0);
            Grid.SetColumn(gameCombo, 1);
            gameRow.Children.Add(gameLogo);
            gameRow.Children.Add(gameCombo);
            stack.Children.Add(gameRow);

            var destinationText = new TextBlock
            {
                Text = "Downloads will be saved to: " + GetUserMusicDirectory(selectedGame),
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 15)
            };
            gameCombo.SelectionChanged += (s, args) =>
            {
                string selected = gameCombo.SelectedItem as string ?? "Grand Theft Auto V";
                gameLogo.Source = LoadGameLogo(selected);
                destinationText.Text = "Downloads will be saved to: " + GetUserMusicDirectory(selected);
            };
            stack.Children.Add(destinationText);

            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnApply = new Button { Content = "Apply", Width = 80, Margin = new Thickness(0, 10, 10, 0) };
            btnApply.Click += (s, args) =>
            {
                selectedGame = gameCombo.SelectedItem as string ?? "Grand Theft Auto V";
                SavePreferences();
                UpdateStatusBar();
                dialog.Close();
            };
            btnPanel.Children.Add(btnApply);

            var btnCancel = new Button { Content = "Cancel", Width = 80, Margin = new Thickness(0, 10, 0, 0) };
            btnCancel.Click += (s, args) => dialog.Close();
            btnPanel.Children.Add(btnCancel);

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
                        TryPlayPreview(completedFiles[0]);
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

        private async System.Threading.Tasks.Task RunFfmpegConversionAsync(string inputFile, string outputFile, string[] codecArguments)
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
            await process.WaitForExitAsync();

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

                SbiStatus.Text = "Downloading preview...";
                string uniqueId = Guid.NewGuid().ToString("N");
                string tempPreviewFile = Path.Combine(Path.GetTempPath(), $"yt_preview_{uniqueId}.webm");
                string tempMp3File = Path.Combine(Path.GetTempPath(), $"yt_preview_{uniqueId}.mp3");
                _previewSourceFile = tempPreviewFile;
                _previewConvertedFile = tempMp3File;
                _previewCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));

                try
                {
                    var manifest = await _youtube.Videos.Streams.GetManifestAsync(selected.VideoId);
                    var audioStreams = manifest.GetAudioOnlyStreams();
                    if (!audioStreams.Any())
                    {
                        MessageBox.Show("No audio streams available for preview.", "Preview", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }

                    var bestStream = audioStreams.First();

                    // Download with 15-second timeout max
                    SbiStatus.Text = "Downloading preview audio...";
                    await _youtube.Videos.Streams.DownloadAsync(bestStream, tempPreviewFile, null, _previewCancellation.Token);
                    if (requestId != _previewRequestId)
                        return;

                    // Convert to MP3 using FFmpeg so it actually plays in MediaPlayer
                    SbiStatus.Text = "Converting preview to MP3...";
                    await RunFfmpegConversionAsync(
                        tempPreviewFile,
                        tempMp3File,
                        new[] { "-codec:a", "libmp3lame", "-qscale:a", "2" });
                    if (requestId != _previewRequestId)
                        return;

                    // Play preview from MP3. The shared MediaEnded handler cleans up
                    // these temp files when playback finishes or is replaced.
                    TryPlayPreview(tempMp3File, requestId);
                }
                catch (OperationCanceledException)
                {
                    if (requestId == _previewRequestId)
                    {
                        MessageBox.Show("Preview download timed out after 15 seconds.", "Preview", MessageBoxButton.OK, MessageBoxImage.Information);
                        CleanupPreviewFiles();
                    }
                    else
                    {
                        DeleteFileQuietly(tempPreviewFile);
                        DeleteFileQuietly(tempMp3File);
                    }
                }
                catch (Exception ex)
                {
                    if (requestId == _previewRequestId)
                    {
                        MessageBox.Show("Preview error: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                        CleanupPreviewFiles();
                    }
                    else
                    {
                        DeleteFileQuietly(tempPreviewFile);
                        DeleteFileQuietly(tempMp3File);
                    }
                }
                finally
                {
                    if (requestId == _previewRequestId)
                    {
                        _isPreviewLoading = false;
                        _previewCancellation?.Dispose();
                        _previewCancellation = null;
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
            CleanupPreviewFiles();
            SbiStatus.Text = "Preview finished";
        }

        private void StopCurrentPreview()
        {
            _previewRequestId++;
            _previewCancellation?.Cancel();

            _previewStopTimer?.Stop();
            _previewStopTimer = null;

            if (_previewSeekHandler != null)
            {
                _mediaPlayer.MediaOpened -= _previewSeekHandler;
                _previewSeekHandler = null;
            }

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

        private void TryPlayPreview(string filePath, int? requestId = null)
        {
            if (requestId.HasValue && requestId.Value != _previewRequestId)
                return;

            if (!File.Exists(filePath))
            {
                if (!requestId.HasValue || requestId.Value == _previewRequestId)
                {
                    MessageBox.Show("Preview file not found.\n(Download may have failed.)", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return;
            }

            try
            {
                _previewStopTimer?.Stop();
                _previewStopTimer = null;

                if (_previewSeekHandler != null)
                {
                    _mediaPlayer.MediaOpened -= _previewSeekHandler;
                    _previewSeekHandler = null;
                }

                // Close releases the previous file handle before opening the next one.
                _mediaPlayer.Stop();
                _mediaPlayer.Close();

                int capturedRequestId = requestId ?? _previewRequestId;
                _previewSeekHandler = (s, args) =>
                {
                    if (_previewSeekHandler != null)
                        _mediaPlayer.MediaOpened -= _previewSeekHandler;
                    _previewSeekHandler = null;

                    if (capturedRequestId != _previewRequestId)
                        return;

                    if (_mediaPlayer.NaturalDuration.HasTimeSpan)
                    {
                        double totalSeconds = _mediaPlayer.NaturalDuration.TimeSpan.TotalSeconds;
                        double previewPosition = totalSeconds > 60
                            ? totalSeconds * 0.3
                            : Math.Min(30, totalSeconds * 0.5);
                        if (previewPosition > 0 && previewPosition < totalSeconds)
                            _mediaPlayer.Position = TimeSpan.FromSeconds(previewPosition);
                    }
                };
                _mediaPlayer.MediaOpened += _previewSeekHandler;

                _mediaPlayer.Open(new Uri(filePath));
                _mediaPlayer.Play();

                SbiStatus.Text = "Preview playing...";

                _previewStopTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(30)
                };
                _previewStopTimer.Tick += (s, args) =>
                {
                    if (capturedRequestId != _previewRequestId)
                        return;

                    StopCurrentPreview();
                    SbiStatus.Text = "Preview finished";
                };
                _previewStopTimer.Start();
            }
            catch (Exception ex)
            {
                if (!requestId.HasValue || requestId.Value == _previewRequestId)
                {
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
            Color statusColor = selectedGame == "Grand Theft Auto V"
                ? Color.FromRgb(0x4A, 0x90, 0xE2)   // GTA V blue
                : Color.FromRgb(0xF5, 0xA6, 0x23);  // GTA IV orange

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