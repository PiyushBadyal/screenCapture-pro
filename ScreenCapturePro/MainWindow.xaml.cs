
using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ScreenCapturePro;

public partial class MainWindow : Window
{
    private Process? _ffmpeg;
    private readonly DispatcherTimer _timer = new()
    {
        Interval = TimeSpan.FromSeconds(1)
    };

    private DateTime _startedAt;
    private TimeSpan _pausedDuration;
    private DateTime? _pauseStarted;
    private bool _isPaused;
    private string? _currentOutput;
    private string _ffmpegPath = "ffmpeg";
    private readonly StringBuilder _ffmpegError = new();
    private readonly object _ffmpegErrorLock = new();

    public MainWindow()
    {
        InitializeComponent();

        _timer.Tick += (_, _) => UpdateTimer();

        Loaded += async (_, _) => await CheckFfmpegAsync();

        UpdateEstimate();
    }

    private async Task CheckFfmpegAsync()
    {
        try
        {
            var psi = new ProcessStartInfo(_ffmpegPath, "-hide_banner -encoders")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);

            if (p is null)
                throw new InvalidOperationException("Could not launch FFmpeg.");

            var output = await p.StandardOutput.ReadToEndAsync();
            var error = await p.StandardError.ReadToEndAsync();

            await p.WaitForExitAsync();

            var all = output + error;

            var hasAmf = all.Contains(
                "h264_amf",
                StringComparison.OrdinalIgnoreCase);

            EncoderStatus.Text = hasAmf
                ? "Encoder: AMD AMF available"
                : "Encoder: software fallback available";

            if (p.ExitCode != 0)
                EncoderStatus.Text = "Encoder: FFmpeg check failed";
        }
        catch
        {
            EncoderStatus.Text = "Encoder: FFmpeg not found";

            StatusText.Text =
                "Install FFmpeg or place ffmpeg.exe beside the application.";
        }
    }

    private void SourceBox_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (WindowTitleBox is null)
            return;

        var idx = SourceBox.SelectedIndex;

        WindowTitleBox.IsEnabled = idx == 2;

        var regionEnabled = idx == 1;

        RegionXBox.IsEnabled =
            RegionYBox.IsEnabled =
            RegionWBox.IsEnabled =
            RegionHBox.IsEnabled = regionEnabled;
    }

    private void ProfileBox_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (BitrateBox is null || ProfileBox.SelectedIndex < 0)
            return;

        BitrateBox.Text = ProfileBox.SelectedIndex switch
        {
            0 => "2000",
            1 => "4000",
            _ => "8000"
        };

        if (ProfileBox.SelectedIndex == 0)
        {
            ResolutionBox.SelectedIndex = 3;
            FpsBox.SelectedIndex = 1;
        }
        else if (ProfileBox.SelectedIndex == 1)
        {
            ResolutionBox.SelectedIndex = 1;
            FpsBox.SelectedIndex = 2;
        }
        else
        {
            ResolutionBox.SelectedIndex = 1;
            FpsBox.SelectedIndex = 3;
        }

        UpdateEstimate();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpeg is not null)
            return;

        try
        {
            var folder = ResolveOutputFolder();

            Directory.CreateDirectory(folder);

            var ext = FormatBox.SelectedIndex == 1 ? "mkv" : "mp4";

            _currentOutput = Path.Combine(
                folder,
                $"ScreenCapture_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}");

            // Build FFmpeg arguments as individual arguments.
            var args = BuildFfmpegArguments(_currentOutput);

            lock (_ffmpegErrorLock)
            {
                _ffmpegError.Clear();
            }

            // ArgumentList safely handles spaces and special characters.
            var psi = new ProcessStartInfo(_ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                CreateNoWindow = true
            };

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            _ffmpeg = new Process
            {
                StartInfo = psi,
                EnableRaisingEvents = true
            };

            _ffmpeg.ErrorDataReceived += (_, ev) =>
            {
                if (!string.IsNullOrWhiteSpace(ev.Data))
                {
                    lock (_ffmpegErrorLock)
                    {
                        _ffmpegError.AppendLine(ev.Data);
                    }

                    Dispatcher.Invoke(() =>
                    {
                        StatusText.Text =
                            "Recording • " + ShortStatus(ev.Data);
                    });
                }
            };

            if (!_ffmpeg.Start())
                throw new InvalidOperationException("FFmpeg failed to start.");

            _ffmpeg.BeginErrorReadLine();

            _startedAt = DateTime.Now;
            _pausedDuration = TimeSpan.Zero;
            _isPaused = false;

            _timer.Start();

            SetRecordingUi(true);

            StatusText.Text = "Recording";

            await Task.Delay(500);

            if (_ffmpeg.HasExited)
            {
                var code = _ffmpeg.ExitCode;

                CleanupProcess();

                throw new InvalidOperationException(
                    $"FFmpeg exited immediately (code {code}). " +
                    GetFfmpegErrorSummary());
            }
        }
        catch (Exception ex)
        {
            CleanupProcess();

            System.Windows.MessageBox.Show(
                this,
                ex.Message,
                "Could not start recording",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);

            StatusText.Text = "Ready to record";
        }
    }

    private List<string> BuildFfmpegArguments(string output)
    {
        var fps = SelectedNumber(
            FpsBox,
            new[] { 15, 24, 30, 60 },
            30);

        var bitrate = ParseInt(
            BitrateBox.Text,
            4000,
            250,
            100000);

        var codec = CodecBox.SelectedIndex == 1 ? "hevc" : "h264";

        var encoder = codec == "hevc"
            ? "hevc_amf"
            : "h264_amf";

        var useAmf =
            HardwareBox.IsChecked == true &&
            EncoderStatus.Text.Contains("AMF available");

        var videoEncoder = useAmf
            ? encoder
            : (codec == "hevc" ? "libx265" : "libx264");

        var ext = Path.GetExtension(output).ToLowerInvariant();

        var args = new List<string>
        {
            "-hide_banner",
            "-y"
        };

        // Recording source
        if (SourceBox.SelectedIndex == 2)
        {
            var title = WindowTitleBox.Text.Trim();

            if (string.IsNullOrWhiteSpace(title))
            {
                throw new InvalidOperationException(
                    "Enter the exact or partial window title.");
            }

            args.AddRange(new[]
            {
                "-f",
                "gdigrab",
                "-framerate",
                fps.ToString(CultureInfo.InvariantCulture),
                "-i",
                $"title={QuoteArgValue(title)}"
            });
        }
        else if (SourceBox.SelectedIndex == 1)
        {
            int x = ParseInt(RegionXBox.Text, 0, 0, 100000);
            int y = ParseInt(RegionYBox.Text, 0, 0, 100000);
            int w = ParseInt(RegionWBox.Text, 1280, 16, 16384);
            int h = ParseInt(RegionHBox.Text, 720, 16, 16384);

            args.AddRange(new[]
            {
                "-f",
                "gdigrab",
                "-framerate",
                fps.ToString(CultureInfo.InvariantCulture),
                "-offset_x",
                x.ToString(CultureInfo.InvariantCulture),
                "-offset_y",
                y.ToString(CultureInfo.InvariantCulture),
                "-video_size",
                $"{w}x{h}",
                "-i",
                "desktop"
            });
        }
        else
        {
            args.AddRange(new[]
            {
                "-f",
                "gdigrab",
                "-framerate",
                fps.ToString(CultureInfo.InvariantCulture),
                "-i",
                "desktop"
            });
        }

        // Output resolution
        var resolution =
            ResolutionBox.SelectedItem is ComboBoxItem cbi
                ? cbi.Content?.ToString()
                : "1920x1080";

        if (!string.Equals(
                resolution,
                "Source size",
                StringComparison.OrdinalIgnoreCase)
            && resolution?.Contains('x') == true)
        {
            var dimensions = resolution.Replace('x', ':');

            args.AddRange(new[]
            {
                "-vf",
                $"scale={dimensions}:force_original_aspect_ratio=decrease," +
                $"pad={dimensions}:(ow-iw)/2:(oh-ih)/2"
            });
        }

        // Frame rate and video encoder
        args.AddRange(new[]
        {
            "-r",
            fps.ToString(CultureInfo.InvariantCulture),
            "-c:v",
            videoEncoder
        });

        // Encoding settings
        if (useAmf)
        {
            args.AddRange(new[]
            {
                "-usage",
                "transcoding",
                "-quality",
                "balanced",
                "-rc",
                "vbr_peak",
                "-b:v",
                $"{bitrate}k",
                "-maxrate",
                $"{(int)(bitrate * 1.5)}k"
            });
        }
        else if (codec == "h264")
        {
            args.AddRange(new[]
            {
                "-preset",
                "veryfast",
                "-b:v",
                $"{bitrate}k",
                "-maxrate",
                $"{(int)(bitrate * 1.5)}k",
                "-bufsize",
                $"{bitrate * 2}k"
            });
        }
        else
        {
            args.AddRange(new[]
            {
                "-preset",
                "ultrafast",
                "-b:v",
                $"{bitrate}k"
            });
        }

        // Pixel format
        args.AddRange(new[]
        {
            "-pix_fmt",
            "yuv420p"
        });

        // MP4 optimization
        if (ext == ".mp4")
        {
            args.AddRange(new[]
            {
                "-movflags",
                "+faststart"
            });
        }

        // Output file
        args.Add(output);

        return args;
    }

    private static string QuoteArgValue(string s)
    {
        return s.Replace("\"", "");
    }

    private string GetFfmpegErrorSummary()
    {
        lock (_ffmpegErrorLock)
        {
            var lines = _ffmpegError
                .ToString()
                .Split(
                    new[] { "\r\n", "\n" },
                    StringSplitOptions.RemoveEmptyEntries);

            if (lines.Length == 0)
                return "Check the FFmpeg installation and capture settings.";

            var summary = lines.Length <= 8
                ? lines
                : lines.Skip(lines.Length - 8);

            return "FFmpeg reported:\n" + string.Join("\n", summary);
        }
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpeg is null || _ffmpeg.HasExited)
            return;

        try
        {
            if (!_isPaused)
            {
                await SendKeyAsync('p');

                _pauseStarted = DateTime.Now;
                _isPaused = true;

                PauseButton.Content = "Resume";
                StatusText.Text = "Paused";
            }
            else
            {
                await SendKeyAsync('p');

                if (_pauseStarted.HasValue)
                {
                    _pausedDuration +=
                        DateTime.Now - _pauseStarted.Value;
                }

                _pauseStarted = null;
                _isPaused = false;

                PauseButton.Content = "Pause";
                StatusText.Text = "Recording";
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                this,
                ex.Message,
                "Pause/resume failed");
        }
    }

    private Task SendKeyAsync(char key)
    {
        // Pause/resume is not yet implemented.
        return Task.FromException(
            new NotSupportedException(
                "Pause/resume control is being added in the next build. " +
                "Stop recording is available."));
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpeg is null)
            return;

        try
        {
            StatusText.Text = "Finalizing recording…";

            StopButton.IsEnabled = false;

            // Ask FFmpeg to finalize the recording.
            await _ffmpeg.StandardInput.WriteLineAsync("q");

            await _ffmpeg.StandardInput.FlushAsync();

            using var timeout =
                new CancellationTokenSource(TimeSpan.FromSeconds(15));

            try
            {
                await _ffmpeg.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                _ffmpeg.Kill(entireProcessTree: true);
                await _ffmpeg.WaitForExitAsync();
            }

            var path = _currentOutput;

            CleanupProcess();

            SetRecordingUi(false);

            StatusText.Text = File.Exists(path)
                ? $"Saved: {Path.GetFileName(path)}"
                : "Recording stopped";

            if (File.Exists(path))
            {
                var result = System.Windows.MessageBox.Show(
                    this,
                    $"Recording saved:\n{path}\n\nOpen containing folder?",
                    "Recording complete",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Information);

                if (result == MessageBoxResult.Yes)
                {
                    Process.Start(
                        new ProcessStartInfo(
                            "explorer.exe",
                            $"/select,\"{path}\"")
                        {
                            UseShellExecute = true
                        });
                }
            }
        }
        catch (Exception ex)
        {
            CleanupProcess();

            SetRecordingUi(false);

            System.Windows.MessageBox.Show(
                this,
                ex.Message,
                "Stop recording failed");
        }
    }

    private void SetRecordingUi(bool recording)
    {
        StartButton.IsEnabled = !recording;

        PauseButton.IsEnabled = false;

        StopButton.IsEnabled = recording;

        SourceBox.IsEnabled = !recording;
        ResolutionBox.IsEnabled = !recording;
        FpsBox.IsEnabled = !recording;
        ProfileBox.IsEnabled = !recording;
        CodecBox.IsEnabled = !recording;
        BitrateBox.IsEnabled = !recording;
    }

    private void UpdateTimer()
    {
        var elapsed = DateTime.Now - _startedAt - _pausedDuration;

        if (_isPaused && _pauseStarted.HasValue)
        {
            elapsed -= DateTime.Now - _pauseStarted.Value;
        }

        TimerText.Text = elapsed.ToString(@"hh\:mm\:ss");
    }

    private void UpdateEstimate()
    {
        if (EstimateText is null)
            return;

        var bitrate = ParseInt(
            BitrateBox?.Text ?? "4000",
            4000,
            250,
            100000);

        var mbPerMinute =
            (bitrate + 128) * 60d / 8d / 1000d;

        EstimateText.Text =
            $"Estimated size: {mbPerMinute:0} MB / minute";
    }

    private string ResolveOutputFolder()
    {
        var value = OutputFolderBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(value))
            value = @"C:\Users\ADMIN\Videos\ScreenCapture_Pro";

        return Path.IsPathRooted(value)
            ? value
            : Path.Combine(AppContext.BaseDirectory, value);
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog =
            new System.Windows.Forms.FolderBrowserDialog();

        dialog.SelectedPath =
            Directory.Exists(ResolveOutputFolder())
                ? ResolveOutputFolder()
                : Environment.GetFolderPath(
                    Environment.SpecialFolder.MyVideos);

        if (dialog.ShowDialog() ==
            System.Windows.Forms.DialogResult.OK)
        {
            OutputFolderBox.Text = dialog.SelectedPath;
        }
    }

    private static int ParseInt(
        string value,
        int fallback,
        int min,
        int max)
    {
        return int.TryParse(
            value,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var n)
                ? Math.Clamp(n, min, max)
                : fallback;
    }

    private static int SelectedNumber(
        System.Windows.Controls.ComboBox box,
        int[] values,
        int fallback)
    {
        return box.SelectedIndex >= 0 &&
               box.SelectedIndex < values.Length
            ? values[box.SelectedIndex]
            : fallback;
    }

    private static string ShortStatus(string line)
    {
        return line.Length > 90 ? line[^90..] : line;
    }

    private void CleanupProcess()
    {
        try
        {
            _ffmpeg?.Dispose();
        }
        catch
        {
            // Ignore cleanup errors.
        }

        _ffmpeg = null;

        _timer.Stop();

        SetRecordingUi(false);
    }
}
