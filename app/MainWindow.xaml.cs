using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DshLights;

/// <summary>
/// One always-on-top capsule at the top of the screen: one light per DSH Session.
/// The Host plugin pushes whole snapshots here; this window only renders them.
/// </summary>
public partial class MainWindow : Window
{
    // ---------------------------------------------------------------- tuning
    private static readonly int Port =
        int.TryParse(Environment.GetEnvironmentVariable("DSH_LIGHTS_PORT"), out var configuredPort)
            ? configuredPort
            : 17800;
    private const double Scale = 1.0;
    private const int DoneGreenHold = 0;      // reserved; done stays green
    private const int MaxLights = 8;

    private static readonly double FontMain = Math.Round(13 * Scale);
    private static readonly double FontBrand = Math.Round(11 * Scale);
    private static readonly double DotSize = Math.Round(17 * Scale);
    private static readonly double PadH = Math.Round(16 * Scale);
    private static readonly double PadV = Math.Round(9 * Scale);
    private static readonly double Radius = Math.Round(22 * Scale);
    private static readonly double Gap = Math.Round(16 * Scale);
    private static readonly double LabelGap = Math.Round(8 * Scale);
    private static readonly double BrandGap = Math.Round(14 * Scale);
    private static readonly int TitleChars = (int)Math.Round(16 / Math.Max(Scale, 0.5));
    /// <summary>How long an already-opened row lingers grey before it leaves.</summary>
    private static readonly long AckHideMs = 10 * 60 * 1000;

    private static readonly long HostStaleMs =
        long.TryParse(Environment.GetEnvironmentVariable("DSH_LIGHTS_STALE_MS"), out var configuredStaleMs)
            ? configuredStaleMs
            : 30_000;

    /// <summary>Lanes that stay on screen however long ago they were clicked.</summary>
    private const int AlwaysVisible = 3;

    /// <summary>An idle lane beyond the newest few leaves after this much quiet.</summary>
    private static readonly long QuietRetentionMs = 30 * 60 * 1000;

    // ----------------------------------------------------------------- state
    private sealed class SessionInfo
    {
        public string Id = "";
        public string Title = "";
        public string State = "idle";
        public long Since;
        /// <summary>Arrival order, so a lane never moves once it is on screen.</summary>
        public long FirstSeen;
    }

    private sealed record PendingOpen(string SessionId, string RequestId);

    private readonly Dictionary<string, SessionInfo> _sessions = new();
    /// <summary>One acknowledgement: what was seen, and when it was seen.</summary>
    private readonly record struct Ack(string Key, long AtMs);

    private readonly Dictionary<string, Ack> _acked = new();
    private readonly Dictionary<string, string> _lastStates = new();
    private readonly Dictionary<string, SolidColorBrush> _brushes = new();
    private long _nextSeen;
    private bool _soundEnabled;
    private DateTime _lastSoundAt = DateTime.MinValue;
    private string _doneSoundId = DoneSound.DefaultId;
    private string? _doneSoundPath;
    private string _lastSoundPlayed = "";
    private readonly Dictionary<string, MenuItem> _doneSoundChoiceItems = new();
    private MenuItem? _customDoneSoundItem;
    private static MediaPlayer? _mediaPlayer;
    private bool _updateCheckEnabled;
    /// <summary>True when the DSH plugin started this process and owns updates.</summary>
    private bool _managed;
    private MenuItem? _checkItem;
    private string? _latestTag;
    private string? _releaseUrl;
    private string _updateSummary = "unchecked";
    private PendingOpen? _pending;
    private readonly Queue<PendingOpen> _pendingQueue = new();
    private PendingOpen? _deliveredPending;
    private string _lastAck = "";
    private DateTime _lastPush = DateTime.MinValue;
    private string _signature = "";
    private IntPtr _dshHwnd = IntPtr.Zero;
    private double _lastLeft = double.NaN;
    private bool _hovered;
    private double _opacityTarget = -1;
    /// <summary>Set once the human drags the strip; auto-centering then stops.</summary>
    private bool _pinned;
    private int _clicks;
    private string _focusTrace = "";
    private IntPtr _selfHandle;
    private DispatcherTimer? _foregroundCheckTimer;
    private NotificationStateStore _notificationStore = null!;
    private readonly HashSet<string> _unreadIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionInfo> _unreadLanes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _openingKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _openingUnreadKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _openingRequestIds = new(StringComparer.Ordinal);
    private bool _hostStale;

    private readonly TcpListener? _listener;
    private readonly DispatcherTimer _timer;

    public MainWindow()
    {
        InitializeComponent();

        Shell.CornerRadius = new CornerRadius(Radius);
        Shell.Padding = new Thickness(PadH, PadV, PadH, PadV);
        BrandBox.Margin = new Thickness(4, 0, BrandGap, 0);
        Brand.FontSize = FontBrand;
        Brand.Margin = new Thickness(Math.Round(7 * Scale), 0, 0, 0);
        Hint.FontSize = FontMain;

        LoadWhale();
        _notificationStore = new NotificationStateStore(StateDir);
        RestoreNotifications();

        try
        {
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
        }
        catch (Exception error)
        {
            MessageBox.Show(
                $"DSH Lights could not listen on 127.0.0.1:{Port}.\n\n{error.Message}",
                "DSH Lights");
            Application.Current.Shutdown(1);
            _listener = null;
        }

        if (_listener is not null)
        {
            var server = new Thread(ServeLoop) { IsBackground = true, Name = "dsh-lights-http" };
            server.Start();
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        _timer.Tick += (_, _) =>
        {
            RefreshDshHandle();
            Tick();
        };
        _timer.Start();

        Loaded += async (_, _) =>
        {
            Place();
            // Render once up front: with no Host ever connected no snapshot
            // arrives, so this is the only chance to say "no data" instead of
            // leaving whatever placeholder the XAML carries.
            Rebuild();
            UnpinDshIfTopmost();

            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--update", StringComparison.OrdinalIgnoreCase)))
            {
                await Task.Delay(500);
                await SilentUpdateAsync();
                return;
            }

            if (!_updateCheckEnabled) return;
            if (LoadLastAutomaticCheck() == DateTime.Today)
            {
                LogFocus("update: already checked today");
                return;
            }

            await Task.Delay(3000);
            await CheckForUpdatesAsync(manual: false);
        };
        _soundEnabled = LoadSound();
        (_doneSoundId, _doneSoundPath) = DoneSound.Load();
        // Launched by the DSH plugin: that half owns the binary and its updates,
        // so a self-update here would fork the installation into two copies.
        _managed = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--managed", StringComparison.OrdinalIgnoreCase));
        _updateCheckEnabled = !_managed && LoadUpdateCheck();
        RestorePosition();
        ContextMenu = BuildMenu();

        // Open the menu explicitly: on an activatable topmost window the first
        // right-click is spent activating the window, so the implicit
        // ContextMenuOpening path swallows it.
        MouseRightButtonUp += (_, args) =>
        {
            args.Handled = true;
            if (ContextMenu is null) return;
            ContextMenu.PlacementTarget = this;
            ContextMenu.IsOpen = true;
        };
        MouseEnter += (_, _) => { _hovered = true; ApplyOpacity(); };
        MouseLeave += (_, _) => { _hovered = false; ApplyOpacity(); };
        SourceInitialized += (_, _) => HardenChrome();

        // The whale + DSH block is the drag handle. Lights keep their click
        // action, so the handle has to be its own region. The cursor stays the
        // normal arrow on purpose: a move cursor here made the strip feel like a
        // window frame instead of a status bar.
        BrandBox.MouseLeftButtonDown += (_, args) =>
        {
            args.Handled = true;
            try { DragMove(); } catch { /* button released mid-drag */ }
            _pinned = true;
            SavePosition();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            try { _listener?.Stop(); } catch { /* shutting down */ }
        };
    }

    /// <summary>
    /// One distinct cue per meaningful transition. The tones are synthesised
    /// instead of delegated to MessageBeep on purpose: system sound schemes
    /// frequently map several events to the same WAV, and "finished" sounding
    /// exactly like "needs your decision" defeats the point. The finished cue
    /// is selectable; waiting and error keep their fixed Windows cues.
    /// </summary>
    private void ConsiderSound(string previous, string current)
    {
        if (!_soundEnabled) return;

        if (current == "done" && previous is "running" or "waiting")
        {
            if (!ClaimSoundSlot(previous, current)) return;
            PlayDoneSoundCore(preview: false);
            return;
        }

        string? file;
        (int Frequency, int Milliseconds)[] fallback;
        var gain = 1.0;

        switch (current)
        {
            case "waiting":
                // Windows "Exclamation": a restrained two-tone nudge.
                file = MediaPath("Windows Exclamation.wav");
                fallback = [(660, 90), (990, 110)];
                break;
            case "error":
                // "Critical Stop": the shortest cue Windows ships that still
                // sounds like something went wrong.
                file = MediaPath("Windows Critical Stop.wav");
                fallback = [(520, 90), (392, 90), (294, 120)];
                break;
            default:
                return;
        }

        // Trimmed or non-standard Windows: fall back to the synthesised cue.
        if (!System.IO.File.Exists(file)) file = null;

        if (!ClaimSoundSlot(previous, current)) return;

        LogFocus($"sound {previous}->{current} play={(file is null ? "tone" : System.IO.Path.GetFileName(file))}");
        if (file is not null) PlayWaveFile(file);
        else PlayTones(fallback, gain);
    }

    /// <summary>Several lanes finishing together must not become a machine gun.</summary>
    private bool ClaimSoundSlot(string previous, string current)
    {
        if ((DateTime.UtcNow - _lastSoundAt).TotalSeconds < 2)
        {
            LogFocus($"sound {previous}->{current} suppressed (debounce)");
            return false;
        }
        _lastSoundAt = DateTime.UtcNow;
        return true;
    }

    private void PlayDoneSoundCore(bool preview)
    {
        var requested = _doneSoundId == DoneSound.CustomId
            ? _doneSoundPath ?? DoneSound.CustomId
            : _doneSoundId;
        var path = DoneSound.ResolvePath(_doneSoundId, _doneSoundPath);
        var actual = path is null ? "tone" : System.IO.Path.GetFileName(path);

        // A custom file or a preset can disappear between runs. Fall back to the
        // old tada cue before falling all the way back to a synthesised tone.
        if (path is null && _doneSoundId != DoneSound.DefaultId)
        {
            path = DoneSound.ResolvePath(DoneSound.DefaultId, null);
            if (path is not null) actual = $"{System.IO.Path.GetFileName(path)} (fallback)";
        }

        _lastSoundPlayed = actual;
        LogFocus($"sound done{(preview ? " preview" : "")} play={actual} choice={requested}");
        if (path is not null) PlayAudioFile(path);
        else PlayTones([(587, 130)], 0.60);
    }

    private void PlayAudioFile(string path)
    {
        if (System.IO.Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            PlayWaveFile(path);
            return;
        }
        PlayMediaFile(path);
    }

    private static string MediaPath(string name) => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", name);

    private static void PlayWaveFile(string path)
    {
        try
        {
            PlaySoundFile(path, IntPtr.Zero, SndFilename | SndAsync | SndNoDefault);
        }
        catch
        {
            // No audio device: silence beats a crash.
        }
    }

    private static void PlayMediaFile(string path)
    {
        // The HTTP snapshot thread is an MTA background thread. MediaPlayer is
        // a WPF DispatcherObject, so create and drive it on the UI thread or a
        // custom MP3 would silently fail only for real Session transitions.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => PlayMediaFileOnDispatcher(path)));
            return;
        }
        PlayMediaFileOnDispatcher(path);
    }

