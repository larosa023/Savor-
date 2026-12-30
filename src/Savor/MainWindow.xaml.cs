using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Savor.Core;

namespace Savor;

public partial class MainWindow : Window
{
    readonly AppSettings _settings;
    readonly CaptureEngine _engine;
    readonly ObservableCollection<ClipItem> _clips = new();
    readonly DispatcherTimer _uiTimer;
    readonly PreviewSource _preview = new();
    WriteableBitmap? _previewBitmap;
    bool _previewHasFrame;
    DateTime _lastPreviewStart = DateTime.MinValue;
    AudioMixer? _monitor;
    string? _monitorKey;
    DateTime _lastMonitorTry = DateTime.MinValue;
    double _deskLevel, _micLevel, _deskPeak, _micPeak;
    DateTime _deskPeakAt, _micPeakAt;
    DateTime _lastStatus = DateTime.MinValue;
    TimeSpan _lastCpu;
    DateTime _lastCpuAt = DateTime.UtcNow;
    FrameworkElement? _mainPage;

    HotkeyManager? _hotkeys;
    TrayIcon? _tray;
    List<EncoderChoice> _encoders = new();
    List<DisplayInfo> _displays = new();
    bool _loadingUi;
    bool _captureDirty;
    bool _exiting;
    bool _busy;
    Button? _capturingHotkey;
    Storyboard? _pulseLive, _pulseRec;
    bool _liveAnimating, _recAnimating;

    readonly bool _justUpdated;
    UpdateInfo? _update;
    DispatcherTimer? _updateTimer;
    bool _updating;

    readonly string? _editOnStart;

    public MainWindow(bool startHidden, bool justUpdated = false, string? editOnStart = null)
    {
        _justUpdated = justUpdated;
        _editOnStart = editOnStart;
        InitializeComponent();
        _settings = AppSettings.Load();
        _engine = new CaptureEngine(() => _settings);
        _engine.StateChanged += () => Dispatcher.BeginInvoke(RefreshState);
        _engine.Failed += msg => Dispatcher.BeginInvoke(() => ShowError(msg));
        _engine.GraphicsCaptureFailed += () => Dispatcher.BeginInvoke(() =>
        {
            _settings.GraphicsCapture = false;
            _settings.Save();
            bool was = _loadingUi; _loadingUi = true;
            SelectByTag(CaptureMethodCombo, "dda");
            _loadingUi = was;
            Notify("Capture method changed", "Windows Graphics Capture didn't work on this PC, so Savor went back to Desktop Duplication.", error: true);
        });
        _engine.DirectCaptureDisabled += id => Dispatcher.BeginInvoke(() =>
        {
            if (!_settings.DirectCaptureOff.Contains(id)) { _settings.DirectCaptureOff.Add(id); _settings.Save(); }
        });
        _engine.FramesDropping += n => Dispatcher.BeginInvoke(() => OnFramesDropping(n));
        _engine.SaveStarted += (path, rec) => Dispatcher.Invoke(() => OnSaveStarted(path, rec));
        _engine.GpuRunaway += what => Dispatcher.BeginInvoke(() =>
        {
            SelfLog("GPU guard: " + what);
            bool again = what.Contains("not restarted");
            ToastWindow.Notify(again ? "Capture is using a lot of GPU" : "Capture restarted",
                again ? $"Savor's capture keeps using {what.Replace(" (not restarted again this hour)", "")} of the GPU. Try a lower frame rate or resolution in Settings → Capture, and use Copy diagnostics to send details."
                      : $"Savor's capture was using {what} of the GPU, far more than normal, so it restarted it. Your replay buffer was kept.",
                error: again, icon: again ? null : "restart");
        });
        _engine.MemoryRestarted += mb => Dispatcher.BeginInvoke(() =>
            Notify("Capture restarted", $"Savor's capture engine was using {mb >> 20:N0} MB of memory, so it was restarted in compatibility mode " +
                   "(your replay buffer is kept). If this keeps happening, use Settings → About → Copy diagnostics and send it over.", error: true));
        _engine.Recovered += () => Dispatcher.BeginInvoke(() =>
        {
            HideError();
            if (!IsVisible) ToastWindow.Notify("Capture resumed", "Savor reconnected and is capturing again.", icon: "restart");
        });

        ClipList.ItemsSource = _clips;
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(66) };
        _uiTimer.Tick += (_, _) => Tick();

        SourceInitialized += (_, _) => OnSourceInitialized();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { _editor?.PauseIfPlaying(); StopHover(); ScheduleTrim(); }
            else if (_reloadPending) ReloadClips(); // captures saved while hidden
            UpdatePulses();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) ScheduleTrim();
            UpdatePulses();
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaximizeIcon.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
        Activated += (_, _) => { if (CapturesPage.Visibility == Visibility.Visible) ReloadClips(); UpdatePreview(IsVisible); };
        Deactivated += (_, _) => _deactivatedUtc = DateTime.UtcNow;
        if (!SelectByTag(SortCombo, _settings.ClipSort)) SortCombo.SelectedIndex = 0; // Sort_Changed ignores it: same value
        _mainPage = StudioPage;

        // Make sure the window handle exists even when starting in the tray, so hotkeys work.
        new WindowInteropHelper(this).EnsureHandle();
        _ = InitializeAsync();
    }

    // ===================== startup =====================

    void OnSourceInitialized()
    {
        // never open bigger than the screen's work area
        var wa = SystemParameters.WorkArea;
        if (Height > wa.Height) { Height = wa.Height; Top = wa.Top; }
        if (Width > wa.Width) { Width = wa.Width; Left = wa.Left; }
        MinHeight = Math.Min(MinHeight, wa.Height);
        MinWidth = Math.Min(MinWidth, wa.Width);
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1, round = 2;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));   // immersive dark mode
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));  // Win11 rounded corners
    }

    async Task InitializeAsync()
    {
        _pulseLive = (Storyboard)FindResource("PulseLive");
        _pulseRec = (Storyboard)FindResource("PulseRec");

        _tray = new TrayIcon();
        _tray.ShowRequested += ShowFromTray;
        _tray.ToggleBufferRequested += () => _ = ToggleBufferAsync();
        _tray.SaveClipRequested += () => _ = SaveClipAsync();
        _tray.ToggleRecordRequested += () => _ = ToggleRecordAsync();
        _tray.OpenFolderRequested += OpenOutputFolder;
        _tray.ExitRequested += () => _ = ExitAsync();

        System.Threading.Tasks.Task.Run(ClipAudio.CleanTemp);
        RefreshWhatsNewDot();
        _hotkeys = new HotkeyManager(this);
        RegisterHotkeys();

        _displays = Displays.Get();
        _engine.Display = _displays.FirstOrDefault(d => d.OutputIndex == _settings.DisplayIndex) ?? _displays.FirstOrDefault();

        LoadSettingsIntoUi();
        LoadStudioUi();
        ReloadClips();
        RefreshState();
        _uiTimer.Start();

        CaptureInfo.Text = "Getting ready…";
        if (!await Ffmpeg.EnsureAsync())
        {
            CaptureInfo.Text = "FFmpeg missing";
            ShowError("Savor couldn't unpack its capture engine. Check that %LOCALAPPDATA% is writable, or put ffmpeg.exe next to Savor.exe, then restart.");
            BufferToggle.IsEnabled = false;
            RecordButton.IsEnabled = false;
            return;
        }

        IsleLink.Start(() => _settings.ShowOnIsle);
        if (_justUpdated) Notify($"Updated to Savor {Updater.Current}", "You're on the latest version.");
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _updateTimer.Tick += (_, _) => _ = CheckForUpdatesAsync(userInitiated: false);
        _updateTimer.Start();
        _ = CheckForUpdatesAsync(userInitiated: false);

        if (Environment.GetEnvironmentVariable("SAVOR_SELFTEST_AUDIO") == "1") _ = SelfTestAppAudioAsync();
        if (Environment.GetEnvironmentVariable("SAVOR_SELFTEST_AUDIO") == "1")
            _ = Dispatcher.BeginInvoke(async () => { await Task.Delay(30000); WhatsNew_Click(this, new RoutedEventArgs()); });

        await DetectEncodersAsync(force: false);
        SelfLog("encoder: " + EncoderDescription().Replace("\n", " | "));
        foreach (var f in _encoderFailures) SelfLog($"probe failure [{f.Key}]: {f.Value.Replace('\n', ' ')}");
        _ = EnforceStorageAsync();
        if (_editOnStart != null) _ = Dispatcher.BeginInvoke(() => OpenEditor(_editOnStart), DispatcherPriority.Loaded);
        if (_editOnStart != null && Environment.GetEnvironmentVariable("SAVOR_SELFTEST") == "1")
            _ = SelfTestDropdownsAsync();

        if (_settings.StartBufferOnLaunch && _engine.Encoder != null)
            await ToggleBufferAsync(forceOn: true);

        if (Environment.GetEnvironmentVariable("SAVOR_SELFTEST_TRAY") == "1")
        {
            await Task.Delay(8000);
            SelfLog("tray test: hiding to tray (like the X button)");
            Hide();
        }
    }

    Dictionary<string, string> _encoderFailures = new();

    async Task DetectEncodersAsync(bool force)
    {
        // re-detect when FFmpeg or a graphics driver changes (e.g. after updating drivers to fix GPU encoding)
        var stamp = Ffmpeg.Stamp() + "|" + GpuInfo.Stamp();
        if (!force && _settings.EncoderCache is { } cache && cache.FfmpegStamp == stamp && cache.Working.Count > 0)
        {
            _encoders = Ffmpeg.FromCache(cache);
            _encoderFailures = cache.Failures ?? new();
        }
        else
        {
            CaptureInfo.Text = "Detecting encoders…";
            BufferToggle.IsEnabled = false;
            RecordButton.IsEnabled = false;
            var progress = new Progress<string>(s => CaptureInfo.Text = s);
            _encoders = await Task.Run(() => Ffmpeg.ProbeAsync(progress));
            lock (Ffmpeg.LastProbeFailures) _encoderFailures = new(Ffmpeg.LastProbeFailures);
            _settings.EncoderCache = new EncoderCache { FfmpegStamp = stamp, Working = _encoders.Select(e => e.Key).ToList(), Failures = _encoderFailures };
            _settings.Save();
            BufferToggle.IsEnabled = true;
            RecordButton.IsEnabled = true;
        }

        _engine.Encoder = Ffmpeg.Pick(_encoders, _settings.EncoderId, _settings.DirectCaptureOff);
        if (_settings.AudioSyncCorrectionFor < 2)
        {
            // measured before 0.9.12, when screen frames could be held back and stamped late: no longer valid
            _settings.AudioSyncCorrection = 0;
            _settings.AudioSyncCorrectionFor = 2;
            _settings.Save();
        }
        _engine.AudioSyncCorrection = _settings.AudioSyncCorrection;
        _engine.GpuGuardEnabled = _settings.GpuGuard;
        try { await PrepareScaleAsync(); } catch { _engine.GpuScale = false; }
        bool gfx = await Ffmpeg.HasGraphicsCaptureAsync();
        CaptureMethodRow.Visibility = gfx ? Visibility.Visible : Visibility.Collapsed;
        _engine.UseGraphicsCapture = gfx && _settings.GraphicsCapture;
        if (_engine.Encoder == null)
        {
            ShowError("No working video encoder was found. Make sure your graphics drivers are up to date, then use Settings → Encoder → re-detect.");
            BufferToggle.IsEnabled = false;
            RecordButton.IsEnabled = false;
        }
        PopulateEncoderCombo();
        RefreshState();
    }

    // ===================== core actions =====================

    async Task ToggleBufferAsync(bool? forceOn = null)
    {
        bool on = forceOn ?? !_engine.BufferActive;
        try
        {
            if (on) await _engine.StartBufferAsync();
            else await _engine.StopBufferAsync();
            HideError();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        RefreshState();
    }

    /// <summary>The shortcut that started the current save, shown pressing in on the notification (null: saved by a click).</summary>
    string? _saveKeys;

    async Task SaveClipAsync(bool viaHotkey = false)
    {
        SelfLog($"save clip requested (window visible={IsVisible}, buffer={_engine.BufferActive}, running={_engine.IsRunning})");
        if (_busy) return;
        if (!_engine.BufferActive)
        {
            Notify("Replay buffer is off", "Turn it on first, then save a clip.", error: true);
            return;
        }
        _busy = true;
        _saveKeys = viaHotkey ? _settings.SaveClipHotkey.ToString() : null;
        SaveClipText.Text = "Saving…";
        SaveClipButton.IsEnabled = false;
        try
        {
            var path = await _engine.SaveReplayAsync();
            SelfLog("save clip result: " + (path ?? "null"));
            if (path != null) OnSaved(path, recording: false);
            else { FinishEarlySave(null); Notify("Couldn't save clip", "Give the buffer a moment to fill up, then try again.", error: true); }
        }
        catch (Exception ex) { FinishEarlySave(null); Notify("Couldn't save clip", ex.Message, error: true); }
        finally
        {
            _busy = false;
            SaveClipText.Text = "Save clip";
            RefreshState();
        }
    }

    async Task ToggleRecordAsync()
    {
        try
        {
            if (_engine.Recording)
            {
                RecordText.Text = "Finishing…";
                RecordButton.IsEnabled = false;
                var path = await _engine.StopRecordingAsync();
                if (path != null) OnSaved(path, recording: true);
                else { FinishEarlySave(null); Notify("Recording failed", "Nothing could be written. Check Settings → Output.", error: true); }
                if (_captureDirty) await ApplyCaptureChangesAsync();
            }
            else
            {
                long free = Math.Min(Storage.FreeBytes(_settings.OutputFolder), Storage.FreeBytes(_engine.BufferDir));
                if (free < Storage.CriticalSpaceBytes)
                {
                    ShowError($"Not enough disk space to record ({Storage.Gb(free)} left).");
                    return;
                }
                await _engine.StartRecordingAsync();
                HideError();
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            RecordButton.IsEnabled = _engine.Encoder != null;
            RefreshState();
        }
    }

    // ----- instant save confirmation -----
    // The chime and "Clip saved" come the moment a save starts (the footage is already in the buffer); writing the file
    // finishes a moment later. Edit / click on the notification wait for it if it isn't done yet.
    string? _earlyPath;
    TaskCompletionSource<string?>? _earlyDone;

    void OnSaveStarted(string path, bool recording)
    {
        _earlyPath = null;
        if (IsleLink.Active) return; // Isle shows its own card, with a thumbnail, once the file exists
        _earlyPath = path;
        _earlyDone = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_settings.PlaySaveSound) Chime.Play(_settings.SaveSoundVolume);
        if (_settings.ShowNotifications)
            ToastWindow.Notify(recording ? "Recording saved" : "Clip saved", Path.GetFileName(path),
                onClick: () => WhenWritten(path, Reveal), actionText: "Edit", action: () => WhenWritten(path, EditFromToast), skipIsle: true, icon: "saved",
                keys: recording ? null : _saveKeys);
    }

    /// <summary>Runs an action on the saved file now, or as soon as it has been written.</summary>
    void WhenWritten(string path, Action<string> act)
    {
        var done = _earlyDone;
        if (done == null || done.Task.IsCompleted) { if (File.Exists(path)) act(path); return; }
        _ = done.Task.ContinueWith(t => { if (t.Result == path) Dispatcher.BeginInvoke(() => act(path)); });
    }

    void FinishEarlySave(string? path)
    {
        _earlyDone?.TrySetResult(path);
        _earlyPath = null;
    }

    /// <summary>A capture that should pop into the Captures grid when its card first appears.</summary>
    string? _popPath;

    /// <summary>New capture's card: grows into place (hub: "Clip lands in library").</summary>
    void Card_Loaded(object sender, RoutedEventArgs e)
    {
        if (_popPath != null && sender is FrameworkElement { Tag: ClipItem c } card && c.FilePath == _popPath)
        {
            _popPath = null;
            Anim.PopIn(card, 0.86, 380, 60);
        }
    }

    /// <summary>Cards of captures about to be removed shrink away first (hub: "Storage limit trims").</summary>
    async Task AnimateOutAsync(IEnumerable<string> paths)
    {
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var c in _clips)
            if (set.Contains(c.FilePath) && ClipList.ItemContainerGenerator.ContainerFromItem(c) is UIElement el && el.IsVisible)
            {
                Anim.ShrinkOut(el);
                n++;
            }
        if (n > 0) await Task.Delay(230);
    }

    void OnSaved(string path, bool recording)
    {
        bool confirmed = _earlyPath == path; // chime and notification already given when the save started
        FinishEarlySave(path);
        _popPath = path;
        if (confirmed)
        {
            ReloadClips();
            FlyToCaptures();
            _ = EnforceStorageAsync(path);
            return;
        }
        if (_settings.PlaySaveSound) Chime.Play(_settings.SaveSoundVolume);
        ReloadClips();
        if (_settings.ShowNotifications &&
            !IsleLink.Saved(path, recording, () => EditFromToast(path), () => Reveal(path), () => Library.ThumbFor(path)))
            ToastWindow.Notify(recording ? "Recording saved" : "Clip saved", Path.GetFileName(path),
                onClick: () => Reveal(path), actionText: "Edit", action: () => EditFromToast(path), skipIsle: true, icon: "saved",
                keys: recording ? null : _saveKeys);
        FlyToCaptures();
        _ = EnforceStorageAsync(path);
    }

    /// <summary>
    /// With Studio on screen, a copy of the preview shrinks into the Captures tab and the count there bumps (hub: "Clip
    /// flies to library"). One short animation on one element; skipped whenever Savor isn't visible.
    /// </summary>
    void FlyToCaptures()
    {
        if (!IsVisible || WindowState == WindowState.Minimized || StudioPage.Visibility != Visibility.Visible) return;
        if (PreviewFrame.ActualWidth < 40 || CapturesTab.ActualWidth < 1) return;
        try
        {
            var from = PreviewFrame.TransformToVisual(FxLayer).TransformBounds(new Rect(PreviewFrame.RenderSize));
            var tab = CapturesTab.TransformToVisual(FxLayer).TransformBounds(new Rect(CapturesTab.RenderSize));
            Brush fill = (Brush)FindResource("AccentBrush");
            if (PreviewBrush.ImageSource is System.Windows.Media.Imaging.BitmapSource bmp && PreviewPlaceholder.Visibility != Visibility.Visible)
            {
                var copy = bmp is System.Windows.Media.Imaging.WriteableBitmap wb ? (ImageSource)wb.Clone() : bmp; // the preview keeps updating
                var b = new ImageBrush(copy) { Stretch = Stretch.UniformToFill };
                b.Freeze();
                fill = b;
            }
            var card = new Border { Width = from.Width, Height = from.Height, CornerRadius = new CornerRadius(14), Background = fill, Opacity = 0.95 };
            Canvas.SetLeft(card, from.X);
            Canvas.SetTop(card, from.Y);
            double scale = Math.Max(0.04, 26 / from.Height);
            var sc = new ScaleTransform();
            var tr = new TranslateTransform();
            card.RenderTransform = new TransformGroup { Children = { sc, tr } };
            FxLayer.Children.Add(card);
            var dur = TimeSpan.FromMilliseconds(620);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            double tx = tab.X + tab.Width / 2 - from.X - from.Width * scale / 2;
            double ty = tab.Y + tab.Height / 2 - from.Y - from.Height * scale / 2;
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, dur) { EasingFunction = ease });
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, dur) { EasingFunction = ease });
            tr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(tx, dur) { EasingFunction = ease });
            var y = new DoubleAnimation(ty, dur) { EasingFunction = ease };
            tr.BeginAnimation(TranslateTransform.YProperty, y);
            var fade = new DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(430))));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(dur)));
            fade.Completed += (_, _) => { FxLayer.Children.Remove(card); Anim.Bump(ClipCount, 1.5); };
            card.BeginAnimation(OpacityProperty, fade);
        }
        catch (Exception ex) { SelfLog("fly animation: " + ex.Message); }
    }

    /// <summary>"Edit" on the saved toast: bring Savor up with the capture open in the editor.</summary>
    void EditFromToast(string path)
    {
        ShowFromTray();
        if (_editor is { IsBusy: true })
        {
            Notify("Export in progress", "Open the clip once the current export has finished.");
            return;
        }
        if (SettingsPage.Visibility == Visibility.Visible)
        {
            if (_capturingHotkey != null) EndHotkeyCapture();
            SettingsPage.Visibility = Visibility.Collapsed;
            _ = ApplyCaptureChangesAsync();
        }
        OpenEditor(path);
    }

    // ===================== markers =====================

    void AddMarker()
    {
        if (_engine.AddMarker())
        {
            SelfLog("marker added");
            if (_settings.ShowNotifications)
                ToastWindow.Notify("Marker added", _engine.Recording
                    ? $"At {FormatElapsed(DateTime.UtcNow - _engine.RecordingStartedUtc)} in your recording."
                    : "It will show on the timeline of your next clip.", icon: "marker");
        }
        else Notify("Nothing to mark", "Turn on the replay buffer or start recording first.", error: true);
    }

    // ===================== screenshots =====================

    bool _shooting;

    async Task TakeScreenshotAsync()
    {
        if (_shooting) return; // one at a time (key repeat)
        _shooting = true;
        try
        {
            var path = await _engine.TakeScreenshotAsync();
            if (path == null)
            {
                Notify("Screenshot failed", "Savor couldn't grab the screen. Check Settings → Capture → Display.", error: true);
                return;
            }
            SelfLog("screenshot " + Path.GetFileName(path));
            if (_settings.PlaySaveSound) Chime.Play(_settings.SaveSoundVolume);
            if (IsVisible && StudioPage.Visibility == Visibility.Visible)
                PreviewFlash.BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, 0, TimeSpan.FromMilliseconds(380)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            ReloadClips();
            if (_settings.ShowNotifications)
                ToastWindow.Notify("Screenshot saved", Path.GetFileName(path),
                    onClick: () => Reveal(path), actionText: "Open", action: () => OpenFile(path), skipIsle: true, icon: "shot");
            _popPath = path;
            _ = EnforceStorageAsync(path);
        }
        catch (Exception ex) { LogError("Screenshot", ex); Notify("Screenshot failed", ex.Message, error: true); }
        finally { _shooting = false; }
    }

    static string FormatElapsed(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    // ===================== storage =====================

    async Task EnforceStorageAsync(string? keep = null)
    {
        if (_settings.StorageLimitGb <= 0) return;
        var folder = _settings.OutputFolder;
        int limit = _settings.StorageLimitGb;
        var (deleted, freed) = await Task.Run(() => Storage.Enforce(folder, limit, keep));
        if (deleted > 0)
        {
            ReloadClips();
            Notify("Storage limit reached", $"Removed {deleted} old capture{(deleted == 1 ? "" : "s")} ({Storage.Gb(freed)}) to stay under {limit} GB.");
        }
    }

    bool _lowSpaceWarned;
    DateTime _lastSpaceCheck = DateTime.MinValue;

    /// <summary>Every 10 s while capturing: warn when the disk is getting full, stop safely before it's full.</summary>
    void CheckDiskSpace()
    {
        if (!_engine.IsRunning || (DateTime.UtcNow - _lastSpaceCheck).TotalSeconds < 10) return;
        _lastSpaceCheck = DateTime.UtcNow;
        long outFree = Storage.FreeBytes(_settings.OutputFolder);
        long bufFree = Storage.FreeBytes(_engine.BufferDir);
        long free = Math.Min(outFree, bufFree);

        if (free < Storage.CriticalSpaceBytes)
        {
            if (_engine.Recording)
            {
                _ = ToggleRecordAsync(); // stops and saves what's recorded so far
                ShowError($"Your drive is almost full ({Storage.Gb(free)} left), so the recording was stopped and saved. Free up space or set a storage limit in Settings → Output.");
            }
            else if (_engine.BufferActive)
            {
                _ = ToggleBufferAsync(forceOn: false);
                ShowError($"Your drive is almost full ({Storage.Gb(free)} left), so the replay buffer was turned off.");
            }
            return;
        }
        if (free < Storage.LowSpaceWarnBytes && !_lowSpaceWarned)
        {
            _lowSpaceWarned = true;
            Notify("Running low on disk space", $"{Storage.Gb(free)} left on the drive Savor saves to.", error: true);
        }
        else if (free > Storage.LowSpaceWarnBytes * 2) _lowSpaceWarned = false;
    }

    void Storage_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.StorageLimitGb = SelectedTag<int>(StorageCombo);
        _settings.Save();
        UpdateStorageDesc();
        _ = EnforceStorageAsync();
    }

    void UpdateStorageDesc()
    {
        long used = Storage.UsedBytes(_settings.OutputFolder);
        StorageDesc.Text = _settings.StorageLimitGb > 0
            ? $"Using {Storage.Gb(used)} of {_settings.StorageLimitGb} GB. When it's over, the oldest captures are deleted permanently."
            : $"Using {Storage.Gb(used)}. Set a limit to have the oldest captures deleted automatically.";
    }

    void Notify(string title, string body, bool error = false, Action? onClick = null) =>
        ToastWindow.Notify(title, body, error, onClick);

    // ===================== UI state =====================

    void RefreshState()
    {
        bool buffer = _engine.BufferActive, rec = _engine.Recording;
        SyncIsle();

        _loadingUi = true;
        BufferToggle.IsChecked = buffer;
        _loadingUi = false;

        if (buffer != _bufferOn)
        {
            // buffer just turned on: a ring fills until it holds a full clip (or off: back to the grey dot)
            _bufferOn = buffer;
            _bufferFull = false;
            _ringSecond = -1;
        }
        bool filling = buffer && !_bufferFull;
        BufferRing.Visibility = BufferRingTrack.Visibility = filling ? Visibility.Visible : Visibility.Collapsed;
        BufferDot.Visibility = filling ? Visibility.Collapsed : Visibility.Visible;
        if (filling) UpdateBufferRing(force: true);
        else BufferStatus.Text = buffer ? "Ready" : "Off";
        BufferDot.Fill = (Brush)FindResource(buffer ? "LiveBrush" : "FaintBrush");
        bool pulseLive = buffer && _bufferFull;
        if (pulseLive != _liveAnimating)
        {
            _liveAnimating = pulseLive;
            if (pulseLive) _pulseLive?.Begin(this, true); else { _pulseLive?.Stop(this); BufferDotHalo.Opacity = 0; }
        }
        BufferHint.Text = buffer
            ? $"Holding the last {FormatSeconds(_settings.ReplaySeconds)}. Press {_settings.SaveClipHotkey} anytime to save it."
            : $"Keeps the last {FormatSeconds(_settings.ReplaySeconds)} of your screen ready to save as a clip.";
        if (!_busy) SaveClipButton.IsEnabled = buffer;

        RecordText.Text = rec ? "Stop recording" : "Start recording";
        RecordIcon.Text = rec ? "" : "";
        RecDot.Fill = (Brush)FindResource(rec ? "RecBrush" : "FaintBrush");
        if (rec != _recAnimating)
        {
            _recAnimating = rec;
            if (rec) { _pulseRec?.Begin(this, true); Anim.PopIn(HeaderRecBadge, 0.6, 320); }
            else _pulseRec?.Stop(this);
        }
        UpdatePulses();
        HeaderRecBadge.Visibility = rec ? Visibility.Visible : Visibility.Collapsed;
        if (!rec) RecTimer.Text = "00:00:00";

        SaveClipHotkeyText.Text = _settings.SaveClipHotkey.ToString();
        RecordHotkeyText.Text = _settings.RecordHotkey.ToString();
        EmptyHint.Text = $"Turn on the replay buffer, then press {_settings.SaveClipHotkey} to save a clip.";

        var enc = _engine.Encoder;
        var disp = _engine.Display;
        if (enc != null)
        {
            var parts = new List<string>();
            if (disp != null) parts.Add($"Display {disp.OutputIndex + 1}");
            parts.Add($"{_settings.Fps} fps");
            parts.Add(enc.Name);
            parts.Add(_settings.Quality.ToString());
            CaptureInfo.Text = string.Join("  ·  ", parts);
        }

        PreviewBufferChip.Visibility = buffer ? Visibility.Visible : Visibility.Collapsed;
        PreviewBufferText.Text = "REPLAY " + FormatShort(_settings.ReplaySeconds);
        PreviewRecChip.Visibility = rec ? Visibility.Visible : Visibility.Collapsed;
        StatusDot.Fill = (Brush)FindResource(rec ? "RecBrush" : _engine.IsRunning ? "LiveBrush" : "FaintBrush");
        _tray?.Update(buffer, rec);
        // red dot on the taskbar icon while anything is capturing
        bool live = buffer || rec;
        TaskbarInfo.Overlay = live ? (ImageSource)FindResource("LiveOverlay") : null;
        TaskbarInfo.Description = rec ? "Savor — recording" : buffer ? "Savor — replay buffer on" : "Savor";
        UpdateTrackLabels();
    }

    bool _bufferOn, _bufferFull;
    int _ringSecond = -1;

    /// <summary>
    /// The replay buffer's ring: closes as clip time builds up, then turns into the live dot ("Ready") once a full clip is
    /// held. Only drawn while Studio is on screen; it stops updating once full.
    /// </summary>
    void UpdateBufferRing(bool force = false)
    {
        if (!_bufferOn || _bufferFull) return;
        double total = Math.Max(1, _settings.ReplaySeconds);
        double have = Math.Max(0, (DateTime.UtcNow - _engine.BufferSinceUtc).TotalSeconds);
        if (have >= total)
        {
            _bufferFull = true;
            BufferRing.Visibility = BufferRingTrack.Visibility = Visibility.Collapsed;
            BufferDot.Visibility = Visibility.Visible;
            BufferStatus.Text = "Ready";
            Anim.PopIn(BufferDot, 0.3, 360);
            _liveAnimating = true;
            _pulseLive?.Begin(this, true);
            UpdatePulses();
            return;
        }
        BufferRing.Data = Anim.Arc(16, 2.5, have / total);
        int sec = (int)have;
        if (sec != _ringSecond || force)
        {
            _ringSecond = sec;
            BufferStatus.Text = $"Filling {sec / 60}:{sec % 60:00}";
        }
    }

    /// <summary>Looping pulses (live dot, recording ripple) run only while Savor's window is actually shown.</summary>
    void UpdatePulses()
    {
        bool shown = IsVisible && WindowState != WindowState.Minimized;
        foreach (var (sb, on) in new[] { (_pulseLive, _liveAnimating), (_pulseRec, _recAnimating) })
        {
            if (sb == null || !on) continue;
            if (shown) sb.Resume(this); else sb.Pause(this);
        }
    }

    /// <summary>Keeps Isle's "Recording" card in step (also picks Isle up if it starts mid-recording).</summary>
    void SyncIsle() => IsleLink.Recording(_engine.Recording, _engine.RecordingStartedUtc,
        stop: () => { if (_engine.Recording) _ = ToggleRecordAsync(); },
        marker: AddMarker);

    int _isleTicks;

    void Tick()
    {
        if (_engine.Recording && ++_isleTicks % 15 == 0) SyncIsle();
        if (_engine.Recording)
        {
            var t = DateTime.UtcNow - _engine.RecordingStartedUtc;
            RecTimer.Text = t.ToString(@"hh\:mm\:ss");
            var shortT = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
            HeaderRecText.Text = "REC " + shortT;
            PreviewRecText.Text = "REC " + shortT;
        }

        CheckDiskSpace(); // runs even while hidden in the tray (throttled to every 10 s)
        bool shown = IsVisible && WindowState != WindowState.Minimized;
        if (shown && _bufferOn && !_bufferFull && StudioPage.Visibility == Visibility.Visible) UpdateBufferRing();
        // studio meters/preview only need per-frame updates on the Studio page; the editor drives its own
        SetRenderHook(shown && StudioPage.Visibility == Visibility.Visible);
        // in the tray Savor only needs to check things about once a second
        var interval = TimeSpan.FromMilliseconds(shown ? 66 : 1000);
        if (_uiTimer.Interval != interval) _uiTimer.Interval = interval;
        UpdatePreview(shown);
        UpdateMonitor(shown);
        if (!shown) return;

        if (_settingsDirty && (DateTime.UtcNow - _settingsDirtyAt).TotalMilliseconds > 400)
        {
            _settingsDirty = false;
            _settings.Save();
        }

        if ((DateTime.UtcNow - _lastStatus).TotalSeconds >= 1) UpdateStatus();
    }

    bool _settingsDirty;
    DateTime _settingsDirtyAt;
    DateTime _lastMeterFrame = DateTime.UtcNow;

    /// <summary>Saves settings shortly after the last change instead of on every slider tick.</summary>
    void SaveSoon()
    {
        _settingsDirty = true;
        _settingsDirtyAt = DateTime.UtcNow;
    }

    void UpdateMeters()
    {
        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastMeterFrame).TotalSeconds, 0, 0.1);
        _lastMeterFrame = now;
        var mixer = _engine.IsRunning && _engine.Mixer != null ? _engine.Mixer : _monitor;
        UpdateMeter(DeskMaskScale, DeskPeakX, DeskMask, mixer?.TakeDesktopPeak() ?? 0, dt, now, ref _deskLevel, ref _deskPeak, ref _deskPeakAt);
        UpdateMeter(MicMaskScale, MicPeakX, MicMask, mixer?.TakeMicPeak() ?? 0, dt, now, ref _micLevel, ref _micPeak, ref _micPeakAt);
        foreach (var r in _appRows)
        {
            var live = mixer?.Apps.FirstOrDefault(a => a.Exe.Equals(r.S.Exe, StringComparison.OrdinalIgnoreCase));
            UpdateMeter(r.MaskScale, r.PeakX, r.Mask, live?.TakePeak() ?? 0, dt, now, ref r.Level, ref r.Peak, ref r.PeakAt);
        }
    }

    static void UpdateMeter(ScaleTransform mask, TranslateTransform peakX, FrameworkElement host, float level, double dt, DateTime now,
                            ref double cur, ref double peak, ref DateTime peakAt)
    {
        // map -60..0 dBFS onto the bar; instant attack, ~25 dB/s release (like OBS)
        double db = level > 0.000001 ? 20 * Math.Log10(level) : -100;
        double target = Math.Clamp((db + 60) / 60, 0, 1);
        cur = target >= cur ? target : Math.Max(target, cur - dt * 0.42);
        if (cur >= peak) { peak = cur; peakAt = now; }
        else if ((now - peakAt).TotalSeconds > 1.5) peak = Math.Max(cur, peak - dt * 0.35);

        double w = host.ActualWidth;
        mask.ScaleX = 1 - cur;                        // transforms only: no layout pass per frame
        peakX.X = Math.Max(0, peak * w - 2);
    }

    // ----- live preview -----

    bool _previewGpuFailed;
    bool _previewWanted;
    bool _renderHooked;
    bool _previewIdle;

    /// <summary>
    /// Per-frame updates (meters, live preview) only while the window is on screen. An attached
    /// CompositionTarget.Rendering handler keeps WPF redrawing every frame, so it's removed when hidden.
    /// </summary>
    void SetRenderHook(bool on)
    {
        if (on == _renderHooked) return;
        if (on) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
        _renderHooked = on;
    }

    DateTime _deactivatedUtc = DateTime.MinValue;
    DateTime _coverCheckedUtc;
    bool _covered;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    static extern int DwmGetRect(IntPtr hWnd, int attr, out RECT rect, int size);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    static RECT BoundsOf(IntPtr h)
    {
        // the visible frame (without the invisible resize borders); falls back to the plain window rect
        if (DwmGetRect(h, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var r, Marshal.SizeOf<RECT>()) == 0) return r;
        GetWindowRect(h, out r);
        return r;
    }

    /// <summary>
    /// True when the active window (from another app) sits over all of Savor's window: a fullscreen game, a
    /// maximised browser. Checked at most twice a second; a few Win32 calls, nothing more.
    /// </summary>
    bool CoveredByForeground()
    {
        if ((DateTime.UtcNow - _coverCheckedUtc).TotalMilliseconds < 500) return _covered;
        _coverCheckedUtc = DateTime.UtcNow;
        try
        {
            var fg = GetForegroundWindow();
            var me = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (fg == IntPtr.Zero || fg == me) return _covered = false;
            GetWindowThreadProcessId(fg, out var pid);
            if (pid == (uint)Environment.ProcessId) return _covered = false; // the editor or a notification
            var a = BoundsOf(fg);
            var b = BoundsOf(me);
            const int slack = 8;
            return _covered = a.Left <= b.Left + slack && a.Top <= b.Top + slack && a.Right >= b.Right - slack && a.Bottom >= b.Bottom - slack;
        }
        catch { return _covered = false; }
    }
    bool _previewResuming; // coming back from a background pause: keep showing the last frame until new ones arrive

    void UpdatePreview(bool shown)
    {
        var d = _engine.Display;
        var enc = _engine.Encoder;
        // Savor covered (a game or another full-size window on top of it for a couple of seconds): pause, keeping the
        // last frame. Merely clicking another window while Savor is still in view keeps the preview live.
        bool background = !IsActive && DateTime.UtcNow - _deactivatedUtc > TimeSpan.FromSeconds(2) && CoveredByForeground();
        _previewWanted = shown && !background && _settings.ShowPreview && StudioPage.Visibility == Visibility.Visible
                         && d != null && enc != null && Ffmpeg.Path != null;
        if (_previewWanted) _previewIdle = false;
        if (!_previewWanted)
        {
            if (_previewIdle) return; // already cleaned up; nothing to do every tick
            _previewIdle = true;
            if (_preview.IsRunning) _preview.Stop();
            if (background && shown && _previewHasFrame && _settings.ShowPreview)
            {
                // leave the last picture up, just show it's not live
                PreviewLiveDot.Fill = (Brush)FindResource("FaintBrush");
                _lastPreviewStart = DateTime.MinValue; // resume right away when Savor is used again
                _previewResuming = true;
                return;
            }
            _previewHasFrame = false;
            PreviewBrush.ImageSource = null;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewPlaceholderText.Text = !_settings.ShowPreview ? "Preview hidden — capture keeps running"
                : enc == null ? "Waiting for encoder…" : "Preview paused";
            PreviewLiveDot.Fill = (Brush)FindResource("FaintBrush");
            return;
        }


        // GPU downscale isn't available on every driver/ffmpeg: fall back if it produced nothing.
        if (_preview.GpuScale && _preview.FramesReceived == 0 &&
            (_preview.HasExited || (DateTime.UtcNow - _preview.StartedUtc).TotalSeconds > 4))
        {
            _previewGpuFailed = true;
            _preview.Stop();
            _lastPreviewStart = DateTime.MinValue;
        }

        // size the stream to the on-screen box (in physical pixels)
        var dpi = VisualTreeHelper.GetDpi(PreviewFrame);
        var (w, h) = PreviewSource.FitSize(d!, PreviewFrame.ActualWidth * dpi.DpiScaleX, PreviewFrame.ActualHeight * dpi.DpiScaleY);
        bool sizeChanged = _preview.IsRunning && (Math.Abs(w - _preview.Width) > _preview.Width * 0.2);
        int previewFps = PreviewSource.RateFor(_settings.Fps);
        var key = PreviewSource.MakeKey(d!, enc!, _settings.CaptureCursor, sizeChanged ? w : _preview.Width, sizeChanged ? h : _preview.Height, previewFps);

        if ((!_preview.IsRunning || _preview.Key != key) && (DateTime.UtcNow - _lastPreviewStart).TotalSeconds > 1.5)
        {
            _lastPreviewStart = DateTime.UtcNow;
            _preview.Start(d!, enc!, _settings.CaptureCursor, w, h, gpuScale: !_previewGpuFailed, fps: previewFps);
            bool keep = _previewResuming && _previewHasFrame && _previewBitmap is { } old && old.PixelWidth == w && old.PixelHeight == h;
            _previewResuming = false;
            if (!keep)
            {
                _previewBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                RenderOptions.SetBitmapScalingMode(PreviewBrush, BitmapScalingMode.Linear);
                PreviewBrush.ImageSource = _previewBitmap;
                _previewHasFrame = false;
            }
            else PreviewLiveDot.Fill = (Brush)FindResource("LiveBrush");
            PreviewLabel.Text = $"Display {d!.OutputIndex + 1}  ·  {d.Width}×{d.Height}";
        }

        if (!_previewHasFrame)
        {
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewPlaceholderText.Text = "Starting preview…";
        }
    }

    /// <summary>Runs once per screen refresh; pushes the newest preview frame, if any.</summary>
    void OnRendering(object? sender, EventArgs e)
    {
        if (IsVisible && WindowState != WindowState.Minimized) UpdateMeters();
        if (!_previewWanted) return;
        var bmp = _previewBitmap;
        if (bmp == null) return;
        bool got = _preview.TryTakeFrame(buf =>
        {
            if (buf.Length == bmp.PixelWidth * bmp.PixelHeight * 4)
                bmp.WritePixels(new Int32Rect(0, 0, bmp.PixelWidth, bmp.PixelHeight), buf, bmp.PixelWidth * 4, 0);
        });
        if (got && !_previewHasFrame)
        {
            _previewHasFrame = true;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            PreviewLiveDot.Fill = (Brush)FindResource("LiveBrush");
        }
    }

    void TogglePreview_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowPreview = !_settings.ShowPreview;
        _settings.Save();
        PreviewEyeIcon.Text = _settings.ShowPreview ? "\uE7B3" : "\uED1A";
    }

    // ----- audio monitoring when not capturing -----

    void UpdateMonitor(bool shown)
    {
        bool anyAudio = _settings.DesktopAudio || !string.IsNullOrEmpty(_settings.MicDeviceId) || _settings.AppTracks.Count > 0;
        bool want = shown && !_engine.IsRunning && anyAudio;
        string key = $"{_settings.DesktopAudio}|{_settings.MicDeviceId}|{_settings.SeparateAudioTracks}|" +
                     string.Join(",", _settings.AppTracks.Select(a => a.Exe));
        if (!want || key != _monitorKey)
        {
            if (_monitor != null)
            {
                try { _monitor.Dispose(); } catch { }
                _monitor = null;
            }
            _monitorKey = null;
        }
        if (want && _monitor == null && (DateTime.UtcNow - _lastMonitorTry).TotalSeconds > 5)
        {
            _lastMonitorTry = DateTime.UtcNow;
            try
            {
                _monitor = new AudioMixer(_settings.DesktopAudio, _settings.DesktopVolume, _settings.MicDeviceId, _settings.MicVolume,
                                          _settings.SeparateAudioTracks ? _settings.AppTracks : null)
                {
                    SeparateTracks = _settings.SeparateAudioTracks,
                    DesktopMuted = _settings.DesktopMuted,
                    MicMuted = _settings.MicMuted,
                };
                var mon = _monitor;
                mon.DeviceLost += () => Dispatcher.BeginInvoke(() =>
                {
                    // output device changed: rebuild the level meters on the new device shortly
                    if (!ReferenceEquals(_monitor, mon)) return;
                    try { mon.Dispose(); } catch { }
                    _monitor = null;
                    _lastMonitorTry = DateTime.UtcNow.AddSeconds(-4);
                });
                _monitor.Start();
                _monitorKey = key;
            }
            catch
            {
                try { _monitor?.Dispose(); } catch { }
                _monitor = null;
            }
        }
    }

    // ----- status bar -----

    void UpdateStatus()
    {
        UpdateAppStatus();
        _lastStatus = DateTime.UtcNow;
        var cpuNow = _engine.CpuTime + _preview.CpuTime;
        try { cpuNow += Process.GetCurrentProcess().TotalProcessorTime; } catch { }
        var now = DateTime.UtcNow;
        double wall = (now - _lastCpuAt).TotalSeconds;
        double pct = wall > 0 ? Math.Max(0, (cpuNow - _lastCpu).TotalSeconds) / wall / Environment.ProcessorCount * 100 : 0;
        _lastCpu = cpuNow;
        _lastCpuAt = now;

        string disk = "";
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_settings.OutputFolder));
            if (!string.IsNullOrEmpty(root))
            {
                var free = new DriveInfo(root).AvailableFreeSpace;
                disk = $"  ·  {free / (double)(1L << 30):0} GB free";
            }
        }
        catch { }
        string state = _engine.Recording ? "Recording" : _engine.BufferActive ? "Replay buffer live" : "Idle";
        StatusRight.Text = $"{state}  ·  CPU {pct:0.0}%{disk}";
    }

    // ----- studio panels -----

    // ===================== app audio tracks =====================

    sealed class AppRow
    {
        public required AppAudioSetting S;
        public required Border Mask, Chip;
        public required ScaleTransform MaskScale;
        public required TranslateTransform PeakX;
        public required TextBlock Db, Status, ChipText, MuteIcon;
        public double Level, Peak;
        public DateTime PeakAt;
    }

    readonly List<AppRow> _appRows = new();

    void BuildAppRows()
    {
        AppRows.Children.Clear();
        _appRows.Clear();
        if (!_settings.SeparateAudioTracks || !ProcessAudioCapture.IsSupported) return;
        foreach (var app in _settings.AppTracks.Take(5))
        {
            var cfg = app;
            var grid = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var chipText = new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("MutedBrush") };
            var chip = new Border { Style = (Style)FindResource("Chip"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(6, 1, 6, 1), Child = chipText };
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Exe : cfg.Name, FontWeight = FontWeights.SemiBold,
                                               TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 100 });
            title.Children.Add(chip);
            var status = new TextBlock { Foreground = (Brush)FindResource("FaintBrush"), FontSize = 11, Margin = new Thickness(0, 2, 0, 0),
                                         TextTrimming = TextTrimming.CharacterEllipsis, Text = cfg.Exe };
            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            left.Children.Add(title);
            left.Children.Add(status);
            grid.Children.Add(left);

            var maskScale = new ScaleTransform(1, 1);
            var mask = new Border { CornerRadius = new CornerRadius(0, 3, 3, 0), Background = (Brush)FindResource("GlassBrush"),
                                    RenderTransformOrigin = new Point(1, 0.5), RenderTransform = maskScale };
            var peakX = new TranslateTransform();
            var peak = new Border { Width = 2, Background = Brushes.White, Opacity = 0.85, HorizontalAlignment = HorizontalAlignment.Left, RenderTransform = peakX };
            var meter = new Grid { Height = 8 };
            meter.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = (Brush)FindResource("MeterBrush") });
            meter.Children.Add(mask);
            meter.Children.Add(peak);
            var vol = new Slider { Minimum = 0, Maximum = 200, Value = cfg.Volume * 100, Margin = new Thickness(0, 4, 0, 0) };
            var mid = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            mid.Children.Add(meter);
            mid.Children.Add(vol);
            Grid.SetColumn(mid, 1);
            grid.Children.Add(mid);

            var db = new TextBlock { Width = 62, TextAlignment = TextAlignment.Right, FontSize = 12, Foreground = (Brush)FindResource("MutedBrush"),
                                     VerticalAlignment = VerticalAlignment.Center };
            var muteIcon = new TextBlock { Style = (Style)FindResource("Icon"), Text = "\uE767", FontSize = 14 };
            var mute = new Button { Style = (Style)FindResource("GhostButton"), Padding = new Thickness(9, 6, 9, 6), Margin = new Thickness(6, 0, 0, 0),
                                    Content = muteIcon, ToolTip = "Mute this app's track" };
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            right.Children.Add(db);
            right.Children.Add(mute);
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);

            vol.ValueChanged += (_, _) => { cfg.Volume = vol.Value / 100; SaveSoon(); ApplyLiveAudio(); };
            mute.Click += (_, _) => { cfg.Muted = !cfg.Muted; SaveSoon(); ApplyLiveAudio(); };

            _appRows.Add(new AppRow { S = cfg, Mask = mask, MaskScale = maskScale, PeakX = peakX, Db = db, Status = status,
                                      Chip = chip, ChipText = chipText, MuteIcon = muteIcon });
            AppRows.Children.Add(grid);
        }
    }

    /// <summary>Shows whether each app track is currently hearing its app (1×/s).</summary>
    void UpdateAppStatus()
    {
        var mixer = _engine.IsRunning && _engine.Mixer != null ? _engine.Mixer : _monitor;
        foreach (var r in _appRows)
        {
            var live = mixer?.Apps.FirstOrDefault(a => a.Exe.Equals(r.S.Exe, StringComparison.OrdinalIgnoreCase));
            r.Status.Text = live?.Live == true ? $"{r.S.Exe} · listening" : $"{r.S.Exe} · not running";
        }
    }

    void RefreshAppTracksList()
    {
        AppTracksList.Children.Clear();
        bool supported = ProcessAudioCapture.IsSupported;
        AddAppCombo.IsEnabled = supported && _settings.SeparateAudioTracks && _settings.AppTracks.Count < 5;
        AppTracksDesc.Text = !supported
            ? "Needs Windows 10 version 2004 or newer."
            : !_settings.SeparateAudioTracks
                ? "Turn on Separate audio tracks above to give apps their own tracks."
                : "Give apps like your game, Discord or Spotify their own track (up to 5). Desktop audio still records everything; leave this empty to keep just desktop audio.";
        AddAppCombo.Items.Clear();
        AddAppCombo.Items.Add(new ComboBoxItem { Content = "Add an app…", Tag = "", IsEnabled = false });
        bool wasLoading = _loadingUi;
        _loadingUi = true;
        AddAppCombo.SelectedIndex = 0;
        _loadingUi = wasLoading;

        foreach (var app in _settings.AppTracks)
        {
            var cfg = app;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var remove = new Button { Style = (Style)FindResource("GhostButton"), Padding = new Thickness(9, 5, 9, 5), ToolTip = "Remove",
                                      Content = new TextBlock { Style = (Style)FindResource("Icon"), Text = "\uE711", FontSize = 11 } };
            remove.Click += (_, _) =>
            {
                _settings.AppTracks.Remove(cfg);
                _settings.Save();
                _captureDirty = true;
                RefreshAppTracksList();
            };
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var label = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock { Style = (Style)FindResource("Icon"), Text = "\uE8A9", FontSize = 13,
                                               Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 0, 10, 0) });
            label.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Exe : cfg.Name, FontSize = 13 });
            label.Children.Add(new TextBlock { Text = "  " + cfg.Exe, FontSize = 11.5, Foreground = (Brush)FindResource("FaintBrush"),
                                               VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(label);
            AppTracksList.Children.Add(row);
        }
    }

    void AddAppCombo_Opened(object? sender, EventArgs e)
    {
        bool wasLoading = _loadingUi;
        _loadingUi = true;
        try
        {
            while (AddAppCombo.Items.Count > 1) AddAppCombo.Items.RemoveAt(1);
            var have = new HashSet<string>(_settings.AppTracks.Select(a => a.Exe), StringComparer.OrdinalIgnoreCase);
            var playing = ProcessAudioCapture.AppsWithAudio().Where(a => !have.Contains(a.Exe)).ToList();
            foreach (var (exe, title) in playing)
                AddAppCombo.Items.Add(new ComboBoxItem { Content = $"{title}  ·  playing sound", Tag = exe + "|" + title });
            foreach (var (exe, title) in ProcessAudioCapture.AppsWithWindows())
            {
                if (have.Contains(exe) || playing.Any(p => p.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase))) continue;
                AddAppCombo.Items.Add(new ComboBoxItem { Content = title, Tag = exe + "|" + title });
            }
            if (AddAppCombo.Items.Count == 1)
                AddAppCombo.Items.Add(new ComboBoxItem { Content = "No apps found — open the app first", IsEnabled = false, Tag = "" });
        }
        finally { _loadingUi = wasLoading; }
    }

    void AddAppCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        if (AddAppCombo.SelectedItem is not ComboBoxItem { Tag: string tag } || string.IsNullOrEmpty(tag)) return;
        var parts = tag.Split('|', 2);
        if (_settings.AppTracks.Count < 5 && !_settings.AppTracks.Any(a => a.Exe.Equals(parts[0], StringComparison.OrdinalIgnoreCase)))
        {
            _settings.AppTracks.Add(new AppAudioSetting { Exe = parts[0], Name = parts.Length > 1 ? parts[1] : parts[0] });
            _settings.Save();
            _captureDirty = true;
        }
        Dispatcher.BeginInvoke(RefreshAppTracksList, DispatcherPriority.Background);
    }

    void ManageApps_Click(object sender, RoutedEventArgs e)
    {
        Settings_Click(sender, e);
        Dispatcher.BeginInvoke(() => AppTracksSection.BringIntoView(), DispatcherPriority.Loaded);
    }

    void LoadStudioUi()
    {
        _loadingUi = true;
        try
        {
            SourceDisplayCombo.Items.Clear();
            foreach (var d in _displays) SourceDisplayCombo.Items.Add(new ComboBoxItem { Content = d.Label, Tag = d.OutputIndex });
            SelectByTag(SourceDisplayCombo, _engine.Display?.OutputIndex ?? 0);
            SourceCursorToggle.IsChecked = _settings.CaptureCursor;
            SourceDesktopToggle.IsChecked = _settings.DesktopAudio;

            var outName = AudioMixer.DefaultOutputName();
            SourceDesktopDevice.Text = _settings.DesktopAudio ? outName : "Off";
            SourceMicCombo.Items.Clear();
            SourceMicCombo.Items.Add(new ComboBoxItem { Content = "Off", Tag = "" });
            SourceMicCombo.Items.Add(new ComboBoxItem { Content = "Default microphone", Tag = "default" });
            var mics = AudioMixer.Microphones();
            foreach (var m in mics) SourceMicCombo.Items.Add(new ComboBoxItem { Content = m.Name, Tag = m.Id });
            if (!SelectByTag(SourceMicCombo, _settings.MicDeviceId ?? "")) SelectByTag(SourceMicCombo, "");

            DeskVol.Value = _settings.DesktopVolume * 100;
            MicVol.Value = _settings.MicVolume * 100;
            DeskDevice.Text = _settings.DesktopAudio ? outName : "Turned off in Sources";
            MicDevice.Text = _settings.MicDeviceId switch
            {
                null or "" => "Off — pick one in Sources",
                "default" => AudioMixer.DefaultMicName(),
                var id => mics.FirstOrDefault(m => m.Id == id)?.Name ?? "Unavailable"
            };
            BuildAppRows();
            SourceAppsText.Text = !ProcessAudioCapture.IsSupported ? "Needs Windows 10 version 2004 or newer"
                : _settings.AppTracks.Count == 0 ? "Just desktop audio — add apps for separate tracks"
                : !_settings.SeparateAudioTracks ? "Separate tracks is off in Settings → Audio"
                : string.Join(", ", _settings.AppTracks.Select(a => string.IsNullOrWhiteSpace(a.Name) ? a.Exe : a.Name));
            PreviewEyeIcon.Text = _settings.ShowPreview ? "\uE7B3" : "\uED1A";
            UpdateTrackLabels();
        }
        finally { _loadingUi = false; }
    }

    void UpdateTrackLabels()
    {
        DeskDb.Text = !_settings.DesktopAudio ? "Off" : _settings.DesktopMuted ? "Muted" : VolumeDb(_settings.DesktopVolume);
        MicDb.Text = string.IsNullOrEmpty(_settings.MicDeviceId) ? "Off" : _settings.MicMuted ? "Muted" : VolumeDb(_settings.MicVolume);
        DeskMuteIcon.Text = _settings.DesktopMuted || !_settings.DesktopAudio ? "\uE74F" : "\uE767";
        MicMuteIcon.Text = _settings.MicMuted || string.IsNullOrEmpty(_settings.MicDeviceId) ? "\uEC54" : "\uE720";
        DeskMuteIcon.Foreground = (Brush)FindResource(_settings.DesktopMuted ? "RecBrush" : "TextBrush");
        MicMuteIcon.Foreground = (Brush)FindResource(_settings.MicMuted ? "RecBrush" : "TextBrush");
        DeskVol.IsEnabled = _settings.DesktopAudio;
        MicVol.IsEnabled = !string.IsNullOrEmpty(_settings.MicDeviceId);
        var layout = _engine.IsRunning && _engine.TrackNames.Count > 0 ? _engine.TrackNames.ToList() : ExpectedTracks();
        SetChip(DeskTrackChip, DeskTrackChipText, layout.IndexOf("Desktop audio"));
        SetChip(MicTrackChip, MicTrackChipText, layout.IndexOf("Microphone"));
        foreach (var r in _appRows)
        {
            int idx = layout.IndexOf(string.IsNullOrWhiteSpace(r.S.Name) ? r.S.Exe : r.S.Name);
            SetChip(r.Chip, r.ChipText, idx);
            r.Db.Text = r.S.Muted ? "Muted" : VolumeDb(r.S.Volume);
            r.MuteIcon.Text = r.S.Muted ? "\uE74F" : "\uE767";
            r.MuteIcon.Foreground = (Brush)FindResource(r.S.Muted ? "RecBrush" : "TextBrush");
        }
        int count = layout.Count;
        if (count == 1 && !_settings.DesktopAudio && string.IsNullOrEmpty(_settings.MicDeviceId) && _settings.AppTracks.Count == 0) count = 0;
        string tracks = count switch { 0 => "No audio", 1 => "1 audio track", _ => $"{count} tracks · 1 = mix" };
        MixerNote.Text = _engine.IsRunning ? tracks : $"{tracks}  ·  monitoring, not capturing";
    }

    static void SetChip(Border chip, TextBlock text, int index)
    {
        chip.Visibility = index > 0 ? Visibility.Visible : Visibility.Collapsed;
        text.Text = $"TRACK {index + 1}";
    }

    /// <summary>The audio tracks a capture would have with the current settings (mirrors AudioMixer).</summary>
    List<string> ExpectedTracks()
    {
        var names = new List<string> { "Mix" };
        bool mic = !string.IsNullOrEmpty(_settings.MicDeviceId);
        var apps = _settings.SeparateAudioTracks && ProcessAudioCapture.IsSupported ? _settings.AppTracks.Take(5).ToList() : new();
        int sources = (_settings.DesktopAudio ? 1 : 0) + (mic ? 1 : 0) + apps.Count;
        if (_settings.SeparateAudioTracks && (sources >= 2 || apps.Count > 0))
        {
            if (_settings.DesktopAudio) names.Add("Desktop audio");
            if (mic) names.Add("Microphone");
            names.AddRange(apps.Select(a => string.IsNullOrWhiteSpace(a.Name) ? a.Exe : a.Name));
        }
        return names;
    }

    static string VolumeDb(double v) => v <= 0.0001 ? "-∞ dB" : $"{20 * Math.Log10(v):+0.0;-0.0;0.0} dB";

    void ApplyLiveAudio()
    {
        foreach (var m in new[] { _engine.Mixer, _monitor })
        {
            if (m == null) continue;
            m.DesktopVolume = (float)_settings.DesktopVolume;
            m.MicVolume = (float)_settings.MicVolume;
            m.DesktopMuted = _settings.DesktopMuted;
            m.MicMuted = _settings.MicMuted;
            foreach (var a in m.Apps)
            {
                var cfg = _settings.AppTracks.FirstOrDefault(x => x.Exe.Equals(a.Exe, StringComparison.OrdinalIgnoreCase));
                if (cfg == null) continue;
                a.Volume = (float)cfg.Volume;
                a.Muted = cfg.Muted;
            }
        }
        UpdateTrackLabels();
    }

    void TrackVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingUi || DeskDb == null || MicDb == null) return;
        _settings.DesktopVolume = DeskVol.Value / 100;
        _settings.MicVolume = MicVol.Value / 100;
        SaveSoon();
        ApplyLiveAudio();
    }

    void DeskMute_Click(object sender, RoutedEventArgs e)
    {
        _settings.DesktopMuted = !_settings.DesktopMuted;
        SaveSoon();
        ApplyLiveAudio();
    }

    void MicMute_Click(object sender, RoutedEventArgs e)
    {
        _settings.MicMuted = !_settings.MicMuted;
        SaveSoon();
        ApplyLiveAudio();
    }

    async void Source_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.DisplayIndex = SelectedTag<int>(SourceDisplayCombo);
        _settings.CaptureCursor = SourceCursorToggle.IsChecked == true;
        _settings.DesktopAudio = SourceDesktopToggle.IsChecked == true;
        var mic = SelectedTag<string>(SourceMicCombo);
        _settings.MicDeviceId = string.IsNullOrEmpty(mic) ? null : mic;
        _settings.Save();

        _engine.Display = _displays.FirstOrDefault(d => d.OutputIndex == _settings.DisplayIndex) ?? _displays.FirstOrDefault();
        _captureDirty = true;
        try { await PrepareScaleAsync(); } catch { _engine.GpuScale = false; }
        LoadStudioUi();
        SourceNote.Visibility = _engine.Recording ? Visibility.Visible : Visibility.Collapsed;
        await ApplyCaptureChangesAsync();
        if (!_captureDirty) SourceNote.Visibility = Visibility.Collapsed;
        RefreshState();
    }

    void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void CapturesTab_Click(object sender, RoutedEventArgs e)
    {
        // already on Captures but inside the editor: go back to the grid
        if (EditorPage.Visibility == Visibility.Visible && _editor is { IsBusy: false }) CloseEditor();
    }

    void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (StudioPage == null || CapturesPage == null) return;
        if (_loadingUi) return;
        var target = ReferenceEquals(sender, CapturesTab) ? CapturesPage : StudioPage;
        if (EditorPage.Visibility == Visibility.Visible && _editor is { IsBusy: true })
        {
            // leaving mid-export would orphan it: stay in the editor
            _loadingUi = true;
            CapturesTab.IsChecked = true;
            _loadingUi = false;
            Notify("Export in progress", "Wait for it to finish, or press Cancel in the editor.");
            return;
        }
        if (EditorPage.Visibility == Visibility.Visible)
        {
            if (_editor != null) { _editor.Close(); EditorPage.Children.Clear(); _editor = null; _engine.YieldGpu(false); }
            EditorPage.Visibility = Visibility.Collapsed;
            target.Visibility = Visibility.Collapsed; // let SwitchPage animate it in
        }
        if (SettingsPage.Visibility == Visibility.Visible)
        {
            if (_capturingHotkey != null) EndHotkeyCapture();
            SettingsPage.Visibility = Visibility.Collapsed;
            _ = ApplyCaptureChangesAsync();
            LoadStudioUi();
        }
        var other = target == StudioPage ? CapturesPage : StudioPage;
        _mainPage = target;
        if (target.Visibility != Visibility.Visible) SwitchPage(target, other);
        if (target == CapturesPage) { _animateChipsUntil = DateTime.UtcNow.AddSeconds(2); ReloadClips(); }
    }

    void ShowError(string message)
    {
        BannerText.Text = message;
        Banner.Visibility = Visibility.Visible;
        if (!IsVisible) Notify("Savor", message, error: true);
    }

    void HideError() => Banner.Visibility = Visibility.Collapsed;

    static string FormatSeconds(int s) =>
        s < 60 ? $"{s} seconds" : s % 60 == 0 ? (s == 60 ? "minute" : $"{s / 60} minutes") : $"{s / 60}:{s % 60:00}";

    // ===================== clips =====================

    string? _gameFilter;      // null = all captures
    string _filterSignature = "";
    const int CardPage = 60;  // cards are added 60 at a time as you scroll (thumbnails cost memory)
    int _cardLimit = CardPage;
    int _cardsAvailable;      // how many captures match the current filter / search
    List<ClipItem> _matching = new(); // every capture matching the filter / search, in order (cards show the first _cardLimit)
    string _listKey = "";     // filter + search + sort: a change starts again from the top

    /// <summary>Near the bottom of the list: show the next batch of cards.</summary>
    void ClipScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_cardsAvailable <= _cardLimit || ClipScroll.ScrollableHeight <= 0) return;
        if (ClipScroll.VerticalOffset < ClipScroll.ScrollableHeight - 700) return;
        _cardLimit += CardPage;
        RefreshClips(rescan: false);
    }

    List<ClipItem> _all = new(); // the last folder scan (search and game chips filter this, no disk access)

    bool _reloadPending;
    int _scanSeq;

    /// <summary>
    /// Rescans the captures folder in the background, then updates the grid. While Savor is hidden in the tray
    /// nothing is scanned (it happens when the window comes back), so saving clips mid-game costs nothing here.
    /// </summary>
    async void ReloadClips()
    {
        if (!IsVisible) { _reloadPending = true; return; }
        _reloadPending = false;
        int seq = ++_scanSeq;
        var folder = _settings.OutputFolder;
        List<ClipItem> list;
        try { list = await Task.Run(() => Library.Scan(folder)); }
        catch { return; }
        if (seq != _scanSeq) return; // a newer scan is on its way
        _all = list;
        RefreshClips(rescan: false);
        if (StoragePanel.Visibility == Visibility.Visible) _ = RefreshStorageAsync();
    }

    void RefreshClips(bool rescan)
    {
        if (_clipsNeedThumbs)
        {
            _clipsNeedThumbs = false;
            _clips.Clear(); // forces fresh items whose thumbnails load from the disk cache
        }
        if (rescan) _all = Library.Scan(_settings.OutputFolder);
        var all = _all;
        BuildGameFilters(all);
        var q = SearchBox?.Text.Trim() ?? "";
        var filtered = all.Where(c => _gameFilter == null || (_gameFilter == NoGameFilter ? c.Game == null
                                                                                   : string.Equals(c.Game, _gameFilter, StringComparison.OrdinalIgnoreCase)))
                          .Where(c => q.Length == 0 || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                      (c.Game?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        var listKey = $"{_gameFilter}|{q}|{_settings.ClipSort}";
        if (listKey != _listKey)
        {
            _listKey = listKey;
            _cardLimit = CardPage;
            ClipScroll?.ScrollToTop();
        }
        var sorted = Sorted(filtered).ToList();
        _matching = sorted;
        _cardsAvailable = sorted.Count;
        var items = sorted.Take(_cardLimit).ToList();
        var known = new Dictionary<string, ClipItem>(StringComparer.Ordinal); // a case-only rename must show the new name
        foreach (var c in _clips) known[c.FilePath + "|" + c.Size] = c;
        var next = new List<ClipItem>(items.Count);
        foreach (var it in items)
        {
            if (known.TryGetValue(it.FilePath + "|" + it.Size, out var existing) && existing.Game == it.Game) { next.Add(existing); continue; }
            next.Add(it);
            _ = Library.LoadThumbnailAsync(it);
        }
        // only touch the grid when something actually changed (rebuilding every card is what makes lists flicker)
        if (!next.SequenceEqual(_clips))
        {
            _clips.Clear();
            foreach (var c in next) _clips.Add(c);
        }
        // keep the selection for captures still matching (including ones further down, not loaded as cards yet)
        _selected.IntersectWith(sorted.Select(c => c.FilePath));
        foreach (var c in _clips) c.IsSelected = _selected.Contains(c.FilePath);
        UpdateSelectionBar();

        EmptyState.Visibility = _clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool searching = q.Length > 0 && all.Count > 0;
        EmptyTitle.Text = searching ? "No matches" : "Nothing captured yet";
        EmptyHint.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        ClipCount.Text = all.Count == 0 ? "" : all.Count.ToString();
    }

    // ----- storage overview and clean-up -----

    List<ClipItem> _storageScan = new();
    bool _animateStorage;
    DispatcherTimer? _cleanupConfirm;
    static readonly int[] CleanupAges = { 7, 14, 30, 60, 90, 180 };

    void StorageToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = StoragePanel.Visibility != Visibility.Visible;
        StoragePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) { Anim.RiseIn(StoragePanel, -8, 220); _animateStorage = true; _ = RefreshStorageAsync(); }
    }

    async Task RefreshStorageAsync()
    {
        if (CleanupAgeCombo.Items.Count == 0)
        {
            _loadingUi = true;
            foreach (var d in CleanupAges)
                CleanupAgeCombo.Items.Add(new ComboBoxItem { Content = $"Older than {d} days", Tag = d });
            if (!SelectByTag(CleanupAgeCombo, _settings.CleanupDays)) SelectByTag(CleanupAgeCombo, 30);
            _loadingUi = false;
        }
        var folder = _settings.OutputFolder;
        var (list, free) = await Task.Run(() => (Library.Scan(folder, int.MaxValue), Storage.FreeBytes(folder)));
        _storageScan = list;
        long total = list.Sum(c => c.Size);
        StorageSummary.Text = list.Count == 0
            ? "No captures yet."
            : $"{list.Count} capture{(list.Count == 1 ? "" : "s")} use {Storage.Gb(total)}" +
              (free != long.MaxValue ? $"  ·  {Storage.Gb(free)} free on this drive" : "") +
              (_settings.StorageLimitGb > 0 ? $"  ·  limit {_settings.StorageLimitGb} GB" : "");

        // biggest games first; the rest folded into one row
        StorageGames.Children.Clear();
        var groups = list.GroupBy(c => c.Game ?? "No game", StringComparer.OrdinalIgnoreCase)
                         .Select(g => (Name: g.First().Game ?? "No game", Size: g.Sum(c => c.Size), Count: g.Count()))
                         .OrderByDescending(g => g.Size).ToList();
        if (groups.Count > 7)
            groups = groups.Take(6).Append(("Everything else", groups.Skip(6).Sum(g => g.Size), groups.Skip(6).Sum(g => g.Count))).ToList();
        long biggest = Math.Max(1, groups.Count > 0 ? groups.Max(g => g.Size) : 1);
        bool animate = _animateStorage;
        _animateStorage = false;
        int gi = 0;
        foreach (var g in groups)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            var name = new TextBlock { Text = g.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
            var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = (Brush)FindResource("Surface3Brush"), VerticalAlignment = VerticalAlignment.Center };
            var fill = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = (Brush)FindResource("AccentBrush"), HorizontalAlignment = HorizontalAlignment.Left };
            var inner = new Grid();
            double frac = Math.Max(0.01, g.Size / (double)biggest);
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(frac, GridUnitType.Star) });
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - frac + 1e-6, GridUnitType.Star) });
            fill.HorizontalAlignment = HorizontalAlignment.Stretch;
            inner.Children.Add(fill);
            track.Child = inner;
            var size = new TextBlock { Text = $"{Storage.Gb(g.Size)}  ·  {g.Count}", HorizontalAlignment = HorizontalAlignment.Right,
                                       VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = (Brush)FindResource("MutedBrush") };
            Grid.SetColumn(track, 1);
            Grid.SetColumn(size, 2);
            row.Children.Add(name);
            row.Children.Add(track);
            row.Children.Add(size);
            StorageGames.Children.Add(row);
            if (animate)
            {
                // just opened: bars grow in one after another while the sizes count up (hub: "Storage bars")
                int delay = 60 + gi * 70;
                Anim.GrowX(fill, 600, delay);
                long bytes = g.Size; int count = g.Count;
                Anim.CountUp(size, bytes, v => $"{Storage.Gb((long)v)}  ·  {count}", 600, delay);
            }
            gi++;
        }
        UpdateCleanupDesc();
    }

    /// <summary>Old captures with Savor's own name. Anything renamed, edited or merged is kept (its name no longer
    /// ends in Savor's timestamp), so clips worth keeping are never swept up.</summary>
    List<ClipItem> CleanupCandidates()
    {
        int days = _settings.CleanupDays;
        var cutoff = DateTime.Now.AddDays(-days);
        return _storageScan.Where(c => c.Info != null && c.Created < cutoff && ClipMeta.StampedPrefix(c.Name) != null).ToList();
    }

    void UpdateCleanupDesc()
    {
        ResetCleanupConfirm();
        var c = CleanupCandidates();
        long size = c.Sum(x => x.Size);
        CleanupDesc.Text = c.Count == 0
            ? "Nothing that old to clean up. Captures you renamed, edited or merged are always kept."
            : $"Moves {c.Count} capture{(c.Count == 1 ? "" : "s")} ({Storage.Gb(size)}) to the Recycle Bin. Captures you renamed, edited or merged are kept.";
        CleanupButton.IsEnabled = c.Count > 0;
    }

    void CleanupAge_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.CleanupDays = SelectedTag<int>(CleanupAgeCombo) is > 0 and var d ? d : 30;
        _settings.Save();
        UpdateCleanupDesc();
    }

    void ResetCleanupConfirm()
    {
        _cleanupConfirm?.Stop();
        CleanupButtonText.Text = "Clean up";
    }

    async void Cleanup_Click(object sender, RoutedEventArgs e)
    {
        var files = CleanupCandidates();
        if (files.Count == 0) return;
        if (_cleanupConfirm is not { IsEnabled: true })
        {
            // second click confirms (nothing is removed by a stray click)
            CleanupButtonText.Text = $"Remove {files.Count}?";
            _cleanupConfirm ??= new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Normal, (_, _) => ResetCleanupConfirm(), Dispatcher);
            _cleanupConfirm.Start();
            return;
        }
        ResetCleanupConfirm();
        CleanupButton.IsEnabled = false;
        StopHover();
        var paths = files.Select(f => f.FilePath).ToList();
        await AnimateOutAsync(paths);
        var (done, freed) = await Task.Run(() =>
        {
            int n = 0;
            long bytes = 0;
            foreach (var f in paths)
            {
                try
                {
                    long len = new FileInfo(f).Length;
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    n++;
                    bytes += len;
                }
                catch { } // in use: skip it
            }
            return (n, bytes);
        });
        ClearSelection();
        ReloadClips();
        await RefreshStorageAsync();
        Notify("Cleaned up", $"Moved {done} capture{(done == 1 ? "" : "s")} ({Storage.Gb(freed)}) to the Recycle Bin. Empty it to free the space.");
    }

    // ----- search -----

    DispatcherTimer? _searchTimer;

    void Search_Changed(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _searchTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(160), DispatcherPriority.Background,
            (_, _) => { _searchTimer!.Stop(); RefreshClips(rescan: false); }, Dispatcher);
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.Text.Length > 0) { SearchBox.Text = ""; e.Handled = true; }
    }

    // ----- selection (Ctrl / Shift + click) and bulk actions -----

    readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    ClipItem? _anchor;

    void SetSelected(ClipItem c, bool on)
    {
        c.IsSelected = on;
        if (on) _selected.Add(c.FilePath); else _selected.Remove(c.FilePath);
    }

    void ClearSelection()
    {
        foreach (var c in _clips) c.IsSelected = false;
        _selected.Clear();
        _anchor = null;
        UpdateSelectionBar();
    }

    List<ClipItem> SelectedClips() => _matching.Where(c => _selected.Contains(c.FilePath)).ToList();

    void UpdateSelectionBar()
    {
        int n = _selected.Count;
        if (_joining) return;
        bool wasHidden = SelectionBar.Visibility != Visibility.Visible;
        SelectionBar.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (n > 0 && wasHidden) Anim.RiseIn(SelectionBar, 16, 220);
        SelectionText.Text = n == 1 ? "1 selected" : $"{n} selected";
        SelJoinButton.IsEnabled = n >= 2 && !_selected.Any(Library.IsImage);
        if (n == 0) SelGameBox.Visibility = Visibility.Collapsed;
    }

    void SelClear_Click(object sender, RoutedEventArgs e) => ClearSelection();

    void SelCopy_Click(object sender, RoutedEventArgs e)
    {
        var files = SelectedClips().Select(c => c.FilePath).ToArray();
        if (files.Length == 0) return;
        try
        {
            var list = new System.Collections.Specialized.StringCollection();
            list.AddRange(files);
            Clipboard.SetFileDropList(list);
            Notify("Copied", $"{files.Length} capture{(files.Length == 1 ? "" : "s")} — paste into Discord, a chat, or a folder.");
        }
        catch { }
    }

    async void SelDelete_Click(object sender, RoutedEventArgs e)
    {
        StopHover();
        var files = SelectedClips().Select(c => c.FilePath).ToList();
        await AnimateOutAsync(files);
        int done = await Task.Run(() =>
        {
            int n = 0;
            foreach (var f in files)
            {
                try
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    n++;
                }
                catch { }
            }
            return n;
        });
        ClearSelection();
        ReloadClips();
        if (done > 0) Notify("Deleted", $"{done} capture{(done == 1 ? "" : "s")} moved to the Recycle Bin.");
    }

    void SelGame_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SelGameButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        foreach (var g in KnownGames())
        {
            var item = new MenuItem { Header = g };
            item.Click += (_, _) => _ = SetGameForSelectionAsync(g);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var add = new MenuItem { Header = "New game…" };
        add.Click += (_, _) =>
        {
            SelGameBox.Text = "";
            SelGameBox.Visibility = Visibility.Visible;
            _renameStarted = Environment.TickCount64;
            Dispatcher.BeginInvoke(() => { SelGameBox.Focus(); Keyboard.Focus(SelGameBox); }, DispatcherPriority.ContextIdle);
        };
        menu.Items.Add(add);
        var none = new MenuItem { Header = "No game" };
        none.Click += (_, _) => _ = SetGameForSelectionAsync(null);
        menu.Items.Add(none);
        menu.IsOpen = true;
    }

    void SelGameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var g = SelGameBox.Text.Trim();
            SelGameBox.Visibility = Visibility.Collapsed;
            if (g.Length > 0) _ = SetGameForSelectionAsync(g);
        }
        else if (e.Key == Key.Escape) { e.Handled = true; SelGameBox.Visibility = Visibility.Collapsed; }
    }

    void SelGameBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (SelGameBox.Visibility != Visibility.Visible) return;
        if (Environment.TickCount64 - _renameStarted < 400)
        {
            Dispatcher.BeginInvoke(() => { SelGameBox.Focus(); Keyboard.Focus(SelGameBox); }, DispatcherPriority.ContextIdle);
            return;
        }
        SelGameBox.Visibility = Visibility.Collapsed;
    }

    List<string> KnownGames() => _all.Where(x => x.Game != null)
        .GroupBy(x => x.Game!, StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(g => g.Max(x => x.Created)).Select(g => g.First().Game!).ToList();

    async Task SetGameForSelectionAsync(string? game)
    {
        var sel = SelectedClips();
        StopHover();
        bool ok = true;
        try { await Task.Run(() => { foreach (var c in sel) Library.SetGame(c, game); }); }
        catch (Exception ex) { ok = false; Notify("Couldn't change the game", ex.Message, error: true); }
        ClearSelection();
        _filterSignature = "";
        ReloadClips();
        if (ok) Notify("Moved", $"{sel.Count} capture{(sel.Count == 1 ? "" : "s")} → {game ?? "no game"}");
    }

    bool _joining;

    /// <summary>Merge the selected clips (oldest first) into one video and open it in the editor to trim.</summary>
    async void SelJoin_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedClips().OrderBy(c => c.Created).ToList();
        if (sel.Count < 2 || _joining) return;
        _joining = true;
        SelJoinButton.IsEnabled = false;
        StopHover();
        string? output = null;
        try
        {
            var progress = new Progress<double>(p => SelectionText.Text = $"Merging… {p * 100:0}%");
            SelectionText.Text = "Merging…";
            var result = await Task.Run(() => ClipJoiner.JoinAsync(sel.Select(c => c.FilePath).ToList(),
                _engine.Encoder?.Def, _settings.Quality, progress, CancellationToken.None));
            output = result.Path;

            // markers: one where each clip starts (so the seams are easy to find while trimming), plus each clip's own
            var markers = new List<double>();
            for (int i = 0; i < sel.Count; i++)
            {
                if (i > 0) markers.Add(result.Starts[i]);
                foreach (var m in ClipMeta.Read(sel[i].FilePath)?.Markers ?? Array.Empty<double>())
                    markers.Add(result.Starts[i] + m);
            }
            // the merged video belongs to the first clip's game
            new ClipMeta(ClipMeta.Clip, ClipMeta.Read(sel[0].FilePath)?.Game)
                { Markers = markers.Distinct().OrderBy(m => m).ToArray() }.Write(output);
            _joining = false;
            ClearSelection();
        }
        catch (Exception ex) { Notify("Couldn't merge", ex.Message, error: true); }
        finally { _joining = false; ReloadClips(); }

        // straight into the editor: trim the start / end, cut at the yellow markers, export
        if (output != null && File.Exists(output)) OpenEditor(output);
    }

    /// <summary>"All · Valorant 12 · Minecraft 3" chips; only shown once some captures have a game.</summary>
    /// <summary>Filter value for captures with no game yet (older clips, clips from other apps).</summary>
    const string NoGameFilter = "\u0000none";

    IEnumerable<ClipItem> Sorted(IEnumerable<ClipItem> items) => _settings.ClipSort switch
    {
        "oldest" => items.OrderBy(c => c.Created),
        "largest" => items.OrderByDescending(c => c.Size),
        "smallest" => items.OrderBy(c => c.Size),
        "name" => items.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase),
        "namedesc" => items.OrderByDescending(c => c.Name, StringComparer.CurrentCultureIgnoreCase),
        "game" => items.OrderBy(c => c.Game == null).ThenBy(c => c.Game, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(c => c.Created),
        _ => items.OrderByDescending(c => c.Created),
    };

    void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || SortCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (_settings.ClipSort == tag) return;
        _settings.ClipSort = tag;
        _settings.Save();
        RefreshClips(rescan: false);
    }

    void BuildGameFilters(List<ClipItem> all)
    {
        var games = all.Where(c => c.Game != null)
            .GroupBy(c => c.Game!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.First().Game!, Count: g.Count(), Latest: g.Max(c => c.Created)))
            .OrderByDescending(g => g.Latest)
            .ToList();
        if (_gameFilter != null && _gameFilter != NoGameFilter && !games.Any(g => string.Equals(g.Name, _gameFilter, StringComparison.OrdinalIgnoreCase)))
            _gameFilter = null;

        int noGame = all.Count(c => c.Game == null);
        if (_gameFilter == NoGameFilter && noGame == 0) _gameFilter = null;
        var sig = (_gameFilter ?? "") + "|" + all.Count + "|" + noGame + "|" + string.Join("|", games.Select(g => g.Name + g.Count));
        if (sig == _filterSignature) { AnimateChipsIfAsked(); return; }
        _filterSignature = sig;

        GameFilters.Children.Clear();
        GameFilters.Visibility = games.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (games.Count == 0) return;
        GameFilters.Children.Add(FilterChip("All", all.Count, null));
        foreach (var g in games) GameFilters.Children.Add(FilterChip(g.Name, g.Count, g.Name));
        // captures with no game yet: one click to see them all, then select and set their game together
        if (noGame > 0) GameFilters.Children.Add(FilterChip("No game", noGame, NoGameFilter));
        AnimateChipsIfAsked();
    }

    /// <summary>Set when the Captures tab is opened: the chips slide in and their counts tick up once (hub: "Filter chips").</summary>
    DateTime _animateChipsUntil;

    void AnimateChipsIfAsked()
    {
        if (DateTime.UtcNow > _animateChipsUntil) return;
        _animateChipsUntil = DateTime.MinValue;
        int i = 0;
        foreach (var child in GameFilters.Children)
        {
            if (child is not RadioButton { Content: StackPanel { Children.Count: 2 } sp } rb) continue;
            int delay = Math.Min(i, 10) * 35;
            Anim.SlideIn(rb, -10, 280, delay);
            if (sp.Children[1] is TextBlock tb && int.TryParse(tb.Text, out var n) && n > 0)
                Anim.CountUp(tb, n, v => ((int)Math.Round(v)).ToString(), 520, delay + 80);
            i++;
        }
    }

    RadioButton FilterChip(string label, int count, string? game)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new TextBlock { Text = label });
        content.Children.Add(new TextBlock { Text = count.ToString(), Margin = new Thickness(7, 0, 0, 0), Foreground = (Brush)FindResource("FaintBrush") });
        var rb = new RadioButton
        {
            Style = (Style)FindResource("FilterChip"),
            Content = content,
            IsChecked = string.Equals(_gameFilter, game, StringComparison.OrdinalIgnoreCase),
        };
        rb.Checked += (_, _) =>
        {
            if (string.Equals(_gameFilter, game, StringComparison.OrdinalIgnoreCase)) return;
            _gameFilter = game;
            RefreshClips(rescan: false);
        };
        if (game == NoGameFilter) rb.ToolTip = "Captures without a game. Select them (Ctrl+A selects all) and use Game to set one.";
        else if (game != null)
        {
            // right-click a game to rename it
            var item = new MenuItem { Header = "Rename" };
            item.Click += (_, _) => StartCategoryRename(rb, game);
            rb.ContextMenu = new ContextMenu { Items = { item } };
            rb.ToolTip = "Right-click to rename";
        }
        return rb;
    }

    /// <summary>Swaps the chip for a text box; Enter saves, Esc cancels.</summary>
    void StartCategoryRename(RadioButton chip, string game)
    {
        int idx = GameFilters.Children.IndexOf(chip);
        if (idx < 0) return;
        var box = new TextBox
        {
            Style = (Style)FindResource("InlineEdit"),
            Text = game,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            MinWidth = 120,
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(8, 4, 8, 4),
            VerticalAlignment = VerticalAlignment.Top,
        };
        // (a panel slot can't be overwritten in place: remove the chip, then insert the box)
        GameFilters.Children.RemoveAt(idx);
        GameFilters.Children.Insert(idx, box);
        long started = Environment.TickCount64;
        bool done = false;
        void Refocus() => Dispatcher.BeginInvoke(() => { box.Focus(); Keyboard.Focus(box); box.SelectAll(); }, DispatcherPriority.ContextIdle);
        void Finish(bool save)
        {
            if (done) return;
            done = true;
            if (save) _ = RenameCategoryAsync(game, box.Text);
            else { _filterSignature = ""; ReloadClips(); }
        }
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Finish(true); }
            else if (e.Key == Key.Escape) { e.Handled = true; Finish(false); }
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            if (done) return;
            if (Environment.TickCount64 - started < 400) { Refocus(); return; } // the closing menu took focus for a moment
            Finish(true);
        };
        Refocus();
    }

    async Task RenameCategoryAsync(string oldName, string newName)
    {
        newName = ClipMeta.SafeFileName(newName ?? "");
        if (newName.Length == 0 || newName == oldName) { _filterSignature = ""; ReloadClips(); return; }
        try
        {
            // future captures from this app use the new name too
            foreach (var k in _settings.GameAliases.Keys.ToList())
                if (string.Equals(_settings.GameAliases[k], oldName, StringComparison.OrdinalIgnoreCase)) _settings.GameAliases[k] = newName;
            if (!_settings.GameAliases.Keys.Any(k => string.Equals(k, oldName, StringComparison.OrdinalIgnoreCase)))
                _settings.GameAliases[oldName] = newName;
            _settings.Save();

            var folder = _settings.OutputFolder;
            int n = await Task.Run(() => Library.RenameGame(folder, oldName, newName));
            if (string.Equals(_gameFilter, oldName, StringComparison.OrdinalIgnoreCase)) _gameFilter = newName;
            Notify("Category renamed", $"{oldName} → {newName} ({n} capture{(n == 1 ? "" : "s")}). New captures from it use the new name too.");
        }
        catch (Exception ex) { Notify("Couldn't rename", ex.Message, error: true); }
        _filterSignature = "";
        ReloadClips();
    }

    // ----- rename (right-click → Rename, edited right on the card) -----

    long _renameStarted;

    // ----- right-click → Game: move a clip to another game / app -----

    void ClipGameMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu) || ClipFrom(menu) is not { } c) return;
        menu.Items.Clear();
        var games = KnownGames();
        foreach (var g in games)
        {
            var item = new MenuItem { Header = g, IsCheckable = false, IsChecked = string.Equals(g, c.Game, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) => _ = SetClipGameAsync(c, g);
            menu.Items.Add(item);
        }
        if (games.Count > 0) menu.Items.Add(new Separator());
        var add = new MenuItem { Header = "New game…" };
        add.Click += (_, _) => { foreach (var o in _clips) o.IsRenaming = false; c.EditingGame = true; c.IsRenaming = true; };
        menu.Items.Add(add);
        if (c.Game != null)
        {
            var none = new MenuItem { Header = "No game" };
            none.Click += (_, _) => _ = SetClipGameAsync(c, null);
            menu.Items.Add(none);
        }
    }

    async Task SetClipGameAsync(ClipItem c, string? game)
    {
        if (string.Equals(c.Game, game, StringComparison.OrdinalIgnoreCase) && c.Game == game) return;
        StopHover();
        try { await Task.Run(() => Library.SetGame(c, game)); }
        catch (Exception ex) { Notify("Couldn't change the game", ex.Message, error: true); }
        ReloadClips();
    }

    void ClipRename_Click(object sender, RoutedEventArgs e)
    {
        if (ClipFrom(sender) is not { } c) return;
        foreach (var other in _clips) if (other != c) other.IsRenaming = false;
        c.EditingGame = false;
        c.IsRenaming = true;
    }

    void RenameBox_VisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox box || !box.IsVisible || box.Tag is not ClipItem c) return;
        box.Text = c.EditingGame ? c.Game ?? "" : c.Name;
        box.ToolTip = c.EditingGame ? "Type the game or app name, then press Enter" : null;
        _renameStarted = Environment.TickCount64;
        // after the right-click menu has closed and handed focus back
        Dispatcher.BeginInvoke(() => { box.Focus(); Keyboard.Focus(box); box.SelectAll(); }, DispatcherPriority.ContextIdle);
    }

    void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { Tag: ClipItem c } box) return;
        if (e.Key == Key.Enter) { CommitRename(c, box.Text); e.Handled = true; }
        else if (e.Key == Key.Escape) { c.IsRenaming = false; c.EditingGame = false; e.Handled = true; }
    }

    void RenameBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox { Tag: ClipItem c } box || !c.IsRenaming) return;
        if (Environment.TickCount64 - _renameStarted < 400)
        {
            // the closing menu briefly took focus: take it back instead of ending the rename
            Dispatcher.BeginInvoke(() => { box.Focus(); Keyboard.Focus(box); box.SelectAll(); }, DispatcherPriority.ContextIdle);
            return;
        }
        CommitRename(c, box.Text);
    }

    // clicking inside the box must not open the clip
    void RenameBox_MouseUp(object sender, MouseButtonEventArgs e) => e.Handled = true;

    void CommitRename(ClipItem c, string name)
    {
        if (!c.IsRenaming) return;
        c.IsRenaming = false;
        if (c.EditingGame)
        {
            c.EditingGame = false;
            if (name.Trim().Length > 0) _ = SetClipGameAsync(c, name.Trim());
            return;
        }
        if (name.Trim() == c.Name) return;
        _ = RenameClipAsync(c.FilePath, name);
    }

    async Task RenameClipAsync(string path, string name)
    {
        StopHover(); // a hover preview reading the file would block the rename
        try { await Task.Run(() => Library.Rename(path, name)); }
        catch (Exception ex) { Notify("Couldn't rename", ex.Message, error: true); }
        ReloadClips();
    }

    static ClipItem? ClipFrom(object sender) => (sender as FrameworkElement)?.DataContext as ClipItem;

    // ----- card mouse: click opens / selects, drag copies the file out, hover previews -----

    Point _downPoint;
    ClipItem? _downClip;
    bool _dragged;

    void Card_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _downClip = ClipFrom(sender);
        _downPoint = e.GetPosition(this);
        _dragged = false;
    }

    void Card_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _downClip is not { IsRenaming: false } c || _dragged) return;
        if (!ReferenceEquals(ClipFrom(sender), c)) return; // the press started on another card (or empty space)
        var d = e.GetPosition(this) - _downPoint;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance * 2 &&
            Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        _dragged = true;
        StopHover();
        // drag the whole selection if this card is part of it
        var files = (c.IsSelected ? SelectedClips() : new List<ClipItem> { c })
            .Select(x => x.FilePath).Where(File.Exists).ToArray();
        if (files.Length == 0) return;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, files);
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Copy); // copy only: never move it out of the library
        }
        catch { }
        _downClip = null;
    }

    void ClipCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (ClipFrom(sender) is not { IsRenaming: false } c) return;
        bool wasDrag = _dragged;
        _dragged = false;
        _downClip = null;
        if (wasDrag) return;
        var mods = Keyboard.Modifiers;
        if (mods.HasFlag(ModifierKeys.Shift) && _anchor != null && _clips.Contains(_anchor))
        {
            int a = _clips.IndexOf(_anchor), b = _clips.IndexOf(c);
            for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) SetSelected(_clips[i], true);
        }
        else if (mods.HasFlag(ModifierKeys.Control) || mods.HasFlag(ModifierKeys.Shift) || _selected.Count > 0)
        {
            // while some are selected, a click adds / removes instead of opening
            SetSelected(c, !c.IsSelected);
            _anchor = c;
        }
        else
        {
            OpenEditor(c.FilePath);
            return;
        }
        UpdateSelectionBar();
    }

    ClipItem? _hoverClip;
    BitmapSource[]? _hoverFrames;
    int _hoverIndex;
    CancellationTokenSource? _hoverCts;
    DispatcherTimer? _hoverTimer;

    async void Card_MouseEnter(object sender, MouseEventArgs e)
    {
        if (ClipFrom(sender) is not { } c || e.LeftButton == MouseButtonState.Pressed) return;
        StopHover();
        _hoverClip = c;
        var cts = _hoverCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(350, cts.Token); // only when the mouse rests on a card
            var frames = await Library.LoadPreviewFramesAsync(c, cts.Token);
            if (cts.IsCancellationRequested || frames == null || frames.Length == 0 || _hoverClip != c) return;
            _hoverFrames = frames;
            _hoverIndex = 0;
            c.HoverFrame = frames[0];
            _hoverTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(420), DispatcherPriority.Background, (_, _) =>
            {
                if (_hoverClip == null || _hoverFrames == null) { _hoverTimer!.Stop(); return; }
                _hoverIndex = (_hoverIndex + 1) % _hoverFrames.Length;
                _hoverClip.HoverFrame = _hoverFrames[_hoverIndex];
            }, Dispatcher);
            _hoverTimer.Start();
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        if (ClipFrom(sender) == _hoverClip) StopHover();
    }

    void StopHover()
    {
        _hoverCts?.Cancel();
        _hoverCts = null;
        _hoverTimer?.Stop();
        if (_hoverClip != null) _hoverClip.HoverFrame = null;
        _hoverClip = null;
        _hoverFrames = null; // frames are small and freed with this
    }
    void ClipOpen_Click(object sender, RoutedEventArgs e) { if (ClipFrom(sender) is { } c) OpenEditor(c.FilePath); }
    void ClipExternal_Click(object sender, RoutedEventArgs e) { if (ClipFrom(sender) is { } c) OpenFile(c.FilePath); }

    // ----- built-in viewer / editor (created on first use, released when closed) -----

    ClipEditor? _editor;

    public void OpenEditor(string path)
    {
        if (Library.IsImage(path)) { OpenFile(path); return; } // screenshots open in the Photos app
        try { OpenEditorCore(path); }
        catch (Exception ex)
        {
            LogError("Open editor", ex);
            ShowError("Couldn't open the clip: " + ex.Message);
            try { CloseEditor(); } catch { }
        }
    }

    /// <summary>CI only: checks Windows accepts a per-app audio capture.</summary>
    static async Task SelfTestAppAudioAsync()
    {
        string result;
        try
        {
            var pid = ProcessAudioCapture.FindRootProcess("explorer.exe");
            if (pid == null) result = "app audio: explorer.exe not found";
            else
            {
                using var cap = await ProcessAudioCapture.StartAsync(pid.Value, 48000);
                int packets = 0;
                cap.DataAvailable += (_, _) => packets++;
                await Task.Delay(1500);
                result = $"app audio: capture started for explorer.exe (pid {pid}), alive={cap.IsAlive}, packets={packets}";
            }
        }
        catch (Exception ex) { result = "app audio: FAILED " + ex.ToString().Replace("\r", "").Replace("\n", " | "); }
        try
        {
            Directory.CreateDirectory(AppSettings.LocalDataDir);
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), result + "\n");
        }
        catch { }
    }

    /// <summary>CI only: GIF / speed export, joining, hover frames, search and selection.</summary>
    async Task<string> SelfTestLibraryAsync()
    {
        var src = _editor?.CurrentPath;
        if (src == null || !File.Exists(src)) return "library: no test clip";
        var sb = new System.Text.StringBuilder();
        var nv = new List<EncoderChoice> { new(Ffmpeg.Encoders[0], CapturePipeline.DdaDirect) };
        sb.Append($"compat pick: normal={Ffmpeg.Pick(nv, "nvenc_h264", new List<string>())?.Pipeline}, " +
                  $"after memory switch={Ffmpeg.Pick(nv, "nvenc_h264", new List<string> { "nvenc_h264" })?.Pipeline}; ");
        var dir = Path.Combine(AppSettings.LocalDataDir, "export-test");
        Directory.CreateDirectory(dir);
        async Task<string> Dur(string f)
        {
            var (_, err) = await Ffmpeg.RunAsync(new[] { "-hide_banner", "-i", f }, TimeSpan.FromSeconds(10));
            var m = System.Text.RegularExpressions.Regex.Match(err, @"Duration: ([\d:.]+)");
            var v = System.Text.RegularExpressions.Regex.Match(err, @"Video: (\w+)[^\n]*?, (\d+x\d+)");
            int aud = System.Text.RegularExpressions.Regex.Matches(err, "Audio:").Count;
            return $"{(m.Success ? m.Groups[1].Value : "?")} {v.Groups[1].Value} {v.Groups[2].Value} audio×{aud}";
        }
        var enc = _engine.Encoder?.Def;
        var gif = Path.Combine(dir, "t.gif");
        await ClipExporter.ExportAsync(new ExportRequest { Input = src, Output = gif, Start = TimeSpan.FromSeconds(1), End = TimeSpan.FromSeconds(4), Gif = true, Speed = 0.5 },
            enc, _settings.Quality, null, CancellationToken.None);
        sb.Append($"gif 3s@0.5×: {await Dur(gif)}; ");
        var fast = Path.Combine(dir, "fast.mp4");
        await ClipExporter.ExportAsync(new ExportRequest { Input = src, Output = fast, Start = TimeSpan.FromSeconds(2), End = TimeSpan.FromSeconds(10), Speed = 2 },
            enc, _settings.Quality, null, CancellationToken.None);
        sb.Append($"mp4 8s@2×: {await Dur(fast)}; ");
        var slow = Path.Combine(dir, "slow.mp4");
        await ClipExporter.ExportAsync(new ExportRequest { Input = src, Output = slow, Start = TimeSpan.FromSeconds(2), End = TimeSpan.FromSeconds(4), Speed = 0.25,
            Audio = AudioExport.Selected, Tracks = new[] { 0, 1 } }, enc, _settings.Quality, null, CancellationToken.None);
        sb.Append($"mp4 2s@0.25× mixed: {await Dur(slow)}; ");

        // short 3 s pieces keep the join test quick
        var copy1 = Path.Combine(dir, "a.mp4");
        await ClipExporter.ExportAsync(new ExportRequest { Input = src, Output = copy1, Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(3), Fast = true },
            enc, _settings.Quality, null, CancellationToken.None);
        var copy2 = Path.Combine(dir, "b.mp4"); File.Copy(copy1, copy2);
        var joinedResult = await ClipJoiner.JoinAsync(new List<string> { copy1, copy2 }, enc, _settings.Quality, null, CancellationToken.None);
        var joined = joinedResult.Path;
        sb.Append($"merge starts: [{string.Join(", ", joinedResult.Starts.Select(x => x.ToString("0.00")))}]; ");
        sb.Append($"join same: {await Dur(joined)}; ");
        var mixed = (await ClipJoiner.JoinAsync(new List<string> { copy1, gif }, enc, _settings.Quality, null, CancellationToken.None)).Path;
        sb.Append($"join different: {await Dur(mixed)}; ");

        var item = Library.Scan(dir).First(c => c.FilePath == copy1);
        await Library.LoadThumbnailAsync(item);
        var frames = await Library.LoadPreviewFramesAsync(item, CancellationToken.None);
        sb.Append($"hover frames: {frames?.Length ?? 0} ({frames?[0].PixelWidth}×{frames?[0].PixelHeight}); ");
        Directory.Delete(dir, true);

        // search + selection on the real Captures list
        ReloadClips();
        await Task.Delay(800);
        int before = _clips.Count;
        SearchBox.Text = "zzzz-no-match";
        await Task.Delay(500);
        int during = _clips.Count;
        string title = EmptyTitle.Text;
        SearchBox.Text = "";
        await Task.Delay(500);
        sb.Append($"search: {before} → {during} (\"{title}\") → {_clips.Count}; ");
        if (_clips.Count > 0)
        {
            SetSelected(_clips[0], true);
            UpdateSelectionBar();
            sb.Append($"selection bar: {SelectionBar.Visibility} \"{SelectionText.Text}\"");
            ClearSelection();
        }
        return "library: " + sb;
    }

    /// <summary>
    /// CI only: the capture as it runs with audio. A separate process encodes a 60 fps test picture (every frame
    /// different), Savor relays it to the mux process, which adds 3 audio tracks fed over the named pipe exactly like
    /// the mixer does (each 10 ms piece released 0.4 s after it was "heard"). Counts repeated frames: they mean the
    /// screen capture was held up.
    /// </summary>
    static async Task<string> SelfTestAudioPipeAsync()
    {
        if (Ffmpeg.Path == null) return "audio pipe: no ffmpeg";
        var dir = Path.Combine(AppSettings.LocalDataDir, "pipe-test");
        try { Directory.Delete(dir, true); } catch { }
        Directory.CreateDirectory(dir);
        var outFile = Path.Combine(dir, "seg_%03d.ts");
        var pipeName = $"savor-test-{Guid.NewGuid():N}";
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        var capArgs = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats", "-y", "-copyts",
            "-use_wallclock_as_timestamps", "1", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=60,realtime",
            "-map", "0:v", "-vf", "fps=60", "-c:v", "libx264", "-preset", "ultrafast", "-g", "120", "-bf", "0", "-f", "nut", "pipe:1" };
        var muxArgs = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats", "-y", "-nostdin", "-copyts",
            "-probesize", "32", "-analyzeduration", "0", "-f", "nut", "-i", "pipe:0" };
        muxArgs.AddRange(CaptureEngine.AudioInputArgs(48000, 6, 0, @"\\.\pipe\" + pipeName));
        muxArgs.AddRange(new[] { "-filter_complex", $"[1:a]{CaptureEngine.AudioSync},asplit=3[s0][s1][s2];[s0]pan=stereo|c0=c0|c1=c1[a0];[s1]pan=stereo|c0=c2|c1=c3[a1];[s2]pan=stereo|c0=c4|c1=c5[a2]",
            "-map", "0:v", "-map", "[a0]", "-map", "[a1]", "-map", "[a2]", "-c:v", "copy", "-c:a", "aac", "-ar", "48000",
            "-output_ts_offset", (-(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds).ToString("0.######", inv),
            "-f", "segment", "-segment_time", "2", "-segment_format", "mpegts", outFile });

        using var audioPipe = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.Out, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous, 0, 1 << 16);
        using var cap = Process.Start(Ffmpeg.StartInfo(capArgs, redirectInput: true))!;
        using var mux = Process.Start(Ffmpeg.StartInfo(muxArgs, redirectInput: true))!;
        var capErr = cap.StandardError.ReadToEndAsync();
        var muxErr = mux.StandardError.ReadToEndAsync();
        _ = mux.StandardOutput.ReadToEndAsync();
        var (rIn, rOut) = VideoRelay.Start(cap.StandardOutput.BaseStream, mux.StandardInput.BaseStream);

        string connect = "ok";
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            try { await audioPipe.WaitForConnectionAsync(cts.Token); } catch (Exception ex) { connect = ex.GetType().Name; }
        long sent = 0;
        if (connect == "ok")
        {
            var chunk = new byte[480 * 6 * 4]; // 10 ms, 6 channels
            var sw = Stopwatch.StartNew();
            await Task.Run(() =>
            {
                try
                {
                    while (!mux.HasExited && sw.Elapsed < TimeSpan.FromSeconds(8))
                    {
                        // like WriterLoop: each piece goes out 0.4 s after it was heard
                        while ((sent + 40) * 10 <= sw.ElapsedMilliseconds) { audioPipe.Write(chunk); sent++; }
                        Thread.Sleep(2);
                    }
                }
                catch { }
            });
        }
        try { cap.StandardInput.Write('q'); cap.StandardInput.Flush(); } catch { }
        try { audioPipe.Dispose(); } catch { }
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try { await cap.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { try { cap.Kill(true); } catch { } }
            rIn.Join(3000); rOut.Join(3000);
            try { await mux.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { try { mux.Kill(true); } catch { } }
        }
        var err = ((await capErr) + " " + (await muxErr)).Trim();

        var segs = Directory.GetFiles(dir, "*.ts").OrderBy(f => f).ToArray();
        string info = "";
        if (segs.Length > 0)
        {
            var (_, e) = await Ffmpeg.RunAsync(new[] { "-hide_banner", "-i", segs[0] }, TimeSpan.FromSeconds(10));
            var st = System.Text.RegularExpressions.Regex.Match(e, @"start: ([\d.]+)");
            info = $"audio streams in first piece: {System.Text.RegularExpressions.Regex.Matches(e, @"Stream #\d+:\d+\S*: Audio:").Count}, timeline starts at {(st.Success ? st.Groups[1].Value : "?")} s";
            // repeated frames in the middle pieces (the test picture changes every frame)
            int frames = 0, repeats = 0;
            foreach (var seg in segs.Skip(1).Take(Math.Max(0, segs.Length - 2)))
            {
                var psi = Ffmpeg.StartInfo(new[] { "-v", "error", "-i", seg, "-an", "-fps_mode", "passthrough", "-vf", "scale=64:36,format=gray", "-f", "rawvideo", "-" });
                using var d = Process.Start(psi)!;
                _ = d.StandardError.ReadToEndAsync();
                var ms = new MemoryStream();
                await d.StandardOutput.BaseStream.CopyToAsync(ms);
                await d.WaitForExitAsync();
                var raw = ms.ToArray();
                const int F = 64 * 36;
                for (int i = 1; i * F + F <= raw.Length; i++)
                {
                    frames++;
                    if (raw.AsSpan((i - 1) * F, F).SequenceEqual(raw.AsSpan(i * F, F))) repeats++;
                }
            }
            info += $", repeated frames {repeats} of {frames}";
        }
        try { Directory.Delete(dir, true); } catch { }
        return $"audio pipe (two processes): pipe {connect}, audio sent {sent / 100.0:0.0} s, exit={cap.ExitCode}/{mux.ExitCode}, pieces={segs.Length}, {info}{(err.Length > 0 ? " | ffmpeg: " + err.Replace('\n', ' ')[..Math.Min(300, err.Length)] : "")}";
    }

    /// <summary>CI only: the dropped-frame check on made-up captures: smooth, frozen ~0.3 s every 0.4 s (the old bug),
    /// short game-style stalls, a still screen with a blinking cursor, and 30 fps video in a 60 fps capture.</summary>
    static async Task<string> SelfTestFrameCheckAsync()
    {
        if (Ffmpeg.Path == null) return "frame check: no ffmpeg";
        var dir = Path.Combine(AppSettings.LocalDataDir, "framecheck-test");
        Directory.CreateDirectory(dir);
        var cases = new (string name, string src, string vf)[]
        {
            ("smooth", "testsrc2=s=1280x720:r=60:d=4", "null"),
            ("frozen 0.3s/0.4s", "testsrc2=s=1280x720:r=60:d=4", "select=lt(mod(n\\,25)\\,7),fps=60"),
            ("game stalls", "testsrc2=s=1280x720:r=60:d=4", "select=lt(mod(n\\,40)\\,33),fps=60"),
            ("still + cursor", "color=c=gray:s=1280x720:r=60:d=4", "drawbox=x=100:y=100:w=4:h=30:c=white:t=fill:enable=lt(mod(t\\,1)\\,0.5)"),
            ("30fps video", "testsrc2=s=1280x720:r=30:d=4", "fps=60"),
        };
        var parts = new List<string>();
        foreach (var (name, src, vf) in cases)
        {
            var f = Path.Combine(dir, "t.ts");
            var (code, err) = await Ffmpeg.RunAsync(new[] { "-hide_banner", "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", src,
                "-vf", vf, "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-g", "120", "-bf", "0", "-f", "mpegts", f }, TimeSpan.FromSeconds(60));
            var n = code == 0 ? await FrameCheck.FreezesInFileAsync(f, 1280L * 720) : null;
            // Savor's own TS reader must give exactly ffmpeg's frame sizes
            var mine = code == 0 ? FrameCheck.TsFrameSizes(f) : null;
            var theirs = code == 0 ? await FrameCheck.FrameSizesAsync(f) : null;
            string same = mine != null && theirs != null && mine.SequenceEqual(theirs) ? "" : $" (reader mismatch: {mine?.Count}/{theirs?.Count} frames)";
            parts.Add($"{name}={(n?.ToString() ?? "error " + err.Trim().Split('\n')[0])}{same}");
        }
        try { Directory.Delete(dir, true); } catch { }
        return "frame check (freezes per 4 s): " + string.Join(", ", parts);
    }

    /// <summary>CI only: runs the mic noise suppression graph on synthetic noise and compares levels.</summary>
    static async Task<string> SelfTestNoiseAsync()
    {
        var dir = NoiseModel.Directory;
        if (dir == null || Ffmpeg.Path == null) return "noise: model or ffmpeg missing";
        // 3 stereo pairs: mix (silent), desktop (silent), mic (pure noise) — mic is also a track
        var graph = CaptureEngine.DenoiseGraph(3, 2, true, "[0:a]") + ";[mt]volumedetect[mo];[r1]anullsink";
        var psi = Ffmpeg.StartInfo(new[]
        {
            "-hide_banner", "-nostdin", "-f", "lavfi", "-i",
            "anoisesrc=d=3:a=0.2:r=48000,pan=6c|c0=0*c0|c1=0*c0|c2=0*c0|c3=0*c0|c4=c0|c5=c0",
            "-filter_complex", graph, "-map", "[a0]", "-map", "[mo]", "-f", "null", "-"
        });
        psi.WorkingDirectory = dir;
        using var p = Process.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        var mean = System.Text.RegularExpressions.Regex.Match(err, @"mean_volume: (-?[\d.]+) dB");
        return $"noise: exit={p.ExitCode}, cleaned mic mean {(mean.Success ? mean.Groups[1].Value : "?")} dB (raw noise ≈ -19 dB)" +
               (p.ExitCode != 0 ? " | " + err.Trim().Split('\n')[^1] : "");
    }

    /// <summary>CI only: opens every dropdown in the editor to catch rendering errors.</summary>
    async Task SelfTestDropdownsAsync()
    {
        await Task.Delay(4000);
        if (_editor == null) return;
        foreach (var cb in FindAll<ComboBox>(_editor))
        {
            try
            {
                cb.IsDropDownOpen = true;
                await Task.Delay(400);
                cb.IsDropDownOpen = false;
            }
            catch (Exception ex) { LogError("Dropdown self-test", ex); }
        }
        try { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), _editor.AudioDiag() + "\n"); } catch { }
        // storage limit: 3 × 1 MB captures, 2.5 MB limit → only the oldest should go
        try
        {
            var dir = Path.Combine(AppSettings.LocalDataDir, "storage-test");
            Directory.CreateDirectory(dir);
            for (int i = 0; i < 3; i++)
            {
                var f = Path.Combine(dir, $"Clip test {i}.mp4");
                File.WriteAllBytes(f, new byte[1 << 20]);
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(-10 + i));
            }
            File.WriteAllBytes(Path.Combine(dir, "not-savor.mp4"), new byte[1 << 20]);
            var (del, _) = Storage.EnforceBytes(dir, (long)(2.5 * (1 << 20)));
            var left = string.Join(", ", Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x));
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), $"storage: deleted {del}, left [{left}]\n");
            Directory.Delete(dir, true);
        }
        catch (Exception ex) { LogError("Storage self-test", ex); }

        // capture info stream, rename, name fallback, game detection
        try
        {
            var dir = Path.Combine(AppSettings.LocalDataDir, "meta-test");
            Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, "VALORANT 2026-10-30 21.14.05.mp4");
            File.WriteAllBytes(f, new byte[16]);
            new ClipMeta(ClipMeta.Recording, "VALORANT") { Markers = new[] { 1.5, 7.25 } }.Write(f);
            var renamed = Library.Rename(f, "my best ace: round 12");
            var m = ClipMeta.Read(renamed);
            var regamed = Library.SetGame(Library.Scan(dir).First(x => x.FilePath == renamed), "Valorant 2");
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                $"marker meta: after rename [{string.Join(",", m?.Markers ?? Array.Empty<double>())}], after game change [{string.Join(",", ClipMeta.Read(regamed)?.Markers ?? Array.Empty<double>())}]\n");
            Library.SetGame(Library.Scan(dir).First(x => x.FilePath == regamed), "VALORANT");
            var scan = Library.Scan(dir);
            var guess = ClipMeta.FromName("Rocket League Recording 2026-10-30 21.14.05");
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                $"meta: renamed to [{Path.GetFileName(renamed)}], kind={m?.Kind}, game={m?.Game}, scan game={scan.FirstOrDefault()?.Game}, " +
                $"rec={scan.FirstOrDefault()?.IsRecording}, from name: {guess?.Kind}/{guess?.Game}, foreground now: {ForegroundApp.CurrentName() ?? "(none)"}\n");
            // category rename: auto-named file follows, custom-named file keeps its name, dates unchanged
            var a = Path.Combine(dir, "Claude 2026-10-31 00.00.12.mp4");
            var b = Path.Combine(dir, "Curry cross luka.mp4");
            foreach (var x in new[] { a, b })
            {
                File.WriteAllBytes(x, new byte[16]);
                File.SetLastWriteTimeUtc(x, new DateTime(2026, 10, 31, 4, 0, 12, DateTimeKind.Utc));
                new ClipMeta(ClipMeta.Clip, "Claude").Write(x);
            }
            // one clip: auto name follows the game, and back to "Clip" with no game
            var single = Path.Combine(dir, "Clip 2026-10-31 01.00.00.mp4");
            File.WriteAllBytes(single, new byte[16]);
            var item1 = Library.Scan(dir).First(x => x.FilePath == single);
            var p1 = Library.SetGame(item1, "Rocket League");
            var item2 = Library.Scan(dir).First(x => x.FilePath == p1);
            var p2 = Library.SetGame(item2, null);
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                $"set game: [{Path.GetFileName(p1)}] game={ClipMeta.Read(p1)?.Game} → none: [{Path.GetFileName(p2)}] game={ClipMeta.Read(p2)?.Game ?? "(none)"}\n");
            File.Delete(p2);

            int moved = Library.RenameGame(dir, "Claude", "NBA");
            var after = Library.Scan(dir).Where(c => c.Game == "NBA")
                .Select(c => $"{Path.GetFileName(c.FilePath)}@{File.GetLastWriteTimeUtc(c.FilePath):HH:mm:ss}").OrderBy(x => x);
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                $"category rename: moved {moved} → [{string.Join(", ", after)}]\n");
            Directory.Delete(dir, true);
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "meta: FAILED " + ex.Message + "\n"); }

        // right-click → Game submenu opens with the game list
        try
        {
            var probe = new ClipItem { FilePath = Path.Combine(_settings.OutputFolder, "x.mp4"), Created = DateTime.Now, Size = 1 };
            var game = new MenuItem { Header = "Game", DataContext = probe };
            game.Items.Add(new MenuItem { Header = "…" });
            game.SubmenuOpened += ClipGameMenu_Opened;
            var cm = new ContextMenu { Items = { game }, PlacementTarget = this, DataContext = probe };
            cm.IsOpen = true;
            await Task.Delay(300);
            game.IsSubmenuOpen = true;
            await Task.Delay(500);
            var headers = string.Join(", ", game.Items.OfType<MenuItem>().Select(m => m.Header));
            bool popup = game.Template?.FindName("PART_Popup", game) is System.Windows.Controls.Primitives.Popup { IsOpen: true };
            cm.IsOpen = false;
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), $"game menu: popup open={popup}, items=[{headers}]\n");
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "game menu: FAILED " + ex.Message + "\n"); }

        try { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), await SelfTestLibraryAsync() + "\n"); }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "library: FAILED " + ex + "\n"); }

        try
        {
            bool gfx = await Ffmpeg.HasGraphicsCaptureAsync();
            string r = "not in this ffmpeg";
            if (gfx)
            {
                var (code, err) = await Ffmpeg.RunAsync(new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                    "gfxcapture=monitor_idx=0:max_framerate=30", "-t", "2", "-f", "null", "-" }, TimeSpan.FromSeconds(20));
                r = $"exit={code} {err.Trim().Split('\n').LastOrDefault()}";
            }
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), $"graphics capture: available={gfx}, run: {r}\n");
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "graphics capture: FAILED " + ex.Message + "\n"); }
        // sync-check analysis on a synthetic clip whose beeps are exactly 70 ms after its flashes
        try
        {
            var f = Path.Combine(AppSettings.LocalDataDir, "synccheck-test.mp4");
            await Ffmpeg.RunAsync(new[] { "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "color=black:s=1280x720:r=60:d=20,drawbox=x=560:y=300:w=160:h=120:color=white:t=fill:enable='gte(t,12)*lt(mod(t-12,0.7),0.1)'",
                "-f", "lavfi", "-i", "aevalsrc='0.5*sin(2*PI*1000*t)*gte(t,12.07)*lt(mod(t-12.07,0.7),0.06)':s=48000:d=20",
                "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", f }, TimeSpan.FromSeconds(60));
            var r = await SyncCheck.AnalyzeAsync(f, 11);
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                $"sync check analysis: measured {(r.OffsetSeconds is { } o ? $"{o * 1000:0} ms" : "nothing")} (expected 70 ms) — {r.Detail}\n");
            File.Delete(f);
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "sync check analysis: FAILED " + ex.Message + "\n"); }
        try { if (_editor != null) File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), await _editor.SelfTestAudioSyncAsync() + "\n"); }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "audio sync UI: FAILED " + ex.Message + "\n"); }

        try { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), await SelfTestAudioPipeAsync() + "\n"); }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "audio pipe: FAILED " + ex.Message + "\n"); }
        {
            // clean-up must only sweep captures still carrying Savor's own name
            var names = new[] { "Call of Duty 2026-11-08 15.11.57", "Clip 2026-11-08 15.11.57 (2)", "Screenshot 2026-11-20 12.30.05",
                                "Recording 2026-11-08 15.11.57", "Call of Duty 2026-11-08 15.11.57 (edit)", "Call of Duty 2026-11-08 15.11.57 (merged)", "My best clip" };
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                "cleanup sweeps: " + string.Join(", ", names.Select(n => $"[{n}]={(ClipMeta.StampedPrefix(n) != null ? "yes" : "kept")}")) + "\n");
        }
        try
        {
            // themes: each one recolours the window straight away, then back to the saved one
            var themeResults = new List<string>();
            foreach (var t in Themes.All)
            {
                Themes.Apply(t);
                UpdateLayout();
                var want = Themes.Colors(t)["Bg"];
                var got = (Background as SolidColorBrush)?.Color;
                var accent = ((SolidColorBrush)FindResource("AccentBrush")).Color;
                themeResults.Add($"{t.Id}:{(got == want && accent == Themes.Colors(t)["Accent"] ? "ok" : $"WRONG bg {got}")}");
            }
            Themes.Apply(Themes.Get(_settings.Theme));
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), $"themes: {string.Join(", ", themeResults)} (now {Themes.Get(_settings.Theme).Name})\n");

            // GPU counters, read for Windows' desktop compositor (it always draws with the GPU, even on this
            // GPU-less CI machine), while a window is being redrawn so it has work to do
            var dwm = Process.GetProcessesByName("dwm").FirstOrDefault();
            string r = dwm == null ? "no dwm" : "no samples";
            if (dwm != null)
            {
                using var mon = new GpuUsage(new[] { dwm.Id });
                for (int i = 0; i < 6; i++) // even count: the window ends at its original size
                {
                    Width += i % 2 == 0 ? 40 : -40; // make the desktop redraw
                    await Task.Delay(600);
                    var u = mon.Sample();
                    if (u != null) r = (u.Count == 0 ? "counters found, no engines" : GpuUsage.Describe(u)) + $" ({u.Count} engine types)";
                }
            }
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "gpu usage counters (dwm): " + r + "\n");
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "gpu usage counters: FAILED " + ex.Message + "\n"); }
        try
        {
            // fit-to-size export through the real exporter: busy 720p60 footage, 20 s, into 3 MB
            var dir = Path.Combine(AppSettings.LocalDataDir, "size-test");
            Directory.CreateDirectory(dir);
            var src = Path.Combine(dir, "src.mp4");
            await Ffmpeg.RunAsync(new[] { "-hide_banner", "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=60:d=20",
                "-f", "lavfi", "-i", "sine=f=440:d=20", "-vf", "noise=alls=20:allf=t", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "18",
                "-c:a", "aac", "-shortest", src }, TimeSpan.FromSeconds(120));
            var outp = Path.Combine(dir, "out.mp4");
            const long target = 3 * 1048576;
            var plan = ClipExporter.PlanForSize(target, 20, 1280, 720, 60);
            var sw = Stopwatch.StartNew();
            await ClipExporter.ExportAsync(new ExportRequest { Input = src, Output = outp, Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(20), TargetBytes = target },
                null, QualityPreset.High, null, CancellationToken.None);
            var (_, info) = await Ffmpeg.RunAsync(new[] { "-hide_banner", "-i", outp }, TimeSpan.FromSeconds(10));
            var v = System.Text.RegularExpressions.Regex.Match(info, @"Video: (\w+).*?(\d{2,5}x\d{2,5}).*?([\d.]+) fps");
            long size = new FileInfo(outp).Length;
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                $"fit to size: {size / 1048576.0:0.00} MB of {target / 1048576} MB {(size <= target ? "OK" : "OVER")}, plan {plan?.Describe(1280, 720)}, got {v.Groups[1].Value} {v.Groups[2].Value} {v.Groups[3].Value} fps, audio streams {System.Text.RegularExpressions.Regex.Matches(info, @"Stream #\d+:\d+\S*: Audio:").Count}, {sw.Elapsed.TotalSeconds:0.0} s" +
                $"; 10-min clip into 20 MB: {(ClipExporter.PlanForSize(20 * 1048576L, 600, 2560, 1440, 60) == null ? $"refused, max {ClipExporter.MaxSecondsForSize(20 * 1048576L, 2560, 1440):0} s" : "planned")}\n");
            try { Directory.Delete(dir, true); } catch { }
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "fit to size: FAILED " + ex.Message + "\n"); }
        try
        {
            // older clips not made by Savor: setting a game must stick even where the hidden stream can't be written
            var dir = Path.Combine(AppSettings.LocalDataDir, "oldclip-test");
            Directory.CreateDirectory(dir);
            var a = Path.Combine(dir, "W slide.mp4");
            var b = Path.Combine(dir, "death bird.mp4");
            await Ffmpeg.RunAsync(new[] { "-hide_banner", "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:d=1", a }, TimeSpan.FromSeconds(30));
            File.Copy(a, b, true);
            File.SetAttributes(b, FileAttributes.ReadOnly); // read-only: the stream write fails, like on exFAT/FAT drives
            var before = Library.Scan(dir).Select(c => $"{c.Name}={c.Game ?? "none"}");
            foreach (var c in Library.Scan(dir)) Library.SetGame(c, c.Name == "W slide" ? "Call of Duty" : "Dark Souls");
            var after = Library.Scan(dir).Select(c => $"{c.Name}={c.Game ?? "none"}");
            ClipMeta.Forget(b);
            File.SetAttributes(b, FileAttributes.Normal);
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                $"old clips game: before [{string.Join(", ", before)}] after [{string.Join(", ", after)}]\n");
            try { Directory.Delete(dir, true); } catch { }
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "old clips game: FAILED " + ex.Message + "\n"); }
        try { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), await SelfTestFrameCheckAsync() + "\n"); }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "frame check: FAILED " + ex.Message + "\n"); }

        try { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), await SelfTestNoiseAsync() + "\n"); }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "noise: FAILED " + ex.Message + "\n"); }

        // category rename UI: right-click → Rename swaps the chip for a text box
        try
        {
            var chip = new RadioButton { Content = "Test" };
            GameFilters.Children.Add(chip);
            StartCategoryRename(chip, "Test");
            bool ok = GameFilters.Children.OfType<TextBox>().Any() && !GameFilters.Children.Contains(chip);
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), $"category rename UI: {(ok ? "OK" : "box missing")}\n");
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), "category rename UI: FAILED " + ex.Message + "\n"); }
        _filterSignature = "";
        ReloadClips();

        try
        {
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"),
                "diagnostics:\n" + await BuildDiagnosticsAsync() + "\n");
        }
        catch (Exception ex) { LogError("Diagnostics self-test", ex); }

        try
        {
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), await _editor.SelfTestMarkersAsync() + "\n");
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), await _editor.SelfTestEarlyScrubAsync() + "\n");
            var result = await _editor.SelfTestScrubAsync();
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), result + "\n");
        }
        catch (Exception ex) { LogError("Scrub self-test", ex); }
    }

    static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var d in FindAll<T>(c)) yield return d;
        }
    }

    static readonly bool SelfTesting = Environment.GetEnvironmentVariable("SAVOR_SELFTEST_TRAY") == "1";

    /// <summary>CI only: notes what happened, for the automated tray test.</summary>
    static void SelfLog(string line)
    {
        if (!SelfTesting) return;
        try { File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "selftest.log"), $"{DateTime.Now:HH:mm:ss} {line}\n"); } catch { }
    }

    static void LogError(string where, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.LocalDataDir);
            File.AppendAllText(Path.Combine(AppSettings.LocalDataDir, "errors.log"), $"{DateTime.Now:u} {where}: {ex}\n\n");
        }
        catch { }
    }

    void OpenEditorCore(string path)
    {
        if (!File.Exists(path)) { Notify("File not found", Path.GetFileName(path), error: true); return; }
        if (_editor == null)
        {
            _editor = new ClipEditor();
            _editor.CloseRequested += CloseEditor;
            _editor.PlayingChanged += playing => _engine.YieldGpu(playing);
            _editor.Exported += _ => ReloadClips();
            _editor.Renamed += _ => ReloadClips();
            EditorPage.Children.Add(_editor);
        }
        if (SettingsPage.Visibility == Visibility.Visible) SettingsPage.Visibility = Visibility.Collapsed;
        _loadingUi = true;
        CapturesTab.IsChecked = true;
        _loadingUi = false;
        StudioPage.Visibility = Visibility.Collapsed;
        var from = CapturesPage.Visibility == Visibility.Visible ? (FrameworkElement)CapturesPage : StudioPage;
        SwitchPage(EditorPage, from);
        CapturesPage.Visibility = Visibility.Collapsed;
        _editor.Open(path, _settings, () => _engine.Encoder?.Def);
    }

    void CloseEditor()
    {
        if (_editor != null)
        {
            _editor.Close();
            EditorPage.Children.Clear();   // drop the whole editor so its video memory goes too
            _editor = null;
            _engine.YieldGpu(false);
        }
        SwitchPage(CapturesPage, EditorPage);
        _mainPage = CapturesPage;
        ReloadClips();
        // give the decoder's memory back now rather than at the next GC
        Dispatcher.BeginInvoke(() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true), DispatcherPriority.ApplicationIdle);
    }
    void ClipReveal_Click(object sender, RoutedEventArgs e) { if (ClipFrom(sender) is { } c) Reveal(c.FilePath); }

    void ClipCopy_Click(object sender, RoutedEventArgs e)
    {
        if (ClipFrom(sender) is not { } c) return;
        try
        {
            var files = new System.Collections.Specialized.StringCollection { c.FilePath };
            Clipboard.SetFileDropList(files);
            Notify("Copied", "Paste it into Discord, a chat, or a folder.");
        }
        catch { }
    }

    void ClipDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ClipFrom(sender) is not { } c) return;
        StopHover();
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(c.FilePath,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        catch (Exception ex) { Notify("Couldn't delete", ex.Message, error: true); }
        ReloadClips();
    }

    static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    static void Reveal(string path)
    {
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
    }

    void OpenOutputFolder()
    {
        try
        {
            Directory.CreateDirectory(_settings.OutputFolder);
            Process.Start(new ProcessStartInfo(_settings.OutputFolder) { UseShellExecute = true });
        }
        catch { }
    }

    // ===================== hotkeys =====================

    const string HotkeyHelp = "Click a shortcut, then press any key or combo — even Delete, a lone Ctrl, or mouse 4/5. Esc cancels, × removes it.";

    void RegisterHotkeys()
    {
        if (_hotkeys == null) return;
        _hotkeys.UnregisterAll();
        _hotkeys.Register(_settings.SaveClipHotkey, () => _ = SaveClipAsync(viaHotkey: true));
        _hotkeys.Register(_settings.RecordHotkey, () => _ = ToggleRecordAsync());
        _hotkeys.Register(_settings.BufferHotkey, () => _ = ToggleBufferAsync());
        _hotkeys.Register(_settings.MarkerHotkey, AddMarker);
        _hotkeys.Register(_settings.ScreenshotHotkey, () => _ = TakeScreenshotAsync());

        // flag the same shortcut used for two actions
        var all = new[] { _settings.SaveClipHotkey, _settings.RecordHotkey, _settings.BufferHotkey, _settings.MarkerHotkey, _settings.ScreenshotHotkey }
            .Where(h => !h.IsEmpty).Select(h => h.ToString()).ToList();
        var dupes = all.GroupBy(x => x).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        HotkeyNote.Text = dupes.Count == 0 ? HotkeyHelp : $"{string.Join(", ", dupes)} is set for more than one action — it will trigger both.";
        HotkeyNote.Foreground = (Brush)FindResource(dupes.Count == 0 ? "MutedBrush" : "RecBrush");
    }

    HotkeyBinding BindingFor(Button b) => (string)b.Tag switch
    {
        "save" => _settings.SaveClipHotkey,
        "record" => _settings.RecordHotkey,
        "marker" => _settings.MarkerHotkey,
        "shot" => _settings.ScreenshotHotkey,
        _ => _settings.BufferHotkey
    };

    void SetBinding(Button b, HotkeyBinding hk)
    {
        switch ((string)b.Tag)
        {
            case "save": _settings.SaveClipHotkey = hk; break;
            case "record": _settings.RecordHotkey = hk; break;
            case "marker": _settings.MarkerHotkey = hk; break;
            case "shot": _settings.ScreenshotHotkey = hk; break;
            default: _settings.BufferHotkey = hk; break;
        }
    }

    Key _pendingModifier = Key.None;

    void Hotkey_Click(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender;
        if (_capturingHotkey == b) return;
        // Ignore clicks synthesized by Space/Enter right after binding a combo.
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice) return;
        if (_capturingHotkey != null) EndHotkeyCapture();
        _capturingHotkey = b;
        _pendingModifier = Key.None;
        if (_hotkeys != null) _hotkeys.Suspended = true; // so pressing the current combo doesn't fire it
        b.Content = "Press a key…";
        b.BorderBrush = (Brush)FindResource("AccentBrush");
        b.Focus();
    }

    static bool IsModifier(Key k) => k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    void Hotkey_KeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingHotkey != sender) return;
        e.Handled = true;
        var key = e.Key switch { Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, _ => e.Key };
        if (key is Key.DeadCharProcessed or Key.None) return;

        if (IsModifier(key))
        {
            // might become a lone-modifier hotkey if released without another key
            if (!e.IsRepeat) _pendingModifier = key;
            ((Button)sender).Content = ModifierPreview(Keyboard.Modifiers) + "…";
            return;
        }
        _pendingModifier = Key.None;
        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None) { EndHotkeyCapture(); return; }

        SetBinding((Button)sender, new HotkeyBinding(Keyboard.Modifiers, key));
        _settings.Save();
        EndHotkeyCapture();
    }

    void Hotkey_KeyUp(object sender, KeyEventArgs e)
    {
        if (_capturingHotkey != sender) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_pendingModifier != Key.None && key == _pendingModifier)
        {
            SetBinding((Button)sender, new HotkeyBinding(ModifierKeys.None, key));
            _pendingModifier = Key.None;
            _settings.Save();
            EndHotkeyCapture();
        }
    }

    void Hotkey_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_capturingHotkey != sender) return;
        string? button = e.ChangedButton switch
        {
            MouseButton.XButton1 => "XButton1",
            MouseButton.XButton2 => "XButton2",
            MouseButton.Middle => "Middle",
            _ => null
        };
        if (button == null) return; // left/right clicks just interact with the button
        e.Handled = true;
        SetBinding((Button)sender, HotkeyBinding.ForMouse(Keyboard.Modifiers, button));
        _settings.Save();
        EndHotkeyCapture();
    }

    void HotkeyClear_Click(object sender, RoutedEventArgs e)
    {
        var tag = (string)((Button)sender).Tag;
        var target = tag switch { "save" => SaveClipHotkeyButton, "record" => RecordHotkeyButton, "marker" => MarkerHotkeyButton, "shot" => ScreenshotHotkeyButton, _ => BufferHotkeyButton };
        if (_capturingHotkey != null) EndHotkeyCapture();
        SetBinding(target, new HotkeyBinding());
        _settings.Save();
        target.Content = BindingFor(target).ToString();
        RegisterHotkeys();
        RefreshState();
    }

    static string ModifierPreview(ModifierKeys m)
    {
        var parts = new List<string>();
        if (m.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (m.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (m.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (m.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        return string.Join(" + ", parts) + " +";
    }

    void Hotkey_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_capturingHotkey == sender) EndHotkeyCapture();
    }

    void EndHotkeyCapture()
    {
        var b = _capturingHotkey;
        _capturingHotkey = null;
        if (b != null)
        {
            b.ClearValue(BorderBrushProperty);
            b.Content = BindingFor(b).ToString();
        }
        if (_hotkeys != null) _hotkeys.Suspended = false;
        RegisterHotkeys();
        RefreshState();
    }

    // ===================== settings page =====================

    void LoadSettingsIntoUi()
    {
        _loadingUi = true;
        try
        {
            DisplayCombo.Items.Clear();
            foreach (var d in _displays) DisplayCombo.Items.Add(new ComboBoxItem { Content = d.Label, Tag = d.OutputIndex });
            SelectByTag(DisplayCombo, _engine.Display?.OutputIndex ?? 0);

            FpsCombo.Items.Clear();
            foreach (var f in new[] { 30, 60, 120, 144, 165, 240 })
                FpsCombo.Items.Add(new ComboBoxItem { Content = $"{f} fps", Tag = f });
            if (!SelectByTag(FpsCombo, _settings.Fps)) SelectByTag(FpsCombo, 60);
            FillResolutions();
            SelectByTag(CaptureMethodCombo, _settings.GraphicsCapture ? "wgc" : "dda");
            ShowPriority();

            QualityCombo.Items.Clear();
            foreach (var (q, label) in new[] {
                (QualityPreset.Low, "Low · smallest files"), (QualityPreset.Medium, "Medium"),
                (QualityPreset.High, "High · recommended"), (QualityPreset.Ultra, "Ultra · near lossless") })
                QualityCombo.Items.Add(new ComboBoxItem { Content = label, Tag = q });
            SelectByTag(QualityCombo, _settings.Quality);

            PopulateEncoderCombo();
            CursorToggle.IsChecked = _settings.CaptureCursor;
            DropWarnToggle.IsChecked = _settings.WarnDroppedFrames;
            BuildThemePicker();
            GpuGuardToggle.IsChecked = _settings.GpuGuard;

            ReplaySlider.Value = _settings.ReplaySeconds;
            ReplayValue.Text = FormatShort(_settings.ReplaySeconds);
            AutoBufferToggle.IsChecked = _settings.StartBufferOnLaunch;

            DesktopAudioToggle.IsChecked = _settings.DesktopAudio;
            SeparateTracksToggle.IsChecked = _settings.SeparateAudioTracks;
            NoiseToggle.IsChecked = _settings.MicNoiseSuppression;
            RefreshAppTracksList();
            DesktopVolumeSlider.Value = _settings.DesktopVolume * 100;
            DesktopVolumeValue.Text = $"{_settings.DesktopVolume * 100:0}%";
            MicCombo.Items.Clear();
            MicCombo.Items.Add(new ComboBoxItem { Content = "Off", Tag = "" });
            MicCombo.Items.Add(new ComboBoxItem { Content = "Default microphone", Tag = "default" });
            foreach (var m in AudioMixer.Microphones()) MicCombo.Items.Add(new ComboBoxItem { Content = m.Name, Tag = m.Id });
            if (!SelectByTag(MicCombo, _settings.MicDeviceId ?? "")) SelectByTag(MicCombo, "");
            MicVolumeSlider.Value = _settings.MicVolume * 100;
            MicVolumeValue.Text = $"{_settings.MicVolume * 100:0}%";

            OutputFolderText.Text = _settings.OutputFolder;
            ContainerCombo.Items.Clear();
            ContainerCombo.Items.Add(new ComboBoxItem { Content = "MP4", Tag = "mp4" });
            ContainerCombo.Items.Add(new ComboBoxItem { Content = "MKV", Tag = "mkv" });
            SelectByTag(ContainerCombo, _settings.Container);

            SaveClipHotkeyButton.Content = _settings.SaveClipHotkey.ToString();
            RecordHotkeyButton.Content = _settings.RecordHotkey.ToString();
            BufferHotkeyButton.Content = _settings.BufferHotkey.ToString();
            MarkerHotkeyButton.Content = _settings.MarkerHotkey.ToString();
            ScreenshotHotkeyButton.Content = _settings.ScreenshotHotkey.ToString();

            StartupToggle.IsChecked = StartupManager.IsEnabled;
            TrayToggle.IsChecked = _settings.CloseToTray;
            NotifyToggle.IsChecked = _settings.ShowNotifications;
            IsleToggle.IsChecked = _settings.ShowOnIsle;
            SoundToggle.IsChecked = _settings.PlaySaveSound;
            SoundVolumeSlider.Value = Math.Round(_settings.SaveSoundVolume * 100);
            SoundVolumeValue.Text = $"{SoundVolumeSlider.Value:0}%";
            SoundVolumeRow.Visibility = _settings.PlaySaveSound ? Visibility.Visible : Visibility.Collapsed;
            StorageCombo.Items.Clear();
            foreach (var (gb, label) in new[] { (0, "No limit"), (10, "10 GB"), (25, "25 GB"), (50, "50 GB"), (100, "100 GB"), (250, "250 GB"), (500, "500 GB") })
                StorageCombo.Items.Add(new ComboBoxItem { Content = label, Tag = gb });
            if (!SelectByTag(StorageCombo, _settings.StorageLimitGb)) SelectByTag(StorageCombo, 0);
            UpdateStorageDesc();

            VersionText.Text = $"Savor {Updater.Current}";
            AboutText.Text = $"FFmpeg: {Ffmpeg.Path ?? "not found"}";
        }
        finally { _loadingUi = false; }
    }

    void PopulateEncoderCombo()
    {
        bool wasLoading = _loadingUi;
        _loadingUi = true;
        try
        {
            EncoderCombo.Items.Clear();
            var auto = Ffmpeg.Pick(_encoders, "auto");
            EncoderCombo.Items.Add(new ComboBoxItem { Content = auto != null ? $"Auto ({auto.Name})" : "Auto", Tag = "auto" });
            foreach (var e in _encoders) EncoderCombo.Items.Add(new ComboBoxItem { Content = e.Name, Tag = e.Def.Id });
            if (!SelectByTag(EncoderCombo, _settings.EncoderId)) SelectByTag(EncoderCombo, "auto");
            EncoderDesc.Text = EncoderDescription();
        }
        finally { _loadingUi = wasLoading; }
    }

    string EncoderDescription()
    {
        if (_encoders.Count == 0) return "No encoders detected yet.";
        string found = $"{_encoders.Count} working encoder{(_encoders.Count == 1 ? "" : "s")} found.";
        if (_encoders.Any(e => e.Def.Vendor != "cpu"))
            return _settings.EncoderId != "auto" && _encoders.FirstOrDefault(e => e.Def.Id == _settings.EncoderId)?.Def.Vendor == "cpu"
                ? found + " ⚠ The CPU encoder is selected even though a GPU encoder works here: it's much heavier on games and can make clips choppy. Pick Auto or a GPU encoder."
                : found + " GPU encoders keep games running smoothly.";

        // CPU only: say why, so it can be fixed (usually an outdated graphics driver)
        var gpus = GpuInfo.Adapters();
        var reasons = _encoderFailures
            .Select(f => Ffmpeg.ExplainFailure(f.Key, f.Value, gpus))
            .Where(r => r != null).ToList();
        string gpuText = string.Join(", ", gpus.Select(g => $"{g.Name} (driver {g.FriendlyVersion})"));
        if (reasons.Count > 0)
            return "Only the CPU encoder works, which is heavier on games. " + string.Join(" ", reasons) +
                   " Then press ↻ to re-detect." + (gpuText.Length > 0 ? $"\nDetected: {gpuText}" : "");
        return gpus.Count == 0
            ? "Only the CPU encoder works: no NVIDIA, AMD or Intel graphics found."
            : $"Only the CPU encoder works, which is heavier on games. Updating your graphics driver may enable GPU encoding.\nDetected: {gpuText}";
    }

    static bool SelectByTag(ComboBox combo, object tag)
    {
        foreach (ComboBoxItem item in combo.Items)
            if (Equals(item.Tag, tag)) { combo.SelectedItem = item; return true; }
        return false;
    }

    static T? SelectedTag<T>(ComboBox combo) => combo.SelectedItem is ComboBoxItem { Tag: T t } ? t : default;

    static string FormatShort(int s) => s < 60 ? $"{s}s" : $"{s / 60}:{s % 60:00}";

    /// <summary>Native size plus common smaller sizes for the chosen display.</summary>
    void FillResolutions()
    {
        bool was = _loadingUi;
        _loadingUi = true;
        try
        {
            var d = _displays.FirstOrDefault(x => x.OutputIndex == SelectedTag<int>(DisplayCombo)) ?? _engine.Display ?? _displays.FirstOrDefault();
            ResolutionCombo.Items.Clear();
            ResolutionCombo.Items.Add(new ComboBoxItem { Content = d != null ? $"Native  ·  {d.Width}×{d.Height}" : "Native", Tag = 0 });
            foreach (var h in new[] { 2160, 1440, 1080, 900, 720 })
                if (Ffmpeg.OutputSize(d, h) is { } sz)
                    ResolutionCombo.Items.Add(new ComboBoxItem { Content = $"{h}p  ·  {sz.W}×{sz.H}", Tag = h });
            if (!SelectByTag(ResolutionCombo, _settings.OutputHeight)) SelectByTag(ResolutionCombo, 0);
        }
        finally { _loadingUi = was; }
    }

    /// <summary>When recording below native size, checks once whether the GPU can do the resizing (no CPU cost).</summary>
    async Task PrepareScaleAsync()
    {
        var size = Ffmpeg.OutputSize(_engine.Display, _settings.OutputHeight);
        var enc = _engine.Encoder;
        if (size is not { } sz || enc == null || enc.Pipeline != CapturePipeline.DdaDirect) { _engine.GpuScale = false; return; }
        var key = $"{enc.Key}|{sz.W}x{sz.H}|{Ffmpeg.Stamp()}|{GpuInfo.Stamp()}";
        if (_settings.GpuScaleTests.TryGetValue(key, out var ok)) { _engine.GpuScale = ok; return; }

        // not checked yet: resize on the CPU (always works) until the GPU check says otherwise
        _engine.GpuScale = false;
        ok = await Task.Run(() => Ffmpeg.TestGpuScaleAsync(enc, sz));
        if (_settings.GpuScaleTests.Count > 16) _settings.GpuScaleTests.Clear();
        _settings.GpuScaleTests[key] = ok;
        _settings.Save();
        // only apply if the settings are still the ones that were tested
        if (Ffmpeg.OutputSize(_engine.Display, _settings.OutputHeight) != size || !ReferenceEquals(_engine.Encoder, enc)) return;
        if (ok && !_engine.GpuScale)
        {
            _engine.GpuScale = true;
            _captureDirty = true;
            if (SettingsPage.Visibility != Visibility.Visible) _ = ApplyCaptureChangesAsync();
        }
    }

    // ----- themes -----

    /// <summary>One small preview tile per theme: its background, a panel, and its accent.</summary>
    void BuildThemePicker()
    {
        ThemePicker.Children.Clear();
        var current = Themes.Get(_settings.Theme);
        foreach (var t in Themes.All)
        {
            var c = Themes.Colors(t);
            Brush B(string k) { var b = new SolidColorBrush(c[k]); b.Freeze(); return b; }
            bool on = t.Id == current.Id;
            var swatch = new Grid { Width = 112, Height = 62 };
            swatch.Children.Add(new Border { Background = B("Bg"), CornerRadius = new CornerRadius(7) });
            var panel = new Border { Background = B("Surface2"), CornerRadius = new CornerRadius(5), Margin = new Thickness(10, 10, 10, 10),
                                     BorderBrush = B("Edge"), BorderThickness = new Thickness(1) };
            var lines = new StackPanel { Margin = new Thickness(8, 8, 8, 0) };
            lines.Children.Add(new Border { Height = 4, Width = 46, CornerRadius = new CornerRadius(2), Background = B("Text"), HorizontalAlignment = HorizontalAlignment.Left });
            lines.Children.Add(new Border { Height = 4, Width = 30, CornerRadius = new CornerRadius(2), Background = B("Muted"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 0) });
            panel.Child = lines;
            swatch.Children.Add(panel);
            swatch.Children.Add(new Border { Width = 18, Height = 10, CornerRadius = new CornerRadius(5), Background = B("Accent"),
                                             HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 18, 18) });
            var tile = new StackPanel();
            tile.Children.Add(new Border { Child = swatch, CornerRadius = new CornerRadius(9), Padding = new Thickness(2), BorderThickness = new Thickness(2),
                                           BorderBrush = on ? (Brush)FindResource("AccentBrush") : Brushes.Transparent });
            var name = new TextBlock { Text = t.Name, FontSize = 12, Margin = new Thickness(2, 6, 0, 0) };
            name.SetResourceReference(TextBlock.ForegroundProperty, on ? "TextBrush" : "MutedBrush");
            tile.Children.Add(name);
            var button = new Button { Content = tile, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(4), Margin = new Thickness(0, 0, 8, 8),
                                      ToolTip = t.Name, Cursor = Cursors.Hand };
            var id = t.Id;
            button.Click += (_, _) => PickTheme(id);
            ThemePicker.Children.Add(button);
        }
    }

    void PickTheme(string id)
    {
        if (_settings.Theme == id) return;
        _settings.Theme = id;
        _settings.Save();
        var old = SnapshotWindow();
        var from = Mouse.GetPosition(FxLayer);
        Themes.Apply(Themes.Get(id));
        BuildThemePicker(); // move the selection outline
        if (old != null) RevealTheme(old, from);
    }

    /// <summary>A still of the window as it looks now (for the theme reveal), or null if it can't be taken.</summary>
    Image? SnapshotWindow()
    {
        try
        {
            double w = RootGrid.ActualWidth, h = RootGrid.ActualHeight;
            if (w < 1 || h < 1 || !IsVisible) return null;
            var dpi = VisualTreeHelper.GetDpi(this);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var rect = new Rect(0, 0, w, h);
                dc.DrawRectangle((Brush)FindResource("BgBrush"), null, rect); // the old theme's background
                dc.DrawRectangle(new VisualBrush(RootGrid) { Viewbox = rect, ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill }, null, rect);
            }
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)Math.Ceiling(w * dpi.DpiScaleX), (int)Math.Ceiling(h * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Render(dv);
            bmp.Freeze();
            return new Image { Source = bmp, Width = w, Height = h, Stretch = Stretch.Fill };
        }
        catch (Exception ex) { SelfLog("theme snapshot: " + ex.Message); return null; }
    }

    /// <summary>
    /// The new theme spreads across the window in a circle from where you clicked (hub: "Theme reveal"): the old look
    /// sits on top as a still and a growing hole is cut in it, then the still is dropped.
    /// </summary>
    void RevealTheme(Image old, Point from)
    {
        double w = old.Width, h = old.Height;
        if (from.X < 0 || from.Y < 0 || from.X > w || from.Y > h) from = new Point(w / 2, h / 2);
        double reach = new[] { new Point(0, 0), new Point(w, 0), new Point(0, h), new Point(w, h) }.Max(c => (c - from).Length);
        var hole = new EllipseGeometry(from, 0, 0);
        old.Clip = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, w, h)), hole);
        Canvas.SetLeft(old, 0);
        Canvas.SetTop(old, 0);
        FxLayer.Children.Add(old);
        var dur = TimeSpan.FromMilliseconds(560);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var grow = new DoubleAnimation(0, reach, dur) { EasingFunction = ease };
        grow.Completed += (_, _) => FxLayer.Children.Remove(old);
        hole.BeginAnimation(EllipseGeometry.RadiusXProperty, new DoubleAnimation(0, reach, dur) { EasingFunction = ease });
        hole.BeginAnimation(EllipseGeometry.RadiusYProperty, grow);
    }

    void GpuGuard_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.GpuGuard = GpuGuardToggle.IsChecked == true;
        _engine.GpuGuardEnabled = _settings.GpuGuard;
        _settings.Save();
    }

    void DropWarn_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.WarnDroppedFrames = DropWarnToggle.IsChecked == true;
        _settings.Save();
    }

    /// <summary>Capture keeps missing screen frames: say so now, with the most likely fix for this PC.</summary>
    void OnFramesDropping(int freezes)
    {
        if (!_settings.WarnDroppedFrames) return;
        string why = _engine.GpuPriority switch
        {
            "realtime" => "If a game is using all of your GPU, cap its frame rate a little below what it normally reaches.",
            _ when !IsElevated => "Restart Savor as administrator (Settings → Capture priority) so capture keeps up when a game maxes out your GPU, or cap the game's frame rate a little lower.",
            _ => "Cap the game's frame rate a little below what it normally reaches, so capture gets a share of the GPU.",
        };
        ToastWindow.Notify("Clips may look choppy",
               $"Capture missed screen frames {freezes} times in the last 30 seconds. {why} If it keeps happening, use Settings → About → Copy diagnostics and send it over.",
               error: true, actionText: "Settings", action: () => { ShowFromTray(); if (SettingsPage.Visibility != Visibility.Visible) Settings_Click(this, new RoutedEventArgs()); },
               icon: "frames", spikes: _engine.RecentFreezeSpots());
    }

    async void Capture_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        if (ReferenceEquals(sender, DisplayCombo)) FillResolutions();
        _settings.OutputHeight = SelectedTag<int>(ResolutionCombo);
        if (CaptureMethodRow.Visibility == Visibility.Visible)
        {
            _settings.GraphicsCapture = (CaptureMethodCombo.SelectedItem as ComboBoxItem)?.Tag as string == "wgc";
            _engine.UseGraphicsCapture = _settings.GraphicsCapture;
        }
        _settings.DisplayIndex = SelectedTag<int>(DisplayCombo);
        int fps = SelectedTag<int>(FpsCombo);
        _settings.Fps = fps > 0 ? fps : 60;
        if (QualityCombo.SelectedItem is ComboBoxItem { Tag: QualityPreset q }) _settings.Quality = q;
        _settings.EncoderId = SelectedTag<string>(EncoderCombo) ?? "auto";
        if (EncoderDesc != null) EncoderDesc.Text = EncoderDescription();
        _settings.CaptureCursor = CursorToggle.IsChecked == true;
        _settings.DesktopAudio = DesktopAudioToggle.IsChecked == true;
        _settings.SeparateAudioTracks = SeparateTracksToggle.IsChecked == true;
        _settings.MicNoiseSuppression = NoiseToggle.IsChecked == true;
        RefreshAppTracksList();
        var mic = SelectedTag<string>(MicCombo);
        _settings.MicDeviceId = string.IsNullOrEmpty(mic) ? null : mic;
        _settings.Save();

        _engine.Display = _displays.FirstOrDefault(d => d.OutputIndex == _settings.DisplayIndex) ?? _displays.FirstOrDefault();
        _engine.Encoder = Ffmpeg.Pick(_encoders, _settings.EncoderId, _settings.DirectCaptureOff);
        _captureDirty = true; // before any await, so leaving Settings right away still applies the change
        try { await PrepareScaleAsync(); } catch { _engine.GpuScale = false; }
        ApplyNote.Visibility = _engine.Recording ? Visibility.Visible : Visibility.Collapsed;
        RefreshState();
    }

    void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingUi || DesktopVolumeValue == null || MicVolumeValue == null) return;
        _settings.DesktopVolume = DesktopVolumeSlider.Value / 100;
        _settings.MicVolume = MicVolumeSlider.Value / 100;
        DesktopVolumeValue.Text = $"{DesktopVolumeSlider.Value:0}%";
        MicVolumeValue.Text = $"{MicVolumeSlider.Value:0}%";
        // volume applies live, no restart needed
        SaveSoon();
        ApplyLiveAudio();
    }

    void ReplaySlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingUi || ReplayValue == null) return;
        _settings.ReplaySeconds = (int)ReplaySlider.Value;
        ReplayValue.Text = FormatShort(_settings.ReplaySeconds);
        SaveSoon();
        RefreshState();
    }

    DispatcherTimer? _chimePreview;

    void SoundVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingUi || SoundVolumeValue == null) return;
        _settings.SaveSoundVolume = SoundVolumeSlider.Value / 100;
        SoundVolumeValue.Text = $"{SoundVolumeSlider.Value:0}%";
        SaveSoon();
        // preview once the slider settles (on release, or a short pause while dragging / using arrow keys)
        if (_chimePreview == null)
        {
            _chimePreview = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _chimePreview.Tick += (_, _) => { _chimePreview!.Stop(); if (_settings.PlaySaveSound) Chime.Play(_settings.SaveSoundVolume); };
        }
        _chimePreview.Stop();
        _chimePreview.Start();
    }

    void General_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.StartBufferOnLaunch = AutoBufferToggle.IsChecked == true;
        _settings.CloseToTray = TrayToggle.IsChecked == true;
        _settings.ShowNotifications = NotifyToggle.IsChecked == true;
        _settings.ShowOnIsle = IsleToggle.IsChecked == true;
        bool soundWasOn = _settings.PlaySaveSound;
        _settings.PlaySaveSound = SoundToggle.IsChecked == true;
        if (_settings.PlaySaveSound && !soundWasOn) Chime.Play(_settings.SaveSoundVolume); // let them hear it
        SoundVolumeRow.Visibility = _settings.PlaySaveSound ? Visibility.Visible : Visibility.Collapsed;
        var container = SelectedTag<string>(ContainerCombo) ?? "mp4";
        _settings.Container = container;
        if (ReferenceEquals(sender, StartupToggle)) StartupManager.Set(StartupToggle.IsChecked == true);
        _settings.Save();
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where Savor saves captures",
            InitialDirectory = Directory.Exists(_settings.OutputFolder) ? _settings.OutputFolder : null,
        };
        if (dlg.ShowDialog(this) == true)
        {
            _settings.OutputFolder = dlg.FolderName;
            OutputFolderText.Text = dlg.FolderName;
            _settings.Save();
            _clips.Clear();
            ReloadClips();
        }
    }

    async void Redetect_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsRunning)
        {
            Notify("Turn off capture first", "Stop the replay buffer and recording, then re-detect encoders.", error: true);
            return;
        }
        await DetectEncodersAsync(force: true);
    }

    async Task ApplyCaptureChangesAsync()
    {
        if (!_captureDirty) return;
        try
        {
            if (await _engine.RestartIfIdleAsync())
            {
                _captureDirty = false;
                ApplyNote.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    // ===================== capture priority =====================

    static readonly bool IsElevated = new System.Security.Principal.WindowsPrincipal(
        System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    void ShowPriority()
    {
        ElevateButton.Visibility = IsElevated ? Visibility.Collapsed : Visibility.Visible;
        // say what Windows actually applied, not what we asked for
        var gp = _engine.GpuPriority;
        const string cap = " Capping the game's FPS a little below its usual maximum also helps.";
        PriorityText.Text = gp switch
        {
            "realtime" => "Realtime: capture keeps up even when a game uses 100% of your GPU.",
            "high" => IsElevated ? "High (Windows didn't allow realtime)." + cap
                                 : "High. If clips stutter in games that max out your GPU, restart Savor as administrator for realtime priority (the same thing OBS does)." + cap,
            "pending" => "Applying… (check again in a few seconds)",
            _ when !_engine.IsRunning => "Applied when capture starts.",
            _ => "Normal: Windows didn't accept a higher GPU priority on this PC, so games that max out your GPU can make clips stutter." + cap
        };
        if (gp == "pending") _ = Task.Delay(2000).ContinueWith(_ => Dispatcher.InvokeAsync(ShowPriority));
    }

    async void Elevate_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.Recording) { Notify("Recording in progress", "Stop the recording first, then restart.", error: true); return; }
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        try
        {
            Process.Start(new ProcessStartInfo(exe, "--restart") { UseShellExecute = true, Verb = "runas" });
        }
        catch (System.ComponentModel.Win32Exception) { return; } // the Windows prompt was declined
        await ExitAsync(); // the new Savor waits for this one to close
    }

    // ===================== audio sync check =====================

    bool _syncChecking;

    async void SyncCheck_Click(object sender, RoutedEventArgs e) => await RunSyncCheckAsync();

    /// <summary>
    /// Measures this PC's audio/video offset end to end: flashes a white square in the middle of the captured display
    /// while playing a beep (8 times), saves the replay buffer, measures flash vs beep in the clip, and applies the
    /// correction to future captures.
    /// </summary>
    async Task<string> RunSyncCheckAsync()
    {
        if (_syncChecking) return "busy";
        if (!_engine.BufferActive || !_engine.IsRunning)
        {
            SyncCheckText.Text = "Turn on the replay buffer first (Alt + F8), then try again.";
            return SyncCheckText.Text;
        }
        if (!_settings.DesktopAudio || _settings.DesktopMuted)
        {
            SyncCheckText.Text = "Turn on desktop audio (and unmute it) first — the test listens for its own beeps.";
            return SyncCheckText.Text;
        }
        _syncChecking = true;
        SyncCheckButton.IsEnabled = false;
        string? clip = null;
        try
        {
            SyncCheckText.Text = "Checking… a square will flash in the middle of your screen with a few beeps. Keep other sounds paused.";
            await Task.Delay(2500); // make sure the buffer has recorded a little since any restart

            // flash window on the captured display (physical pixels, so it's exactly where the capture looks)
            var d = _engine.Display ?? _displays.FirstOrDefault();
            var flash = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false,
                ShowActivated = false, Background = Brushes.Black, Width = 10, Height = 10, Left = -20000, Top = -20000,
            };
            flash.Show();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(flash).Handle;
            int size = d != null ? Math.Max(240, d.Height / 4) : 360;
            int cx = d != null ? d.X + d.Width / 2 : 960, cy = d != null ? d.Y + d.Height / 2 : 540;
            SetWindowPos(hwnd, new IntPtr(-1), cx - size / 2, cy - size / 2, size, size, 0x0010 | 0x0040);

            var beeps = new BeepSource();
            using var player = new NAudio.Wave.WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 20);
            player.Init(new NAudio.Wave.SampleProviders.SampleToWaveProvider(beeps));
            player.Play();
            await Task.Delay(500);
            for (int i = 0; i < 8; i++)
            {
                flash.Background = Brushes.White;
                beeps.Beep(0.06);
                await Task.Delay(100);
                flash.Background = Brushes.Black;
                await Task.Delay(600);
            }
            player.Stop();
            flash.Close();

            SyncCheckText.Text = "Measuring…";
            await Task.Delay(2500); // let the last beeps and frames reach the buffer
            clip = await _engine.SaveReplayAsync(announce: false);
            if (clip == null) { SyncCheckText.Text = "Couldn't save the test recording. Try again."; return SyncCheckText.Text; }
            var r = await SyncCheck.AnalyzeAsync(clip, lastSeconds: 11);
            SelfLog("sync check: " + r.Detail);
            if (r.OffsetSeconds is not { } off)
            {
                SyncCheckText.Text = r.Detail;
                return "sync check: " + r.Detail;
            }
            int ms = (int)Math.Round(off * 1000);
            if (Math.Abs(off) <= 0.02)
            {
                SyncCheckText.Text = $"In sync — sound and picture are within {Math.Max(1, Math.Abs(ms))} ms on this PC.";
            }
            else
            {
                _settings.AudioSyncCorrection = Math.Round(Math.Clamp(_settings.AudioSyncCorrection + off, -0.5, 1.0), 3);
                _settings.AudioSyncCorrectionFor = 2;
                _settings.Save();
                _engine.AudioSyncCorrection = _settings.AudioSyncCorrection;
                _captureDirty = true;
                await ApplyCaptureChangesAsync();
                SyncCheckText.Text = $"Sound was {Math.Abs(ms)} ms {(ms > 0 ? "late" : "early")} on this PC — fixed for new clips. " +
                                     "Run the check again in a moment to confirm.";
            }
            return $"sync check: {ms} ms ({r.Detail})";
        }
        catch (Exception ex)
        {
            SyncCheckText.Text = "The check didn't work: " + ex.Message;
            return SyncCheckText.Text;
        }
        finally
        {
            if (clip != null) try { File.Delete(clip); } catch { }
            _syncChecking = false;
            SyncCheckButton.IsEnabled = true;
            ReloadClips();
        }
    }

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    // ===================== diagnostics =====================

    async void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = await BuildDiagnosticsAsync();
            Clipboard.SetText(text);
            DiagButtonText.Text = "Copied";
            await Task.Delay(2000);
            DiagButtonText.Text = "Copy diagnostics";
        }
        catch (Exception ex) { Notify("Couldn't copy diagnostics", ex.Message, error: true); }
    }

    async Task<string> BuildDiagnosticsAsync()
    {
        var sb = new System.Text.StringBuilder();
        void Line(string s) => sb.AppendLine(s);
        static string Reg(string key, string name)
        {
            try { return Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key)?.GetValue(name)?.ToString() ?? "?"; }
            catch { return "?"; }
        }

        Line($"Savor {Updater.Current}  ·  {DateTime.Now:yyyy-MM-dd HH:mm}");
        const string nt = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        // Windows 11 still calls itself "Windows 10" in the registry; build 22000+ is Windows 11
        var product = Reg(nt, "ProductName");
        if (int.TryParse(Reg(nt, "CurrentBuild"), out var build) && build >= 22000) product = product.Replace("Windows 10", "Windows 11");
        Line($"Windows: {product} {Reg(nt, "DisplayVersion")} (build {Reg(nt, "CurrentBuild")})");
        Line($"CPU: {Reg(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString").Trim()} · {Environment.ProcessorCount} threads");
        Line($"RAM: {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (double)(1L << 30):0.0} GB");
        foreach (var g in GpuInfo.Adapters()) Line($"GPU: {g.Name} · driver {g.FriendlyVersion} ({g.DriverVersion})");
        foreach (var d in _displays) Line($"Display: {d.Label.Replace("  ", " ")}");

        string ffver = "?";
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Ffmpeg.Path ?? "ffmpeg", "-version")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            if (p != null) { ffver = (await p.StandardOutput.ReadLineAsync())?.Trim() ?? ffver; p.WaitForExit(3000); }
        }
        catch { }
        Line($"FFmpeg: {ffver}");

        Line("");
        Line($"Encoders found: {(_encoders.Count == 0 ? "none" : string.Join(", ", _encoders.Select(x => $"{x.Name} [{x.Pipeline}]")))}");
        Line($"Encoder in use: {_engine.Encoder?.Name ?? "none"} [{_engine.Encoder?.Pipeline}] (setting: {_settings.EncoderId})");
        if (_settings.DirectCaptureOff.Count > 0)
            Line($"Compatibility capture (direct GPU capture used too much memory): {string.Join(", ", _settings.DirectCaptureOff)}");
        foreach (var f in _encoderFailures)
            Line($"GPU failure [{f.Key}]: {Shorten(f.Value.Replace("\r", "").Replace('\n', ' '), 400)}");
        var size = Ffmpeg.OutputSize(_engine.Display, _settings.OutputHeight);
        Line($"Capture: {_engine.Display?.Label.Replace("  ", " ") ?? "?"} · {_settings.Fps} fps · {_settings.Quality} · " +
             (size is { } sz ? $"output {sz.W}×{sz.H} ({(_engine.GpuScale ? "GPU" : "CPU")} resize)" : "native size") +
             $" · cursor {(_settings.CaptureCursor ? "on" : "off")} · {_settings.Container} · " +
             (_engine.UseGraphicsCapture ? "Windows Graphics Capture" : "Desktop Duplication"));
        Line($"Audio: desktop {(_settings.DesktopAudio ? "on" : "off")} · mic {(string.IsNullOrEmpty(_settings.MicDeviceId) ? "off" : "on")} · " +
             $"separate tracks {(_settings.SeparateAudioTracks ? "on" : "off")} · app tracks {_settings.AppTracks.Count}" +
             (_engine.TrackNames.Count > 0 ? $" · tracks now: {string.Join(", ", _engine.TrackNames)}" : ""));
        Line($"Dropped frames: {_engine.RecentFreezes} short freeze(s) in the last 30 s (warning at {CaptureEngine.FreezeWarnThreshold}, warnings {(_settings.WarnDroppedFrames ? "on" : "off")})");
        Line($"Capture GPU use (last 30 s): {_engine.GpuUse} ({(_settings.GpuGuard ? $"guard restarts at {CaptureEngine.GpuRunawayPercent:0}%" : "guard off")})");
        Line($"Capture GPU priority: {_engine.GpuPriority}{(_engine.GpuPriority == "high" ? " (run Savor as administrator for realtime)" : "")}{(_engine.GpuYielding ? ", eased to normal while a clip plays" : "")}");
        {
            // how Windows draws Savor's own window: tier 2 = full GPU, 1 = partial, 0 = software (slow for big video)
            int tier = RenderCapability.Tier >> 16;
            var src = PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource;
            bool soft = src?.CompositionTarget?.RenderMode == System.Windows.Interop.RenderMode.SoftwareOnly;
            Line($"Window drawing: {(soft ? "software (forced)" : tier switch { 2 => "GPU", 1 => "partly GPU", _ => "software" })} (tier {tier})");
        }
        Line($"Replay buffer: {(_engine.BufferActive ? "on" : "off")} ({_settings.ReplaySeconds} s) · recording {(_engine.Recording ? "yes" : "no")} · " +
             $"capture running {(_engine.IsRunning ? "yes" : "no")}");
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_settings.OutputFolder));
            if (root != null) Line($"Captures drive: {Storage.Gb(Storage.FreeBytes(root))} free · storage limit {(_settings.StorageLimitGb > 0 ? _settings.StorageLimitGb + " GB" : "none")}");
        }
        catch { }
        Line($"Savor memory: {Process.GetCurrentProcess().PrivateMemorySize64 / (double)(1L << 20):0} MB · capture engine: {_engine.EngineMemory / (double)(1L << 20):0} MB");

        var log = _engine.RecentLog().Trim();
        if (log.Length > 0)
        {
            Line("");
            Line("Recent capture log:");
            foreach (var l in log.Split('\n').TakeLast(40)) Line("  " + l.TrimEnd());
        }
        try
        {
            var errFile = Path.Combine(AppSettings.LocalDataDir, "errors.log");
            if (File.Exists(errFile))
            {
                var t = File.ReadAllText(errFile);
                if (t.Length > 3000) t = "…" + t[^3000..];
                Line("");
                Line("Recent errors:");
                Line(t.Trim());
            }
        }
        catch { }

        // don't share the Windows user name
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var text = sb.ToString();
        if (profile.Length > 3) text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ===================== navigation & chrome =====================

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsPage.Visibility == Visibility.Visible) { _ = BackAsync(); return; }
        if (EditorPage.Visibility == Visibility.Visible && _editor is { IsBusy: true })
        {
            Notify("Export in progress", "Wait for it to finish, or press Cancel in the editor.");
            return;
        }
        LoadSettingsIntoUi();
        ApplyNote.Visibility = _engine.Recording && _captureDirty ? Visibility.Visible : Visibility.Collapsed;
        if (EditorPage.Visibility == Visibility.Visible)
        {
            if (_editor != null) { _editor.Close(); EditorPage.Children.Clear(); _editor = null; _engine.YieldGpu(false); }
            EditorPage.Visibility = Visibility.Collapsed;
            CapturesPage.Visibility = Visibility.Visible;
            _mainPage = CapturesPage;
        }
        var current = StudioPage.Visibility == Visibility.Visible ? (FrameworkElement)StudioPage : CapturesPage;
        SwitchPage(SettingsPage, current);
        // the first screenful of sections rises in one after another, all within about a third of a second
        int i = 0;
        foreach (UIElement child in SettingsStack.Children)
        {
            if (child.Visibility != Visibility.Visible) continue;
            if (i >= 12) break;
            Anim.RiseIn(child, 10, 240, i * 22);
            i++;
        }
    }

    void Back_Click(object sender, RoutedEventArgs e) => _ = BackAsync();

    async Task BackAsync()
    {
        if (_capturingHotkey != null) EndHotkeyCapture();
        SwitchPage(_mainPage ?? StudioPage, SettingsPage);
        ReloadClips();
        LoadStudioUi();
        await ApplyCaptureChangesAsync();
        RefreshState();
    }

    static void SwitchPage(FrameworkElement show, FrameworkElement hide)
    {
        hide.Visibility = Visibility.Collapsed;
        show.Opacity = 0;
        show.Visibility = Visibility.Visible;
        var tt = new TranslateTransform(0, 8);
        show.RenderTransform = tt;
        var dur = TimeSpan.FromMilliseconds(180);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        show.BeginAnimation(OpacityProperty, new DoubleAnimation(1, dur) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, dur) { EasingFunction = ease });
    }

    void BufferToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _ = ToggleBufferAsync(BufferToggle.IsChecked == true);
    }

    void SaveClip_Click(object sender, RoutedEventArgs e) => _ = SaveClipAsync();
    void Record_Click(object sender, RoutedEventArgs e) => _ = ToggleRecordAsync();
    void OpenFolder_Click(object sender, RoutedEventArgs e) => OpenOutputFolder();
    void DismissBanner_Click(object sender, RoutedEventArgs e) => HideError();
    void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.CloseToTray) Hide();
        else _ = ExitAsync();
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        ReloadClips();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && WhatsNewPanel.Visibility == Visibility.Visible) { CloseWhatsNew(); e.Handled = true; return; }
        if (CapturesPage.Visibility == Visibility.Visible && e.OriginalSource is not TextBox)
        {
            if (e.Key == Key.Escape && _selected.Count > 0) { ClearSelection(); e.Handled = true; return; }
            if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
            {
                // everything matching the filter / search, not just the cards loaded so far
                foreach (var c in _matching) _selected.Add(c.FilePath);
                foreach (var c in _clips) c.IsSelected = true;
                UpdateSelectionBar();
                e.Handled = true;
                return;
            }
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            // Alt+F4 / taskbar close behave like the X button.
            e.Cancel = true;
            if (_settings.CloseToTray) Hide();
            else _ = ExitAsync();
            return;
        }
        base.OnClosing(e);
    }

    async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _uiTimer.Stop();
        SetRenderHook(false);
        _settings.Save();
        _preview.Stop();
        try { _monitor?.Dispose(); } catch { }
        _monitor = null;
        if (_engine.Recording)
        {
            Notify("Finishing recording…", "Savor will close once it's saved.");
        }
        try { await _engine.ShutdownAsync(); } catch { }
        IsleLink.Stop();
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _engine.Dispose();
        Close();
        Application.Current.Shutdown();
    }

    // ===================== what's new =====================

    sealed record ReleaseNote(Version Version, string Label, string Date, List<string> Items);

    static List<ReleaseNote> LoadReleaseNotes()
    {
        var notes = new List<ReleaseNote>();
        try
        {
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/CHANGELOG.md"));
            if (res == null) return notes;
            using var reader = new StreamReader(res.Stream);
            ReleaseNote? cur = null;
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.StartsWith("## "))
                {
                    var head = line[3..].Split('·', 2);
                    var label = head[0].Trim();
                    if (!Version.TryParse(label, out var v)) { cur = null; continue; }
                    cur = new ReleaseNote(v, label, head.Length > 1 ? head[1].Trim() : "", new List<string>());
                    notes.Add(cur);
                }
                else if (line.StartsWith("- ") && cur != null) cur.Items.Add(line[2..].Trim());
            }
        }
        catch { }
        return notes;
    }

    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    void RefreshWhatsNewDot()
    {
        Version.TryParse(_settings.LastSeenVersion, out var seen);
        WhatsNewDot.Visibility = seen == null || Normalize(seen) < Updater.Current ? Visibility.Visible : Visibility.Collapsed;
    }

    void WhatsNew_Click(object sender, RoutedEventArgs e)
    {
        if (WhatsNewPanel.Visibility == Visibility.Visible) { CloseWhatsNew(); return; }
        Version.TryParse(_settings.LastSeenVersion, out var seen);
        var current = Updater.Current;
        WhatsNewList.Children.Clear();
        foreach (var n in LoadReleaseNotes())
        {
            var ver = Normalize(n.Version);
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 6) };
            head.Children.Add(new TextBlock { Text = n.Label, FontWeight = FontWeights.SemiBold, FontSize = 13.5 });
            if (n.Date.Length > 0)
                head.Children.Add(new TextBlock { Text = "  " + n.Date, Foreground = (Brush)FindResource("FaintBrush"), FontSize = 11.5,
                                                  VerticalAlignment = VerticalAlignment.Center });
            string? chip = ver == current ? "INSTALLED" : ver > current ? "AVAILABLE" : (seen != null && ver > Normalize(seen)) ? "NEW" : null;
            if (chip != null)
            {
                head.Children.Add(new Border
                {
                    Style = (Style)FindResource("Chip"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(6, 1, 6, 1),
                    Background = (Brush)FindResource(chip == "INSTALLED" ? "LiveSoftBrush" : "AccentSoftBrush"),
                    Child = new TextBlock { Text = chip, FontSize = 9.5, FontWeight = FontWeights.Bold,
                                            Foreground = (Brush)FindResource(chip == "INSTALLED" ? "LiveBrush" : "AccentBrush") }
                });
            }
            WhatsNewList.Children.Add(head);
            foreach (var item in n.Items)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
                var dot = new System.Windows.Shapes.Ellipse { Width = 4, Height = 4, Fill = (Brush)FindResource("MutedBrush"), Margin = new Thickness(2, 7, 10, 0),
                                        VerticalAlignment = VerticalAlignment.Top };
                DockPanel.SetDock(dot, Dock.Left);
                row.Children.Add(dot);
                row.Children.Add(new TextBlock { Text = item, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 18,
                                                 Foreground = (Brush)FindResource("TextBrush") });
                WhatsNewList.Children.Add(row);
            }
        }
        if (WhatsNewList.Children.Count == 0)
            WhatsNewList.Children.Add(new TextBlock { Text = "No release notes in this build.", Foreground = (Brush)FindResource("MutedBrush") });
        WhatsNewSub.Text = $"You're on Savor {current}";
        WhatsNewScroll.ScrollToTop();
        WhatsNewScrim.Visibility = Visibility.Visible;
        WhatsNewPanel.Visibility = Visibility.Visible;
        Anim.SlideIn(WhatsNewPanel, 28, 240);

        _settings.LastSeenVersion = current.ToString();
        _settings.Save();
        RefreshWhatsNewDot();
    }

    void CloseWhatsNew()
    {
        WhatsNewList.Children.Clear(); // rebuilt from the embedded notes next time; nothing kept in memory
        WhatsNewPanel.Visibility = Visibility.Collapsed;
        WhatsNewScrim.Visibility = Visibility.Collapsed;
    }

    void WhatsNewClose_Click(object sender, RoutedEventArgs e) => CloseWhatsNew();
    void WhatsNewScrim_Click(object sender, MouseButtonEventArgs e) => CloseWhatsNew();

    // ===================== updates =====================

    async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (_updating) return;
        if (userInitiated)
        {
            CheckUpdatesButton.IsEnabled = false;
            UpdateStatusText.Text = "Checking…";
        }
        var info = await Updater.CheckAsync();
        _update = info;
        if (info != null)
        {
            UpdateText.Text = $"Update to {info.Version}";
            if (UpdateButton.Visibility != Visibility.Visible) Anim.PopIn(UpdateButton, 0.6, 360);
            UpdateButton.Visibility = Visibility.Visible;
            UpdateStatusText.Text = $"Version {info.Version} is available. Use the Update button at the top.";
            if (!userInitiated && !IsVisible)
                Notify("Savor update available", $"Version {info.Version} — open Savor and click Update.");
        }
        else if (userInitiated)
        {
            UpdateStatusText.Text = $"You're up to date (checked {DateTime.Now:h:mm tt}).";
        }
        CheckUpdatesButton.IsEnabled = true;
    }

    void CheckUpdates_Click(object sender, RoutedEventArgs e) => _ = CheckForUpdatesAsync(userInitiated: true);

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_update == null || _updating) return;
        if (_engine.Recording)
        {
            Notify("Recording in progress", "Stop the recording first, then update.", error: true);
            return;
        }
        _updating = true;
        UpdateButton.IsEnabled = false;
        var progress = new Progress<double>(p => UpdateText.Text = $"Downloading {p * 100:0}%");
        try
        {
            await Updater.InstallAsync(_update, progress);
            UpdateText.Text = "Restarting…";
            await ExitAsync(); // the new Savor waits for this one to close
        }
        catch (Exception ex)
        {
            _updating = false;
            UpdateButton.IsEnabled = true;
            UpdateText.Text = $"Update to {_update.Version}";
            ShowError("Update failed: " + ex.Message);
        }
    }

    // ===================== memory =====================

    DispatcherTimer? _trimTimer;

    /// <summary>
    /// When Savor goes to the tray or is minimized (i.e. while you're gaming), drop UI caches and hand
    /// unused memory back to Windows. Repeats every few minutes while hidden.
    /// </summary>
    void ScheduleTrim()
    {
        _trimTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => TrimNow(), Dispatcher);
        _trimTimer.Interval = TimeSpan.FromSeconds(2);
        _trimTimer.Start();
    }

    void TrimNow()
    {
        bool hidden = !IsVisible || WindowState == WindowState.Minimized;
        if (!hidden) { _trimTimer?.Stop(); return; }
        _trimTimer!.Interval = TimeSpan.FromMinutes(3);

        _previewBitmap = null;
        PreviewBrush.ImageSource = null;
        foreach (var c in _clips) c.Thumbnail = null; // reloaded when the Captures tab is opened
        _clipsNeedThumbs = true;

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        try { SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1)); } catch { }
    }

    bool _clipsNeedThumbs;

    [DllImport("kernel32.dll")]
    static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