    private static void PlayMediaFileOnDispatcher(string path)
    {
        try
        {
            _mediaPlayer?.Stop();
            _mediaPlayer?.Close();
            _mediaPlayer = new MediaPlayer { Volume = 0.85 };
            _mediaPlayer.MediaOpened += (_, _) =>
                LogFocus($"sound media opened {System.IO.Path.GetFileName(path)}");
            _mediaPlayer.MediaFailed += (_, args) =>
                LogFocus($"sound media failed {System.IO.Path.GetFileName(path)} {args.ErrorException?.Message}");
            _mediaPlayer.Open(new Uri(System.IO.Path.GetFullPath(path), UriKind.Absolute));
            _mediaPlayer.Play();
        }
        catch
        {
            // Missing codec or audio device: silence beats a crash.
        }
    }

    private static IntPtr _soundBuffer = IntPtr.Zero;

    private static void PlayTones((int Frequency, int Milliseconds)[] notes, double gain)
    {
        try
        {
            var wav = BuildWave(notes, gain);
            if (_soundBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_soundBuffer);
            _soundBuffer = Marshal.AllocHGlobal(wav.Length);
            Marshal.Copy(wav, 0, _soundBuffer, wav.Length);
            PlaySoundMem(_soundBuffer, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault);
        }
        catch
        {
            // No audio device, no permission: silence beats a crash.
        }
    }

    /// <summary>16-bit mono PCM at 22 kHz with short fades, so notes do not click.</summary>
    private static byte[] BuildWave((int Frequency, int Milliseconds)[] notes, double gain)
    {
        const int rate = 22050;
        var amplitude = 9000 * gain;
        var samples = new List<short>();

        foreach (var (frequency, milliseconds) in notes)
        {
            var count = rate * milliseconds / 1000;
            var fade = Math.Max(1, rate / 100); // 10ms attack/release: no edge click
            for (var i = 0; i < count; i++)
            {
                var envelope = Math.Min(1.0, Math.Min((double)i / fade, (double)(count - i) / fade));
                var value = Math.Sin(2 * Math.PI * frequency * i / rate) * amplitude * envelope;
                samples.Add((short)value);
            }
            for (var i = 0; i < rate / 40; i++) samples.Add(0);
        }

        using var stream = new System.IO.MemoryStream();
        using var writer = new System.IO.BinaryWriter(stream);
        var dataBytes = samples.Count * 2;
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(dataBytes);
        foreach (var sample in samples) writer.Write(sample);
        writer.Flush();
        return stream.ToArray();
    }

    // ------------------------------------------------------------------ update
    // Primary source: a static manifest on the author's update site. No rate
    // limit, and it carries sha256 + release notes; the GitHub API is only the
    // fallback because anonymous calls are capped at 60/hour per IP.
    private const string ManifestUrl = "https://update.0310298.com/dsh-lights/version.json";
    private const string LatestReleaseApi =
        "https://api.github.com/repos/comoror/dsh-lights/releases/latest";
    private const string ReleasesPage = "https://github.com/comoror/dsh-lights/releases";

    private sealed record UpdateInfo(string Version, string? DownloadUrl, string? Notes, string? Sha256);

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        // GitHub rejects requests without a User-Agent.
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"dsh-lights/{CurrentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static string CurrentVersion
    {
        get
        {
            var version = typeof(MainWindow).Assembly.GetName().Version;
            return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    private static string UpdateFile => System.IO.Path.Combine(StateDir, "update.txt");

    private static bool LoadUpdateCheck()
    {
        try
        {
            return !System.IO.File.Exists(UpdateFile)
                || System.IO.File.ReadAllText(UpdateFile).Trim() != "off";
        }
        catch
        {
            return true;
        }
    }

    private void SaveUpdateCheck()
    {
        try
        {
            System.IO.Directory.CreateDirectory(StateDir);
            System.IO.File.WriteAllText(UpdateFile, _updateCheckEnabled ? "on" : "off");
        }
        catch
        {
            // A read-only profile just forgets the preference.
        }
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkItem is not null) _checkItem.Header = manual ? Strings.MenuChecking : Strings.MenuCheck;

        var info = await FetchUpdateInfoAsync();
        if (info is null)
        {
            _updateSummary = "failed";
            if (_checkItem is not null) _checkItem.Header = Strings.MenuCheck;
            if (manual) MessageBox.Show(Strings.CheckFailed, "DSH Lights");
            return;
        }

        var behind = CompareVersions(info.Version, CurrentVersion) > 0;
        _latestTag = info.Version;
        _releaseUrl = info.DownloadUrl ?? ReleasesPage;
        _updateSummary = $"current={CurrentVersion} latest={info.Version} behind={behind}";
        LogFocus($"update {_updateSummary}");
        if (!manual) SaveLastAutomaticCheck();

        if (_checkItem is not null)
        {
            _checkItem.Header = behind ? Strings.MenuCheckAvailable(info.Version) : Strings.MenuCheck;
        }

        if (!behind)
        {
            _pendingUpdate = null;
            if (manual) MessageBox.Show(Strings.UpToDate(CurrentVersion), "DSH Lights");
            return;
        }

        _pendingUpdate = info;
        var body = Strings.NewVersion(info.Version, CurrentVersion);
        if (!string.IsNullOrWhiteSpace(info.Notes)) body += $"\n\n{info.Notes.Trim()}";

        // Offer once per version per run: a strip that nags on every launch is
        // worse than one that stays quiet and keeps the news in the menu.
        if (!manual && _offeredVersion == info.Version) return;
        _offeredVersion = info.Version;

        // Only an .exe asset may be fetched automatically: the GitHub fallback
        // hands back a release *page*, and saving that would produce a broken file.
        var canDownload = !string.IsNullOrWhiteSpace(info.DownloadUrl)
            && info.DownloadUrl.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        var prompt = canDownload
            ? $"{body}\n\n{Strings.InstallPrompt}"
            : $"{body}\n\n{Strings.ManualDownloadPrompt}";

        var answer = MessageBox.Show(prompt, "DSH Lights",
            MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (answer != MessageBoxResult.Yes) return;

        if (canDownload) await DownloadAndLaunchAsync(info, silent: false);
        else OpenReleasePage();
    }

    /// <summary>
    /// Saves the new build into the downloads folder and hands over to it.
    /// Nothing is overwritten: every build keeps its version in the file name,
    /// so a bad update can never destroy the copy that is currently running.
    /// </summary>
    private async Task DownloadAndLaunchAsync(UpdateInfo info, bool silent)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl)) return;

        var folder = UpdateFolder();
        var target = System.IO.Path.Combine(folder, $"dsh-lights-{info.Version}.exe");
        var partial = target + ".part";

        // A previous run may already have fetched this build; re-downloading it
        // every day would be pointless.
        if (System.IO.File.Exists(target) && HashMatches(target, info.Sha256))
        {
            LogFocus($"update already downloaded {target}, launching");
            LaunchBuild(target, folder, silent);
            return;
        }

        if (_checkItem is not null) _checkItem.Header = Strings.MenuDownloading;
        LogFocus($"update download start {info.Version} -> {target}");

        try
        {
            using var response = await Http.GetAsync(info.DownloadUrl);
            response.EnsureSuccessStatusCode();
            await using (var file = System.IO.File.Create(partial))
            {
                await response.Content.CopyToAsync(file);
            }

            if (!string.IsNullOrWhiteSpace(info.Sha256))
            {
                var actual = await Task.Run(() => Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.IO.File.ReadAllBytes(partial))).ToLowerInvariant());
                if (!string.Equals(actual, info.Sha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
                {
                    System.IO.File.Delete(partial);
                    throw new InvalidOperationException(Strings.ChecksumMismatch);
                }
            }

            System.IO.File.Move(partial, target, overwrite: true);
        }
        catch (Exception error)
        {
            LogFocus($"update download failed: {error.GetType().Name} {error.Message}");
            if (_checkItem is not null) _checkItem.Header = Strings.MenuCheck;
            try { if (System.IO.File.Exists(partial)) System.IO.File.Delete(partial); } catch { /* best effort */ }
            if (silent) { Application.Current.Shutdown(1); return; }
            MessageBox.Show(Strings.DownloadFailed(error.Message), "DSH Lights");
            return;
        }

        LogFocus($"update saved {target}, launching it");
        LaunchBuild(target, folder, silent);
    }

    /// <summary>Hands over to the freshly downloaded build and steps aside.</summary>
    private void LaunchBuild(string target, string folder, bool silent)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = true,
                Arguments = "--after-update",
                WorkingDirectory = folder,
            });
        }
        catch (Exception error)
        {
            LogFocus($"update launch failed: {error.GetType().Name}");
            if (!silent)
            {
                MessageBox.Show(Strings.LaunchFailed(target), "DSH Lights");
            }
            return;
        }

        Application.Current.Shutdown();
    }

    private static bool HashMatches(string path, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true;
        try
        {
            var actual = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(path)))
                .ToLowerInvariant();
            return string.Equals(actual, expected.Trim().ToLowerInvariant(), StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The user's Downloads folder, falling back to the profile root.</summary>
    private static string DownloadsFolder()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = System.IO.Path.Combine(profile, "Downloads");
        return System.IO.Directory.Exists(downloads) ? downloads : profile;
    }

    /// <summary>
    /// First folder this process may actually write to: Downloads, then the
    /// program's own folder, then temp. Locked-down machines exist.
    /// </summary>
    private static string UpdateFolder()
    {
        string?[] candidates =
        [
            DownloadsFolder(),
            System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty),
            System.IO.Path.GetTempPath(),
        ];

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                var probe = System.IO.Path.Combine(candidate, "dsh-lights-write-probe.tmp");
                System.IO.File.WriteAllText(probe, "probe");
                System.IO.File.Delete(probe);
                return candidate;
            }
            catch
            {
                // Try the next one.
            }
        }

        return DownloadsFolder();
    }

    /// <summary>
    /// Unattended update, used by <c>--update</c>: check, install, restart, exit.
    /// No dialogs, because a headless caller cannot answer them.
    /// </summary>
    private async Task SilentUpdateAsync()
    {
        var info = await FetchUpdateInfoAsync();
        if (info is null)
        {
            LogFocus("silent update: check failed");
            Application.Current.Shutdown(1);
            return;
        }

        if (CompareVersions(info.Version, CurrentVersion) <= 0)
        {
            LogFocus($"silent update: already at {CurrentVersion}");
            Application.Current.Shutdown(0);
            return;
        }

        if (string.IsNullOrWhiteSpace(info.DownloadUrl) || string.IsNullOrWhiteSpace(info.Sha256))
        {
            LogFocus($"silent update: {info.Version} has no checksum, refusing");
            Application.Current.Shutdown(1);
            return;
        }

        LogFocus($"silent update: {CurrentVersion} -> {info.Version}");
        await DownloadAndLaunchAsync(info, silent: true);
    }

    private static string LastCheckFile => System.IO.Path.Combine(StateDir, "last-check.txt");

    /// <summary>Date of the last successful automatic check, or MinValue.</summary>
    private static DateTime LoadLastAutomaticCheck()
    {
        try
        {
            return System.IO.File.Exists(LastCheckFile)
                && DateTime.TryParse(System.IO.File.ReadAllText(LastCheckFile).Trim(), out var date)
                ? date.Date
                : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static void SaveLastAutomaticCheck()
    {
        try
        {
            System.IO.Directory.CreateDirectory(StateDir);
            System.IO.File.WriteAllText(LastCheckFile, DateTime.Now.ToString("yyyy-MM-dd"));
        }
        catch
        {
            // Unwritable profile: the worst case is one extra request per launch.
        }
    }

    private async Task<UpdateInfo?> FetchUpdateInfoAsync()
    {
        try
        {
            using var response = await Http.GetAsync(ManifestUrl);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = document.RootElement;
                var version = root.TryGetProperty("version", out var v) ? v.GetString() : null;
                if (!string.IsNullOrWhiteSpace(version))
                {
                    return new UpdateInfo(
                        version!,
                        root.TryGetProperty("download_url", out var d) ? d.GetString() : null,
                        root.TryGetProperty("notes", out var n) ? n.GetString() : null,
                        root.TryGetProperty("sha256", out var s) ? s.GetString() : null);
                }
            }
        }
        catch (Exception error)
        {
            LogFocus($"manifest failed: {error.GetType().Name}");
        }

        try
        {
            using var response = await Http.GetAsync(LatestReleaseApi);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = document.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag)) return null;
            return new UpdateInfo(
                tag!,
                root.TryGetProperty("html_url", out var u) ? u.GetString() : null,
                root.TryGetProperty("body", out var b) ? b.GetString() : null,
                null); // the release API exposes no checksum: download stays manual
        }
        catch (Exception error)
        {
            LogFocus($"release api failed: {error.GetType().Name}");
            return null;
        }
    }

    private UpdateInfo? _pendingUpdate;
    private string? _offeredVersion;

    private void OpenReleasePage()
    {
        var url = _releaseUrl ?? ReleasesPage;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No browser association: the URL is in the log.
        }
    }

    /// <summary>Compares dotted versions, ignoring a leading v and any suffix.</summary>
    private static int CompareVersions(string left, string right)
    {
        static int[] Parts(string value) => value
            .TrimStart('v', 'V')
            .Split('-')[0]
            .Split('.')
            .Select(part => int.TryParse(part, out var number) ? number : 0)
            .ToArray();

        var a = Parts(left);
        var b = Parts(right);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }

    // ------------------------------------------------------------- lifecycle
    private static string StateDir =>
        Environment.GetEnvironmentVariable("DSH_LIGHTS_STATE_DIR") is { Length: > 0 } configuredStateDir
            ? configuredStateDir
            : System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-lights");

    private static string StateFile => System.IO.Path.Combine(StateDir, "window.txt");

    private static string SoundFile => System.IO.Path.Combine(StateDir, "sound.txt");

    private static bool LoadSound()
    {
        try
        {
            // Opt-in: a fresh install is silent until the menu turns cues on.
            return System.IO.File.Exists(SoundFile)
                && System.IO.File.ReadAllText(SoundFile).Trim() == "on";
        }
        catch
        {
            return false;
        }
    }

    private void SaveSound()
    {
        try
        {
            System.IO.Directory.CreateDirectory(StateDir);
            System.IO.File.WriteAllText(SoundFile, _soundEnabled ? "on" : "off");
        }
        catch
        {
            // A read-only profile just forgets the preference.
        }
    }

    private void RestoreNotifications()
    {
        try
        {
            var snapshot = _notificationStore.Load();
            if (!_notificationStore.CanSave)
            {
                LogFocus($"notifications load failed; persistence disabled: {_notificationStore.LoadError}");
                return;
            }
            foreach (var lane in snapshot.Unread)
            {
                if (lane.Id.Length == 0 || !IsUnreadState(lane.State)) continue;
                var session = new SessionInfo
                {
                    Id = lane.Id,
                    Title = lane.Title,
                    State = lane.State,
                    Since = lane.Since,
                    FirstSeen = lane.FirstSeen > 0 ? lane.FirstSeen : ++_nextSeen,
                };
                _sessions[session.Id] = session;
                _unreadIds.Add(session.Id);
                _unreadLanes[session.Id] = session;
                _nextSeen = Math.Max(_nextSeen, session.FirstSeen);
            }

            foreach (var ack in snapshot.Acked)
            {
                if (ack.Id.Length == 0 || ack.Key.Length == 0) continue;
                // A durable unread lane wins over an interrupted click. The click's
                // optimistic acknowledgement is not persisted until /ack says "ok".
                if (_unreadIds.Contains(ack.Id)) continue;
                _acked[ack.Id] = new Ack(ack.Key, ack.AtMs);
            }

            LogFocus($"notifications restored unread={_unreadIds.Count} acked={_acked.Count}");
        }
        catch
        {
            // Notification persistence is best-effort; a bad file cannot break the strip.
        }
    }

    private void SaveNotifications()
    {
        try
        {
            var unread = new List<NotificationStateStore.Lane>();
            foreach (var id in _unreadIds.OrderBy(id => id, StringComparer.Ordinal))
            {
                if (!_unreadLanes.TryGetValue(id, out var lane))
                {
                    if (!_sessions.TryGetValue(id, out var current) || !IsUnreadState(current.State)) continue;
                    lane = current;
                }
                unread.Add(new NotificationStateStore.Lane(
                    lane.Id,
                    lane.Title,
                    lane.State,
                    lane.Since,
                    lane.FirstSeen));
            }

            var acked = new List<NotificationStateStore.Acknowledgement>();
            foreach (var pair in _acked)
            {
                acked.Add(new NotificationStateStore.Acknowledgement(
                    pair.Key,
                    pair.Value.Key,
                    pair.Value.AtMs));
            }
            _notificationStore.Save(unread, acked);
        }
        catch
        {
            // Best effort: the in-memory lane still stays for this run.
        }
    }

    /// <summary>Restore the hand-placed position from the last run.</summary>
    private void RestorePosition()
    {
        try
        {
            if (!System.IO.File.Exists(StateFile)) return;
            var parts = System.IO.File.ReadAllText(StateFile).Split(';');
            if (parts.Length != 2) return;
            if (!double.TryParse(parts[0], out var left)) return;
            if (!double.TryParse(parts[1], out var top)) return;
            Left = left;
            Top = top;
            _pinned = true;
            _lastLeft = left;
        }
        catch
        {
            // A corrupt position file must not stop the strip from starting.
        }
    }

    private void SavePosition()
    {
        try
        {
            System.IO.Directory.CreateDirectory(StateDir);
            System.IO.File.WriteAllText(StateFile, $"{Left};{Top}");
        }
        catch
        {
            // Read-only profile: the strip just starts centred next time.
        }
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Item(Strings.MenuResetPosition, () =>
        {
            _pinned = false;
            _lastLeft = double.NaN;
            Place();
            try { System.IO.File.Delete(StateFile); } catch { /* first run */ }
        }));
        menu.Items.Add(new Separator());

        var autostart = new MenuItem { Header = Strings.MenuAutostart, IsCheckable = true, IsChecked = AutostartEnabled() };
        autostart.Click += (_, _) => SetAutostart(autostart.IsChecked);
        menu.Items.Add(autostart);

        // A checkbox is the conventional affordance for a toggle; naming the
        // state in the header as well was redundant and looked busy.
        var sound = new MenuItem { Header = Strings.MenuSound, IsCheckable = true, IsChecked = _soundEnabled };
        sound.Click += (_, _) =>
        {
            _soundEnabled = sound.IsChecked;
            SaveSound();
        };
        menu.Items.Add(sound);
        menu.Items.Add(BuildDoneSoundMenu());

        // Managed mode has no update items at all: the plugin that started this
        // process keeps the binary current, and offering a second update path
        // would leave two copies with different versions.
        if (!_managed)
        {
            var checkAuto = new MenuItem { Header = Strings.MenuCheckOnStart, IsCheckable = true, IsChecked = _updateCheckEnabled };
            checkAuto.Click += (_, _) =>
            {
                _updateCheckEnabled = checkAuto.IsChecked;
                SaveUpdateCheck();
            };
            menu.Items.Add(checkAuto);

            _checkItem = new MenuItem { Header = Strings.MenuCheck };
            _checkItem.Click += async (_, _) =>
            {
                // A pending update turns the item into the install action, so the
                // user does not have to wait through another network round trip.
                if (_pendingUpdate is not null)
                {
                    await DownloadAndLaunchAsync(_pendingUpdate, silent: false);
                    return;
                }
                await CheckForUpdatesAsync(manual: true);
            };
            menu.Items.Add(_checkItem);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Strings.MenuQuit, () =>
        {
            SavePosition();
            Application.Current.Shutdown();
        }));
        return menu;
    }

    private MenuItem BuildDoneSoundMenu()
    {
        var root = new MenuItem
        {
            Header = Strings.MenuDoneSound,
            ToolTip = Strings.DoneSoundTooltip,
        };
        _doneSoundChoiceItems.Clear();

        void AddChoice(ItemsControl parent, string id, string header)
        {
            var item = new MenuItem
            {
                Header = header,
                IsCheckable = true,
                IsChecked = _doneSoundId == id,
            };
            item.Click += (_, _) => SelectDoneSound(id);
            _doneSoundChoiceItems[id] = item;
            parent.Items.Add(item);
        }

        AddChoice(root, DoneSound.DefaultId, Strings.MenuSoundDefault);
        root.Items.Add(new Separator());

        var shortCues = new MenuItem { Header = Strings.MenuSoundShortCues };
        foreach (var option in DoneSound.ShortCues)
            AddChoice(shortCues, option.Id, DoneSound.Label(option.Id));
        root.Items.Add(shortCues);

        root.Items.Add(new Separator());
        _customDoneSoundItem = new MenuItem
        {
            Header = CustomDoneSoundHeader(),
            ToolTip = Strings.CustomSoundTooltip,
            IsCheckable = true,
            IsChecked = _doneSoundId == DoneSound.CustomId && _doneSoundPath is not null,
        };
        _customDoneSoundItem.Click += (_, _) => ChooseCustomDoneSound();
        root.Items.Add(_customDoneSoundItem);

        root.Items.Add(new Separator());
        root.Items.Add(Item(Strings.MenuSoundPreview, () => PlayDoneSoundCore(preview: true)));
        return root;
    }

    private void SelectDoneSound(string id)
    {
        if (id != DoneSound.DefaultId && !DoneSound.IsPreset(id)) return;
        _doneSoundId = id;
        _doneSoundPath = null;
        DoneSound.Save(_doneSoundId, _doneSoundPath);
        RefreshDoneSoundMenu();
        PlayDoneSoundCore(preview: true);
    }

    private void ChooseCustomDoneSound()
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.CustomSoundDialogTitle,
            Filter = Strings.CustomSoundDialogFilter,
            CheckFileExists = true,
            Multiselect = false,
        };
        if (!string.IsNullOrWhiteSpace(_doneSoundPath))
        {
            try
            {
                var folder = System.IO.Path.GetDirectoryName(_doneSoundPath);
                if (!string.IsNullOrWhiteSpace(folder) && System.IO.Directory.Exists(folder))
                    dialog.InitialDirectory = folder;
            }
            catch
            {
                // The picker still works without a remembered folder.
            }
        }

        if (dialog.ShowDialog(this) != true)
        {
            RefreshDoneSoundMenu();
            return;
        }

        _doneSoundId = DoneSound.CustomId;
        _doneSoundPath = dialog.FileName;
        DoneSound.Save(_doneSoundId, _doneSoundPath);
        RefreshDoneSoundMenu();
        PlayDoneSoundCore(preview: true);
    }

    private void RefreshDoneSoundMenu()
    {
        foreach (var pair in _doneSoundChoiceItems)
            pair.Value.IsChecked = pair.Key == _doneSoundId;

        if (_customDoneSoundItem is not null)
        {
            _customDoneSoundItem.Header = CustomDoneSoundHeader();
            _customDoneSoundItem.IsChecked = _doneSoundId == DoneSound.CustomId && _doneSoundPath is not null;
        }
    }

    private string CustomDoneSoundHeader()
    {
        if (_doneSoundId != DoneSound.CustomId || string.IsNullOrWhiteSpace(_doneSoundPath))
            return Strings.MenuSoundCustom;
        var name = System.IO.Path.GetFileName(_doneSoundPath);
        if (name.Length > 36) name = name[..33] + "…";
        return Strings.MenuSoundCustomSelected(name);
    }

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "DshLights";

    private static bool AutostartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string;
        }
        catch
        {
            return false;
        }
    }

    private static void SetAutostart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe)) key.SetValue(RunName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(RunName, false);
            }
        }
        catch
        {
            // HKCU is writable in practice; a locked-down profile simply skips it.
        }
    }

    // ------------------------------------------------------------- appearance
    private SolidColorBrush Solid(string hex)
    {
        if (_brushes.TryGetValue(hex, out var cached)) return cached;
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        _brushes[hex] = brush;
        return brush;
    }

    private void LoadWhale()
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            var name = Array.Find(assembly.GetManifestResourceNames(), n => n.EndsWith("whale.path.txt", StringComparison.Ordinal));
            if (name is null) { Whale.Visibility = Visibility.Collapsed; return; }
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new System.IO.StreamReader(stream);
            var data = reader.ReadToEnd().Trim();
            Whale.Data = Geometry.Parse(data);
            Whale.Width = DotSize + 5;
            Whale.Height = DotSize + 5;
            Brand.Margin = new Thickness(Math.Round(7 * Scale), 0, 0, 0);
        }
        catch
        {
            Whale.Visibility = Visibility.Collapsed;
        }
    }

    private static string StateColor(string state) => state switch
    {
        "waiting" => "#FFFFB020",
        "running" => "#FFE6E9EE",
        "error" => "#FFFF453A",
        "done" => "#FF32D74B",
        _ => "#FF6B7280",
    };

    private static string Key(SessionInfo session) => $"{session.State}:{session.Since}";

    private static bool IsUnreadState(string state) =>
        state is "done" or "error" or "waiting";

    /// <summary>
    /// Unread means "the human still owes this Session a look". It is deliberately
    /// independent of quiet time and of whether the latest snapshot still mentions it.
    /// </summary>
    private bool IsUnread(SessionInfo session) =>
        _openingKeys.ContainsKey(session.Id)
        || _unreadIds.Contains(session.Id);

    /// <summary>
    /// The durable terminal notification for this Session. It is separate from the
    /// live state: a new running turn may replace the glyph, but never the unread
    /// record the human has yet to acknowledge by successfully opening the Session.
    /// </summary>
    private SessionInfo? UnreadLane(string id, SessionInfo? fallback = null)
    {
        if (_unreadLanes.TryGetValue(id, out var lane)) return lane;
        return _unreadIds.Contains(id) && fallback is not null && IsUnreadState(fallback.State)
            ? fallback
            : null;
    }

    private void ClearUnread(string id)
    {
        _unreadIds.Remove(id);
        _unreadLanes.Remove(id);
    }

    private bool IsAcked(SessionInfo session) =>
        _acked.TryGetValue(session.Id, out var ack) && ack.Key == Key(session);

    /// <summary>
    /// A row the human already opened retires a while after they opened it. It used
    /// to be timed from the Session's own last change, so clicking a lane that had
    /// been finished for ten minutes removed it on the spot - reading as "clicking
    /// deletes lanes".
    /// </summary>
    private bool IsAckExpired(SessionInfo session) =>
        _acked.TryGetValue(session.Id, out var ack)
        && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ack.AtMs > AckHideMs;

    /// <summary>Three states a lane can be in, as far as acknowledgement goes.</summary>
    private string AckToken(SessionInfo session) => IsAckExpired(session) ? "x" : IsAcked(session) ? "a" : "-";
    private static FrameworkElement MakeDot(double size, SolidColorBrush brush)
    {
        return new Ellipse
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = brush,
        };
    }

    private FrameworkElement MakeSpinner(double size, string color)
    {
        var radius = (size - 2) / 2;
        var center = size / 2;
        var figure = new PathFigure { StartPoint = new Point(center, center - radius) };
        figure.Segments.Add(new ArcSegment(
            new Point(center - radius, center),
            new Size(radius, radius),
            0,
            true,
            SweepDirection.Clockwise,
            true));
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);

        var path = new Path
        {
            Data = geometry,
            Width = size,
            Height = size,
            Stroke = Solid(color),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };

        var rotate = new RotateTransform(0);
        path.RenderTransform = rotate;
        rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        });
        return path;
    }

    private string Truncate(string text) =>
        text.Length > TitleChars ? text[..(TitleChars - 1)] + "…" : text;

    /// <summary>Sessions in display order: newest first, and nothing else.</summary>
    private List<SessionInfo> OrderedSessions()
    {
        var ordered = _sessions.Values
            .OrderByDescending(session => session.FirstSeen)
            .ToList();

        if (ordered.Count == 0) return ordered;

        // "At least the three most recent" is a rule about the whole set, so pick
        // them by activity, not by where they happen to sit in the row.
        var recent = ordered
            .OrderByDescending(session => session.Since)
            .Take(AlwaysVisible)
            .Select(session => session.Id)
            .ToHashSet(StringComparer.Ordinal);

        var visible = new List<SessionInfo>(ordered.Count);
        foreach (var session in ordered)
        {
            // An unread lane never retires by itself. This rule comes before every
            // retention rule below, including the "three newest" policy.
            if (IsUnread(session) || session.State is "running" or "waiting")
            {
                visible.Add(session);
                continue;
            }

            if (recent.Contains(session.Id))
            {
                // The three newest are always on screen, however quiet or clicked.
                visible.Add(session);
                continue;
            }

            // Beyond those, a lane leaves once it has been quiet for the cutoff.
            // Time is measured from its last change, the only clock the strip has.
            var quiet = session.State == "idle"
                && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - session.Since > QuietRetentionMs;

            // An acknowledged lane retires earlier than that, and neither rule may
            // empty the strip: the three above already guarantee a floor.
            if (quiet || IsAckExpired(session)) continue;
            visible.Add(session);
        }
        return visible;
    }



    private void Rebuild()
    {
        Lights.Children.Clear();
        UpdateLightsWidth();

        var ordered = OrderedSessions();

        var shown = 0;
        foreach (var session in ordered)
        {
            // The visual cap applies to ordinary lanes only. Unread work must remain
            // reachable even when there are more unread Sessions than fit on the strip.
            if (shown >= MaxLights && !IsUnread(session)) continue;
            shown++;

            var acked = IsAcked(session);
            var glyphColor = acked ? "#FF9AA4B2" : StateColor(session.State);

            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 0, Gap, 0),
                Tag = session,
                // Null background is not hit-testable: the whole row would only
                // react on the exact glyphs and the dot.
                Background = Brushes.Transparent,
            };

            var mark = session.State == "running"
                ? MakeSpinner(DotSize - 1, glyphColor)
                : MakeDot(DotSize, Solid(glyphColor));

            // A Session with no title yet is a fact, not an id to print: the strip
            // showed half a GUID next to lanes that had names, which reads as
            // breakage. Name the state instead.
            var title = string.IsNullOrWhiteSpace(session.Title)
                ? Strings.Untitled
                : session.Title;

            var label = new TextBlock
            {
                Text = Truncate(title),
                FontSize = FontMain,
                FontWeight = FontWeights.Normal,
                Foreground = Solid(acked ? "#FFB4BCC8" : "#FFD8DEE9"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(LabelGap, 0, 0, 0),
            };
            TextOptions.SetTextFormattingMode(label, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(label, TextRenderingMode.Grayscale);

            panel.Children.Add(mark);
            panel.Children.Add(label);
            panel.ToolTip = $"{title}\n{session.State}";
            panel.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                if (panel.Tag is not SessionInfo target) return;
                BeginOpenSession(target);
            };

            Lights.Children.Add(panel);

            if (session.State == "waiting")
            {
                mark.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(420))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                });
            }
        }

        // "idle" is a Session state, so it may only appear once the Host has
        // spoken. With no snapshot ever received the honest label is "no data".
        var everConnected = _lastPush != DateTime.MinValue;
        Hint.Text = everConnected ? Strings.Idle : Strings.NoHost;
        Hint.ToolTip = everConnected ? null : Strings.NoHostTip;
        Hint.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        // The brand must never change width on its own: a heartbeat-driven dot
        // made the whole capsule pulse every few seconds.
        Brand.Text = "DSH";

        ApplyOpacity();
        Place();

        // Place() runs before the new lanes are measured, so a strip that just grew
        // wider than the screen kept its old left edge and pushed the newest lanes
        // off the right side - a running conversation was there, just not on screen.
        // Clamp again once layout has settled.
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                UpdateLayout();
                ClampToScreen();
            }),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Shared by the real pointer handler and the gated integration-test hook.</summary>
    private void BeginOpenSession(SessionInfo target)
    {
        _clicks++;
        LogFocus($"click #{_clicks} id={target.Id} state={target.State}");
        var wasUnread = _unreadIds.Contains(target.Id)
            || (_openingUnreadKeys.TryGetValue(target.Id, out var existingUnreadKey)
                && existingUnreadKey.Length > 0);
        var alreadyOpening = _openingKeys.ContainsKey(target.Id);
        var unreadLane = UnreadLane(target.Id, target);
        if (wasUnread && unreadLane is null && IsUnreadState(target.State))
        {
            unreadLane = target;
            _unreadLanes[target.Id] = target;
        }
        string requestId;
        if (alreadyOpening && _openingRequestIds.TryGetValue(target.Id, out var existingRequestId))
        {
            // Repeated clicks while an open is already queued or in flight share it.
            requestId = existingRequestId;
        }
        else
        {
            requestId = Guid.NewGuid().ToString("N");
            var pending = new PendingOpen(target.Id, requestId);
            if (_pending is null) _pending = pending;
            else _pendingQueue.Enqueue(pending);
        }
        _openingKeys[target.Id] = Key(target);
        if (!alreadyOpening)
        {
            _openingUnreadKeys[target.Id] = wasUnread
                ? unreadLane is not null ? Key(unreadLane) : Key(target)
                : "";
        }
        _openingRequestIds[target.Id] = requestId;
        _signature = "";
        FocusDsh();
        LogFocus($"trace {_focusTrace}");
    }

    /// <summary>
    /// Resting state is deliberately a little see-through so the strip does not
    /// compete with whatever is underneath; pointing at it makes it solid. A
    /// dead Host still dims hard, because that state must read as "no data".
    /// </summary>
    private void ApplyOpacity()
    {
        var connected = _lastPush != DateTime.MinValue
            && (DateTime.UtcNow - _lastPush).TotalSeconds < 6;
        var target = !connected ? 0.55 : _hovered ? 1.0 : 0.60;
        if (Math.Abs(target - _opacityTarget) < 0.001) return;
        _opacityTarget = target;
        Shell.BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(140)));
    }

    private void Tick()
    {
        // A quiet Host is not the same as quiet Sessions: once pushes stop the
        // last snapshot goes stale, and stale green lights read as "still
        // running". Drop them so the strip tells the truth.
        if (!_hostStale
            && _sessions.Count > 0
            && _lastPush != DateTime.MinValue
            && (DateTime.UtcNow - _lastPush).TotalMilliseconds > HostStaleMs)
        {
            _hostStale = true;
            // A dead Host makes running/idle information stale, but it does not
            // erase something the human has not read. Keep those lanes and their
            // acknowledgements until a successful click says otherwise.
            foreach (var id in _unreadIds.ToList())
            {
                var fallback = _sessions.TryGetValue(id, out var current) ? current : null;
                var lane = UnreadLane(id, fallback);
                if (lane is not null) _sessions[id] = lane;
            }
            foreach (var id in _sessions.Keys.Where(id => !_unreadIds.Contains(id)).ToList())
            {
                _sessions.Remove(id);
            }
            // Acknowledgements are durable read receipts too. Dropping them with a
            // stale Host would make an already-read completion look unread again when
            // the Host returns. New terminal keys still become unread independently.
            _signature = "";
            SaveNotifications();
        }

        // The acknowledgement state belongs in the signature: retiring a lane ten
        // minutes after a click changes nothing about the Session, so without this
        // the deadline would pass and the lane would stay until something else
        // happened to trigger a rebuild.
            var signature = string.Join("|", _sessions.Values
                .OrderBy(session => session.Id, StringComparer.Ordinal)
                .Select(session => $"{session.Id}:{session.State}:{session.Title}:{session.Since}:{AckToken(session)}:{(IsUnread(session) ? "u" : "r")}:{(_openingKeys.ContainsKey(session.Id) ? "o" : "-")}"));
        ApplyOpacity();
        if (signature == _signature) return;
        _signature = signature;
        Rebuild();
    }

    private void Place()
    {
        // Once the human positioned the strip, centering must never move it again
        // (state changes re-enter here on every rebuild).
        if (_pinned)
        {
            ClampToScreen();
            return;
        }

        UpdateLightsWidth();
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        var width = ActualWidth;
        if (width <= 0) return;
        var left = Math.Round(area.Left + (area.Width - width) / 2);
        left = Math.Min(Math.Max(left, area.Left), area.Right - width);
        if (!double.IsNaN(_lastLeft) && Math.Abs(_lastLeft - left) < 1) return;
        _lastLeft = left;
        Left = left;
        Top = area.Top + 8;
    }

    /// <summary>Keep a hand-placed strip on screen when its width changes.</summary>
    private void ClampToScreen()
    {
        var area = SystemParameters.WorkArea;
        UpdateLightsWidth();
        var width = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsNaN(Left) || double.IsNaN(Top)) return;
        var left = Math.Min(Math.Max(Left, area.Left), Math.Max(area.Left, area.Right - width));
        var top = Math.Min(Math.Max(Top, area.Top), Math.Max(area.Top, area.Bottom - ActualHeight));
        if (Math.Abs(left - Left) > 0.5) Left = left;
        if (Math.Abs(top - Top) > 0.5) Top = top;
    }

    /// <summary>Keep every lane clickable by wrapping unread work within the work area.</summary>
    private void UpdateLightsWidth()
    {
        var brand = BrandBox.ActualWidth + BrandBox.Margin.Left + BrandBox.Margin.Right;
        if (brand < 60) brand = 100;
        var hint = Hint.ActualWidth + Hint.Margin.Left + Hint.Margin.Right;
        var reserved = PadH * 2 + brand + hint + 20;
        var maxWidth = Math.Max(120, SystemParameters.WorkArea.Width - reserved);
        Lights.MaxWidth = maxWidth;
        LightsScroller.MaxWidth = maxWidth;
        LightsScroller.MaxHeight = Math.Max(DotSize * 2, SystemParameters.WorkArea.Height - 60);
    }

    // ----------------------------------------------------------- window chrome
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out WindowRect rect);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hWnd, ref WindowPlacement placement);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public WindowPoint MinPosition;
        public WindowPoint MaxPosition;
        public WindowRect NormalPosition;
    }
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr param);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int command);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int command);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundMem(IntPtr data, IntPtr module, uint flags);
    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundFile(string file, IntPtr module, uint flags);
    private const uint SndAsync = 0x0001;
    private const uint SndMemory = 0x0004;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFilename = 0x00020000;
    private const int SwRestore = 9;
    private const int SwMaximize = 3;
    private const uint WpfRestoreToMaximized = 0x0002;
    private const uint WmSysCommand = 0x0112;
    private static readonly IntPtr ScRestore = new(0xF120);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hWnd, bool altTab);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    private static readonly IntPtr HwndTop = new(0);
    private static readonly IntPtr HwndNoTopmost = new(-2);
    private const int WsExTopmost = 0x00000008;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    private const byte VkMenu = 0x12;
    private const uint KeyEventKeyUp = 0x0002;

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private void HardenChrome()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        // ToolWindow keeps the strip out of Alt-Tab. WS_EX_NOACTIVATE is
        // deliberately NOT set: a real click on a non-activating window does not
        // grant this process foreground rights, which makes every later
        // SetForegroundWindow(dsh) a no-op. Taking focus for the click and then
        // handing it to DSH is the only path that survives the foreground lock.
        SetWindowLong(handle, GwlExStyle, style | WsExToolWindow);
        _selfHandle = handle;
    }

    /// <summary>
    /// Undoes an older build's mistake. It raised DSH with HWND_TOPMOST and
    /// never cleared the flag, which pinned the window above every other
    /// window — including this strip — until the app restarted. Runs once at
    /// startup; a window the user pinned deliberately is not our business, but
    /// DSH being topmost is the signature of that bug.
    /// </summary>
    private void UnpinDshIfTopmost()
    {
        RefreshDshHandle();
        if (_dshHwnd == IntPtr.Zero || !IsWindow(_dshHwnd)) return;

        var style = GetWindowLong(_dshHwnd, GwlExStyle);
        if ((style & WsExTopmost) == 0) return;

        var ok = SetWindowPos(_dshHwnd, HwndNoTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        var error = Marshal.GetLastWin32Error();
        var after = GetWindowLong(_dshHwnd, GwlExStyle);
        LogFocus($"unpin dsh hwnd={_dshHwnd.ToInt64()} ok={ok} err={error} before=0x{style:X8} after=0x{after:X8}");
    }

    private void RefreshDshHandle()
    {
        if (_dshHwnd != IntPtr.Zero && IsWindow(_dshHwnd)) return;
        _dshHwnd = FindDshWindow();
        if (_dshHwnd != IntPtr.Zero) return;

        // Fallback: some launch layouts hide the main process from
        // GetProcessesByName, so title matching is only the primary path.
        foreach (var process in Process.GetProcessesByName("DeepSeek Harness"))
        {
            if (process.MainWindowHandle != IntPtr.Zero)
            {
                _dshHwnd = process.MainWindowHandle;
                break;
            }
        }
    }

    /// <summary>
    /// Find the DSH window by title. Process enumeration is unreliable here: the
    /// strip only sees a subset of the Desktop's helper processes, and the one
    /// that owns the window is often not in that list.
    /// </summary>
    private static IntPtr FindDshWindow()
    {
        var found = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;
            var length = GetWindowTextLength(handle);
            if (length <= 0) return true;
            var text = new StringBuilder(length + 1);
            GetWindowText(handle, text, text.Capacity);
            var title = text.ToString();
            if (title.EndsWith("DeepSeek Harness", StringComparison.Ordinal) && title.Contains('—'))
            {
                found = handle;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private void FocusDsh()
    {
        var handle = _dshHwnd;
        var wasMaximized = ShouldReturnMaximized(handle);
        _focusTrace = $"want={handle.ToInt64()} valid={IsWindow(handle)} fg0={GetForegroundWindow().ToInt64()}"
            + $" zoomed0={IsZoomed(handle)} iconic0={IsIconic(handle)} returnMaximized={wasMaximized}";
        if (handle == IntPtr.Zero || !IsWindow(handle)) return;

        // Restoring another process's minimised window must go through the async
        // variant: the synchronous ShowWindow is unreliable across threads, and a
        // foreground set on a minimised window is what made the strip look dead.
        if (IsIconic(handle))
        {
            ShowWindowAsync(handle, SwRestore);
            if (IsIconic(handle))
            {
                PostMessage(handle, WmSysCommand, ScRestore, IntPtr.Zero);
            }
            if (IsIconic(handle))
            {
                // SW_RESTORE is correct for a normal window, but it unmaximizes a
                // window that was maximized before it was minimized. The asynchronous
                // restore above can land between these checks, leaving IsIconic true
                // for a moment; the old unconditional SW_RESTORE then undid the
                // maximize the user had just asked us to preserve.
                ShowWindow(handle, wasMaximized ? SwMaximize : SwRestore);
            }
            _focusTrace += $" restore={!IsIconic(handle)}";
        }

        // Z-order is not subject to the foreground lock, so raising the window
        // helps even when focus cannot be handed over. Raise it only within the
        // normal band: HWND_TOPMOST would pin DSH above everything, including
        // this strip, and nothing would ever clear that again.
        SetWindowPos(handle, HwndTop, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        BringWindowToTop(handle);

        if (Raised(handle))
        {
            _focusTrace += " plain=ok";
            RestoreMaximizedIfLost(handle, wasMaximized);
            ScheduleForegroundCheck(wasMaximized);
            return;
        }
        _focusTrace += " plain=no";

        // A foreground grant handed out for a single input event is taken back as
        // soon as the system re-evaluates it. The durable way is to legitimately
        // become the foreground process first (this process just handled a
        // click), then hand the foreground to DSH from that position.
        var self = _selfHandle != IntPtr.Zero ? _selfHandle : new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(self, GwlExStyle);
        SetWindowLong(self, GwlExStyle, style & ~WsExNoActivate);
        try
        {
            SetForegroundWindow(self);
            _focusTrace += $" self={GetForegroundWindow() == self}";

            if (Raised(handle))
            {
                _focusTrace += " handoff=ok";
                RestoreMaximizedIfLost(handle, wasMaximized);
                ScheduleForegroundCheck(wasMaximized);
                return;
            }

            keybd_event(VkMenu, 0, 0, UIntPtr.Zero);
            keybd_event(VkMenu, 0, KeyEventKeyUp, UIntPtr.Zero);
            if (Raised(handle))
            {
                _focusTrace += " alt=ok";
                RestoreMaximizedIfLost(handle, wasMaximized);
                ScheduleForegroundCheck(wasMaximized);
                return;
            }

            SwitchToThisWindow(handle, true);
            _focusTrace += $" switch=no fg1={GetForegroundWindow().ToInt64()}";
            RestoreMaximizedIfLost(handle, wasMaximized);
            ScheduleForegroundCheck(wasMaximized);
        }
        finally
        {
            SetWindowLong(self, GwlExStyle, style);
        }
    }

    /// <summary>
    /// True when restoring the window must bring back its maximized form. IsZoomed
    /// covers the visible state; WPF_RESTORETOMAXIMIZED covers a window that was
    /// maximized and then minimized, where IsZoomed is false while it is iconic.
    /// </summary>
    private static bool ShouldReturnMaximized(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle)) return false;
        if (IsZoomed(handle)) return true;

        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        return GetWindowPlacement(handle, ref placement)
            && (placement.Flags & WpfRestoreToMaximized) != 0;
    }

    /// <summary>
    /// Some desktop shells call show()/restore() while opening the requested
    /// Session, and a Windows SW_RESTORE on a maximized window drops it back to
    /// its normal bounds. The click was an instruction to reveal DSH, not to
    /// change its size, so put the maximize back if that happened.
    /// </summary>
    private static void RestoreMaximizedIfLost(IntPtr handle, bool wasMaximized)
    {
        if (!wasMaximized || handle == IntPtr.Zero || !IsWindow(handle)) return;
        if (IsIconic(handle) || IsZoomed(handle)) return;
        ShowWindow(handle, SwMaximize);
    }

    /// <summary>Records where the foreground ended up, after the hand-off settled.</summary>
    private void ScheduleForegroundCheck(bool wasMaximized)
    {
        var target = _dshHwnd;
        // /focus runs on the HTTP worker, which has no Dispatcher. Creating the
        // timer directly there means the settled check never fires at all; marshal
        // it onto the window's own Dispatcher so the diagnostic hook exercises the
        // same path as a real click.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // Rapid clicks used to leave several independent 700 ms timers alive.
            // An older timer could fire after a later click had already returned the
            // window to its normal size and maximize it again from stale state.
            _foregroundCheckTimer?.Stop();
            _foregroundCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _foregroundCheckTimer.Tick += (_, _) =>
            {
                _foregroundCheckTimer?.Stop();
                _foregroundCheckTimer = null;
                RestoreMaximizedIfLost(target, wasMaximized);
                var foreground = GetForegroundWindow();
                LogFocus($"settled fg={foreground.ToInt64()} target={target.ToInt64()}"
                    + $" targetVisible={IsWindowVisible(target)} targetIconic={IsIconic(target)}"
                    + $" targetZoomed={IsZoomed(target)} wasMaximized={wasMaximized}"
                    + $" targetRect={DescribeRect(target)} fgRect={DescribeRect(foreground)}");
            };
            _foregroundCheckTimer.Start();
        }));
    }

    private static string DescribeRect(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect)) return "none";
        return $"{rect.Left},{rect.Top},{rect.Right - rect.Left}x{rect.Bottom - rect.Top}";
    }

    private static readonly string FocusLogPath =
        System.IO.Path.Combine(AppContext.BaseDirectory, "focus.log");

    private static void LogFocus(string line)
    {
        try
        {
            System.IO.File.AppendAllText(FocusLogPath, $"{DateTime.Now:HH:mm:ss.fff} {line}\n");
        }
        catch
        {
            // Diagnostics must never break the strip.
        }
    }

    private static bool Raised(IntPtr handle)
    {
        SetForegroundWindow(handle);
        return GetForegroundWindow() == handle;
    }

    // ------------------------------------------------------------- http server
    private void ServeLoop()
    {
        var listener = _listener;
        if (listener is null) return;

        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch { return; }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    using (client)
                    {
                        client.ReceiveTimeout = 500;
                        var stream = client.GetStream();
                        var request = ReadRequest(stream);
                        if (request is null) return;
                        var (method, path, body) = request.Value;

                        var response = "{}";
                        Dispatcher.Invoke(() => response = Handle(method, path, body));

                        var bytes = Encoding.UTF8.GetBytes(response);
                        var head = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: application/json\r\n" +
                            "Access-Control-Allow-Origin: *\r\n" +
                            "Access-Control-Allow-Headers: content-type\r\n" +
                            "Access-Control-Allow-Private-Network: true\r\n" +
                            $"Content-Length: {bytes.Length}\r\n" +
                            "Connection: close\r\n\r\n");
                        stream.Write(head);
                        stream.Write(bytes);
                        stream.Flush();
                    }
                }
                catch
                {
                    try { client.Close(); } catch { /* client already gone */ }
                }
            });
        }
    }

    private static (string Method, string Path, string Body)? ReadRequest(NetworkStream stream)
    {
        var buffer = new byte[8192];
        var text = new StringBuilder();
        var deadline = DateTime.UtcNow.AddMilliseconds(400);

        while (DateTime.UtcNow < deadline)
        {
            if (!stream.DataAvailable)
            {
                if (text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                Thread.Sleep(4);
                continue;
            }
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
            if (text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }

        var raw = text.ToString();
        if (raw.Length == 0) return null;

        var split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split >= 0 ? raw[..split] : raw;
        var body = split >= 0 ? raw[(split + 4)..] : "";
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        var method = parts.Length > 0 ? parts[0] : "";
        var path = parts.Length > 1 ? parts[1].Split('?')[0] : "/";

        var length = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line[15..].Trim(), out length);
            }
        }

        while (body.Length < length && DateTime.UtcNow < deadline)
        {
            if (!stream.DataAvailable) { Thread.Sleep(4); continue; }
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            body += Encoding.UTF8.GetString(buffer, 0, read);
        }

        return (method, path, body);
    }

    private static string JsonString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private void InvalidateDeliveredOpen(string reason)
    {
        if (_deliveredPending is not { } delivered) return;
        var id = delivered.SessionId;
        if (_openingRequestIds.TryGetValue(id, out var expected)
            && expected == delivered.RequestId)
        {
            _openingKeys.Remove(id);
            _openingUnreadKeys.Remove(id);
            _openingRequestIds.Remove(id);
        }
        if (_pending is { } pending
            && pending.SessionId == id
            && pending.RequestId == delivered.RequestId)
        {
            _pending = _pendingQueue.Count > 0 ? _pendingQueue.Dequeue() : null;
        }
        _deliveredPending = null;
        _lastAck = reason;
        _signature = "";
        SaveNotifications();
    }

    private string Handle(string method, string path, string body)
    {
        if (method == "POST" && path == "/snapshot")
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("sessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array)
                {
                    var seen = new HashSet<string>();
                    foreach (var item in sessions.EnumerateArray())
                    {
                        var id = item.TryGetProperty("id", out var idElement) ? idElement.GetString() ?? "" : "";
                        if (id.Length == 0) continue;
                        seen.Add(id);
                        // Keep the original arrival order: re-sorting by state
                        // made lanes jump around every time one changed state.
                        var title = item.TryGetProperty("title", out var titleElement) ? titleElement.GetString() ?? "" : "";
                        var state = item.TryGetProperty("state", out var stateElement) ? stateElement.GetString() ?? "idle" : "idle";
                        var since = item.TryGetProperty("since", out var sinceElement) && sinceElement.TryGetInt64(out var sinceValue) ? sinceValue : 0;

                        var exists = _sessions.TryGetValue(id, out var known);
                        var firstSeen = exists && known is not null ? known.FirstSeen : ++_nextSeen;

                        // An adopted Session comes back as idle after a DSH restart.
                        // If the human has not read its previous result yet, idle is
                        // not evidence that the result disappeared: keep the unread
                        // state and its original completion time.
                        if (exists && known is not null && IsUnread(known) && state == "idle")
                        {
                            var durable = UnreadLane(id, known);
                            if (durable is not null)
                            {
                                title = string.IsNullOrWhiteSpace(title) ? durable.Title : title;
                                state = durable.State;
                                since = durable.Since;
                            }
                        }

                        _sessions[id] = new SessionInfo
                        {
                            Id = id,
                            Title = title,
                            State = state,
                            Since = since,
                            FirstSeen = firstSeen,
                        };

                        // Running activity changes the live glyph, not the durable unread
                        // notification. A terminal state updates that notification but
                        // still cannot clear it; only a successful /ack for this Session
                        // may do that.
                        if (state == "running")
                        {
                            if (_unreadIds.Contains(id)
                                && !_unreadLanes.ContainsKey(id)
                                && known is not null
                                && IsUnreadState(known.State))
                            {
                                _unreadLanes[id] = known;
                            }
                        }
                        else if (IsUnreadState(state))
                        {
                            var terminal = _sessions[id];
                            if (_unreadIds.Contains(id) || !IsAcked(terminal))
                            {
                                _unreadIds.Add(id);
                                _unreadLanes[id] = terminal;
                            }
                        }
                    }

                    // The Harness is authoritative for existence, except for unread
                    // results: deleting or archiving a conversation must not silently
                    // discard a notification the human has never seen.
                    foreach (var id in _unreadIds.Where(id => !seen.Contains(id)).ToList())
                    {
                        var fallback = _sessions.TryGetValue(id, out var current) ? current : null;
                        var lane = UnreadLane(id, fallback);
                        if (lane is not null) _sessions[id] = lane;
                    }
                    foreach (var id in _sessions.Keys.Where(k => !seen.Contains(k) && !_unreadIds.Contains(k)).ToList())
                    {
                        _sessions.Remove(id);
                    }
                    // Keep read receipts when a snapshot omits a Session. Otherwise an
                    // empty or partial snapshot can turn an old read completion unread.

                    // Sound rides on state changes, which only the Host can see.
                    foreach (var id in seen)
                    {
                        var state = _sessions[id].State;
                        if (_lastStates.TryGetValue(id, out var previous) && previous != state)
                        {
                            ConsiderSound(previous, state);
                        }
                        _lastStates[id] = state;
                    }
                    foreach (var id in _lastStates.Keys.Where(k => !seen.Contains(k)).ToList())
                    {
                        _lastStates.Remove(id);
                    }
                    SaveNotifications();
                }
                _lastPush = DateTime.UtcNow;
                _hostStale = false;
            }
            catch
            {
                // A malformed body must never take the server down.
            }
            return "{\"ok\":true}";
        }

        if (method == "POST" && path == "/host-ready")
        {
            _lastPush = DateTime.UtcNow;
            // Kept for diagnosis: the Host half posts capability probes here.
            if (body.Length > 0)
            {
                LogFocus($"host-ready {body[..Math.Min(body.Length, 2000)]}");
            }
            return "{\"ok\":true}";
        }

        if (method == "POST" && path == "/ack")
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var id = JsonString(document.RootElement, "sessionId");
                var result = JsonString(document.RootElement, "result");
                var requestId = JsonString(document.RootElement, "requestId");
                if (id.Length == 0)
                {
                    InvalidateDeliveredOpen("malformed ack: missing session id");
                    return "{\"ok\":true,\"ignored\":true}";
                }
                var hasCurrentRequest = _openingRequestIds.TryGetValue(id, out var expectedRequestId);
                var legacyRequestMatches = requestId.Length == 0
                    && _deliveredPending is { } delivered
                    && delivered.SessionId == id
                    && hasCurrentRequest
                    && delivered.RequestId == expectedRequestId;
                if (id.Length == 0
                    || !hasCurrentRequest
                    || (requestId.Length > 0 && expectedRequestId != requestId)
                    || (requestId.Length == 0 && !legacyRequestMatches))
                {
                    return "{\"ok\":true,\"ignored\":true}";
                }

                _lastAck = $"{id} {result}";
                var openingKey = _openingKeys.TryGetValue(id, out var key) ? key : "";
                var openingUnreadKey = _openingUnreadKeys.TryGetValue(id, out var unreadKey)
                    ? unreadKey
                    : "";
                var current = _sessions.TryGetValue(id, out var session) ? session : null;
                var currentUnreadKey = UnreadLane(id, current) is { } unreadLane
                    ? Key(unreadLane)
                    : "";

                _openingKeys.Remove(id);
                _openingUnreadKeys.Remove(id);
                _openingRequestIds.Remove(id);
                if (_pending is { } pending
                    && pending.SessionId == id
                    && pending.RequestId == requestId)
                {
                    _pending = null;
                }
                if (_deliveredPending is { } deliveredPending
                    && deliveredPending.SessionId == id
                    && deliveredPending.RequestId == expectedRequestId)
                {
                    _deliveredPending = null;
                }

                if (result == "ok" && id.Length > 0)
                {
                    // The Session opened successfully: only now has the human read it.
                    var sameNotification = openingUnreadKey.Length > 0
                        ? currentUnreadKey == openingUnreadKey
                        : openingKey.Length == 0
                            || (current is not null && Key(current) == openingKey);
                    if (sameNotification)
                    {
                        ClearUnread(id);
                    }

                    // Acknowledge exactly the notification that was opened. If a newer
                    // terminal notification arrived during the open, its key differs and
                    // the next heartbeat must not treat it as read.
                    var acknowledgedKey = openingUnreadKey.Length > 0
                        ? openingUnreadKey
                        : openingKey;
                    if (acknowledgedKey.Length > 0)
                    {
                        _acked[id] = new Ack(
                            acknowledgedKey,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    }
                    _signature = "";
                    SaveNotifications();
                }
                else
                {
                    // Any other result, including a missing or non-string result, is a
                    // failed open. Leave both the unread record and prior acknowledgements
                    // exactly as they were.
                    _signature = "";
                    SaveNotifications();
                }
            }
            catch
            {
                InvalidateDeliveredOpen("malformed ack: invalid JSON");
            }
            return "{\"ok\":true}";
        }

        if (method == "GET" && path == "/pending")
        {
            var pending = _pending;
            _pending = _pendingQueue.Count > 0 ? _pendingQueue.Dequeue() : null;
            _deliveredPending = pending;
            return pending is null
                ? "{\"sessionId\":null}"
                : JsonSerializer.Serialize(new
                {
                    sessionId = pending.SessionId,
                    requestId = pending.RequestId,
                });
        }

        if (method == "GET" && path == "/diag")
        {
            var seen = new List<object>();
            try
            {
                foreach (var process in Process.GetProcessesByName("DeepSeek Harness"))
                {
                    string title;
                    try { title = process.MainWindowTitle; } catch { title = "<err>"; }
                    seen.Add(new { pid = process.Id, hwnd = process.MainWindowHandle.ToInt64(), title });
                }
            }
            catch (Exception error)
            {
                seen.Add(new { error = error.Message });
            }
            return JsonSerializer.Serialize(new { cached = _dshHwnd.ToInt64(), processes = seen });
        }

        if (method == "GET" && path == "/focus")
        {
            // Diagnostics hook: isolates "can this process raise DSH at all" from
            // "did the click land on a light".
            FocusDsh();
            return "{\"ok\":true}";
        }

        if (method == "POST" && path == "/test-click"
            && Environment.GetEnvironmentVariable("DSH_LIGHTS_TEST") == "1")
        {
            var targetId = "";
            try
            {
                using var document = JsonDocument.Parse(body);
                targetId = document.RootElement.TryGetProperty("id", out var idElement)
                    ? idElement.GetString() ?? ""
                    : "";
            }
            catch { /* handled by the empty id below */ }

            if (targetId.Length == 0 || !_sessions.TryGetValue(targetId, out var target))
                return "{\"ok\":false}";
            BeginOpenSession(target);
            return JsonSerializer.Serialize(new
            {
                ok = true,
                requestId = _openingRequestIds[target.Id],
            });
        }

        if (method == "POST" && path == "/test-render"
            && Environment.GetEnvironmentVariable("DSH_LIGHTS_TEST") == "1")
        {
            var preview = System.IO.Path.Combine(StateDir, "strip-preview.png");
            UpdateLayout();
            var bitmap = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Ceiling(Shell.ActualWidth)),
                Math.Max(1, (int)Math.Ceiling(Shell.ActualHeight)),
                96,
                96,
                PixelFormats.Pbgra32);
            bitmap.Render(Shell);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            System.IO.Directory.CreateDirectory(StateDir);
            using (var file = System.IO.File.Create(preview)) encoder.Save(file);
            return JsonSerializer.Serialize(new
            {
                ok = true,
                path = preview,
                width = bitmap.PixelWidth,
                height = bitmap.PixelHeight,
            });
        }

        if (method == "GET" && path == "/selftest")
        {
            // Diagnostics hook: which locations may this process actually write?
            var exeFolder = System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? ".";
            var candidates = new (string Label, string Directory)[]
            {
                ("state", StateDir),
                ("downloads", DownloadsFolder()),
                ("temp", System.IO.Path.GetTempPath()),
                ("profile", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                ("public", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "..")),
                ("exe-folder", exeFolder),
            };

            var results = new List<object>();
            foreach (var (label, directory) in candidates)
            {
                var probe = System.IO.Path.Combine(directory, $"dsh-lights-probe-{Environment.ProcessId}.txt");
                try
                {
                    System.IO.File.WriteAllText(probe, "probe");
                    System.IO.File.Delete(probe);
                    results.Add(new { label, directory, ok = true, error = "" });
                }
                catch (Exception error)
                {
                    results.Add(new { label, directory, ok = false, error = $"{error.GetType().Name}: {error.Message}" });
                }
            }

            return JsonSerializer.Serialize(new
            {
                user = Environment.UserName,
                processPath = Environment.ProcessPath,
                results,
            });
        }

        if (method == "GET" && path == "/update")
        {
            // Diagnostics hook: run a check without clicking the menu.
            _ = CheckForUpdatesAsync(manual: false);
            return "{\"ok\":true}";
        }

        // The plugin uses this to replace a running build: asking beats killing,
        // because the strip saves its position on the way out.
        if (method == "POST" && path == "/quit")
        {
            LogFocus("quit requested over HTTP");
            SavePosition();
            _ = Dispatcher.BeginInvoke(new Action(() => Application.Current.Shutdown()));
            return "{\"ok\":true}";
        }

        if (method == "GET" && path == "/state")
        {
            // Only what is on screen: a retired lane is gone from the strip, and a
            // state endpoint that still lists it invites reading the wrong thing.
            var sessions = OrderedSessions().Select(session => new
            {
                id = session.Id,
                title = session.Title,
                state = session.State,
                since = session.Since,
                muted = IsAcked(session),
                unread = IsUnread(session),
            }).ToList();

            // Everything the bridge has told us, with the reason it is not on
            // screen. `sessions` above is what a viewer actually sees.
            var visibleIds = sessions.Select(session => session.id).ToHashSet(StringComparer.Ordinal);
            var known = _sessions.Values.Select(session => new
            {
                id = session.Id,
                state = session.State,
                title = session.Title,
                hidden = !visibleIds.Contains(session.Id),
                unread = IsUnread(session),
            }).ToList();

            var payload = new
            {
                pending = _pending?.SessionId,
                pendingRequestId = _pending?.RequestId,
                known,
                lastAck = _lastAck,
                clicks = _clicks,
                unread = _unreadIds.Count,
                opening = _openingKeys.Keys.ToList(),
                acked = _acked.Select(pair => new { id = pair.Key, key = pair.Value.Key }).ToList(),
                notificationStore = new
                {
                    writable = _notificationStore.CanSave,
                    loadError = _notificationStore.LoadError,
                },
                layout = new
                {
                    lights = Lights.Children.Count,
                    maxWidth = Lights.MaxWidth,
                    lightsWidth = Lights.ActualWidth,
                    lightsHeight = Lights.ActualHeight,
                    viewportHeight = LightsScroller.ViewportHeight,
                    extentHeight = LightsScroller.ExtentHeight,
                    verticalOffset = LightsScroller.VerticalOffset,
                    scrollMaxHeight = LightsScroller.MaxHeight,
                    windowWidth = ActualWidth,
                    windowHeight = ActualHeight,
                    workWidth = SystemParameters.WorkArea.Width,
                    workHeight = SystemParameters.WorkArea.Height,
                },
                focusTrace = _focusTrace,
                version = CurrentVersion,
                // The plugin needs the pid to reap a build that will not quit.
                pid = Environment.ProcessId,
                update = _updateSummary,
                sound = new
                {
                    enabled = _soundEnabled,
                    done = _doneSoundId,
                    custom = _doneSoundPath,
                    lastPlayed = _lastSoundPlayed,
                },
                connected = _lastPush != DateTime.MinValue && (DateTime.UtcNow - _lastPush).TotalSeconds < 6,
                order = OrderedSessions().Select(session => session.Id).ToList(),
                sessions,
            };
            return JsonSerializer.Serialize(payload);
        }

        return "{\"ok\":true}";
    }
}
