using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace MeetingRecorder;

/// <summary>
/// The whole UI: a tray icon whose colour shows the state (grey idle, red recording, amber saving)
/// and a context menu to start, stop and browse recordings.
/// </summary>
/// <remarks>
/// Several recordings can run at once, each of a different window or display; the recording icon shows how many.
/// Anything the user must act on (a failed recording, a source that stopped, low disk space) switches the icon
/// to a warning that stays until the user opens the details, so it isn't missed when notifications are muted.
/// Calls in meeting apps are auto-recorded by an <see cref="AutoRecorder"/> per app in <see cref="MeetingApps.All"/>.
/// </remarks>
sealed class TrayApp : ApplicationContext, IAutoRecordHost
{
    private const int MaxRecentRecordings = 10;
    private const int MaxMenuTextLength = 70;
    private const long LowDiskSpaceBytes = 2L << 30;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromMinutes(2);
    // Finishing says how far it has got every few seconds, so it is judged by that and not by how long it may take:
    // a 1-hour recording whose finishing was given up on after 32 minutes was stuck, not slow, and finished in 2.
    private static readonly TimeSpan FinishStallLimit = TimeSpan.FromMinutes(5);
    // A folder touched more recently than this may still be written by a recorder of an app that was killed.
    private static readonly TimeSpan UnfinishedQuietTime = TimeSpan.FromMinutes(2);

    private readonly AppSettings _settings;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _startItem;
    private readonly ToolStripMenuItem _stopItem;
    private readonly ToolStripMenuItem _recordingsItem;
    private readonly ToolStripMenuItem _changeRootItem;
    private readonly ToolStripMenuItem _systemAudioItem;
    private readonly ToolStripMenuItem _microphoneItem;
    private readonly ToolStripMenuItem _autoRecordItem;
    private readonly ToolStripMenuItem _problemItem;
    private readonly ToolStripSeparator _problemSeparator = new() { Visible = false };
    private readonly System.Windows.Forms.Timer _watchdog = new() { Interval = 5000 };
    private readonly System.Windows.Forms.Timer _animation = new() { Interval = 125 };
    private readonly System.Windows.Forms.Timer _autoRecordTimer = new() { Interval = AutoRecorder.CheckMilliseconds };
    private readonly List<AutoRecorder> _autoRecorders;
    private int _animationFrame;
    private readonly List<string> _problems = [];
    /// <summary>How many times a recording by hand has been carried on after a failure, per recording folder.</summary>
    private readonly Dictionary<string, int> _recoveriesByHand = [];
    /// <summary>Tries per folder: a target that fails at once would otherwise be started over without end.</summary>
    private const int MaxRecoveriesByHand = 10;
    private readonly EventWaitHandle _exitRequest = new(false, EventResetMode.AutoReset, @"Local\MeetingRecorder-Exit");
    private readonly EventWaitHandle _exitRefused = new(false, EventResetMode.AutoReset, @"Local\MeetingRecorder-ExitRefused");
    private readonly SynchronizationContext _ui;
    private readonly List<ActiveRecording> _recordings = [];
    private readonly AudioDeviceWatcher? _deviceWatcher;
    // What to say when a recording started by hand is saved, e.g. that its window was closed; kept while it is finished.
    private readonly Dictionary<ActiveRecording, string?> _finishNotes = [];
    // What each finisher last reported it was doing, for the tray's text and the log.
    private readonly Dictionary<ActiveRecording, string> _finishProgress = [];
    /// <summary>How many times finishing a folder was started again after it failed or got stuck, per folder.</summary>
    private readonly Dictionary<string, int> _finishAttempts = [];
    private const int MaxFinishRetries = 2;
    private bool _lowDiskReported;
    private string? _lastFolder;
    private bool _exitAfterStop;

    public TrayApp()
    {
        List<string> dataProblems = AppInitializer.PrepareDataFolder();
        _settings = AppSettings.Load(out string? settingsLoadError);
        // Before anything reads the settings, so they are migrated.
        dataProblems.AddRange(AppInitializer.Run(_settings, settingsLoadError));
        _autoRecorders = MeetingApps.All.Select(app => new AutoRecorder(app, this)).ToList();
        _menu = new ContextMenuStrip();
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _problemItem = new ToolStripMenuItem("", TrayIcons.Warning.ToBitmap(), (_, _) => ShowProblems())
        {
            Visible = false,
            Font = new Font(_menu.Font, FontStyle.Bold),
        };

        _startItem = new ToolStripMenuItem("Start recording");
        _startItem.DropDownItems.Add(new ToolStripMenuItem("(loading)"));
        _startItem.DropDownOpening += (_, _) => BuildStartMenu();

        // With several recordings this item opens a submenu instead, so a click on it must not stop them all.
        _stopItem = new ToolStripMenuItem("Stop recording", null, (sender, _) =>
        {
            if (sender is ToolStripMenuItem { HasDropDownItems: false })
                StopAll();
        });

        _recordingsItem = new ToolStripMenuItem("Recordings");
        _recordingsItem.DropDownItems.Add(new ToolStripMenuItem("(loading)"));
        _recordingsItem.DropDownOpening += (_, _) => BuildRecordingsMenu();

        _changeRootItem = new ToolStripMenuItem("Change recordings folder...", null, (_, _) => ChangeRecordingsRoot());

        _systemAudioItem = new ToolStripMenuItem("System audio");
        _systemAudioItem.DropDownItems.Add(new ToolStripMenuItem("(loading)"));
        _systemAudioItem.DropDownOpening += (_, _) => BuildDeviceMenu(_systemAudioItem, DataFlow.Render,
            () => _settings.SystemAudioDeviceId, id => _settings.SystemAudioDeviceId = id);

        _microphoneItem = new ToolStripMenuItem("Microphone");
        _microphoneItem.DropDownItems.Add(new ToolStripMenuItem("(loading)"));
        _microphoneItem.DropDownOpening += (_, _) => BuildDeviceMenu(_microphoneItem, DataFlow.Capture,
            () => _settings.MicrophoneDeviceId, id => _settings.MicrophoneDeviceId = id);

        _autoRecordItem = new ToolStripMenuItem("Auto-record meetings")
        {
            ToolTipText = "Records a call's windows and audio in the ticked apps when the call starts, and stops when it ends.",
        };
        foreach (var recorder in _autoRecorders)
        {
            _autoRecordItem.DropDownItems.Add(new ToolStripMenuItem(recorder.App.DisplayName, null,
                (sender, _) => ToggleAutoRecord(recorder, (ToolStripMenuItem)sender!))
            {
                Checked = _settings.IsAutoRecordOn(recorder.App),
            });
        }

        _menu.Items.AddRange(
        [
            _problemItem,
            _problemSeparator,
            _startItem,
            _stopItem,
            new ToolStripSeparator(),
            _recordingsItem,
            new ToolStripMenuItem("Open recordings folder", null, (_, _) => OpenFolder(EnsureRoot())),
            _changeRootItem,
            new ToolStripSeparator(),
            _autoRecordItem,
            _systemAudioItem,
            _microphoneItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Open warnings log", null, (_, _) => OpenWarningLog()),
            new ToolStripMenuItem("Exit", null, (_, _) => Exit()),
        ]);

        _tray = new NotifyIcon { ContextMenuStrip = _menu, Visible = true };
        _tray.MouseDoubleClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left)
                return;
            if (_recordings.Any(r => r.IsCapturing))
                StopAll();
            else if (_problems.Count > 0)
                ShowProblems();
            else if (_recordings.Count == 0)
                OpenFolder(_lastFolder ?? EnsureRoot());
        };
        _tray.BalloonTipClicked += (_, _) =>
        {
            if (_problems.Count > 0)
                ShowProblems();
            else if (_lastFolder != null)
                OpenFolder(_lastFolder);
        };

        _watchdog.Tick += (_, _) => CheckHealth();
        _autoRecordTimer.Tick += (_, _) =>
        {
            foreach (var recorder in _autoRecorders.Where(r => _settings.IsAutoRecordOn(r.App)))
                recorder.Check();
        };
        _autoRecordTimer.Enabled = _autoRecorders.Any(r => _settings.IsAutoRecordOn(r.App));
        _animation.Tick += (_, _) =>
        {
            // A common multiple of every animation's frame count, so each one loops cleanly.
            _animationFrame = (_animationFrame + 1) % (TrayIcons.Processing.Length * TrayIcons.RecordingFrames);
            RefreshIcon();
        };
        Application.ThreadException += (_, e) => AddProblem($"Unexpected error: {e.Exception.Message}");

        try
        {
            AudioLog($"Meeting Recorder started. Audio devices:{Environment.NewLine}{AudioDevices.Indent(AudioDevices.Describe())}");
            _deviceWatcher = new AudioDeviceWatcher();
            _deviceWatcher.Changed += AudioLog;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            AudioLog($"Audio devices can't be watched: {ex.Message}");
        }

        RefreshState();
        foreach (string problem in dataProblems)
            AddProblem(problem);
        FinishUnfinishedFolders();

        new Thread(() =>
        {
            while (_exitRequest.WaitOne())
                _ui.Post(_ => OnExitRequested(), null);
        }) { IsBackground = true, Name = "Exit request listener" }.Start();
    }

    /// <summary>Updates the menu, timers and icon after a recording starts, changes phase or finishes.</summary>
    private void RefreshState()
    {
        bool idle = _recordings.Count == 0;
        _startItem.Enabled = !_exitAfterStop;
        _systemAudioItem.Enabled = _microphoneItem.Enabled = _changeRootItem.Enabled = idle;
        _watchdog.Enabled = !idle;
        bool animate = _recordings.Any(r => r.Phase is RecordingPhase.Recording or RecordingPhase.Saving);
        if (animate != _animation.Enabled)
        {
            _animationFrame = 0;
            _animation.Enabled = animate;
        }
        BuildStopMenu();
        RefreshIcon();
    }

    private void RefreshIcon()
    {
        bool hasProblem = _problems.Count > 0;
        // A call's audio counts only while none of its windows is being recorded, e.g. between the pre-join screen
        // and the meeting window. A screen share is part of its call's video.
        int recording = Math.Max(_recordings.Count(r => r.Phase == RecordingPhase.Recording && !r.IsAudio && !r.IsShare),
            _recordings.Any(r => r.Phase == RecordingPhase.Recording) ? 1 : 0);
        _tray.Icon = recording > 0 ? Frame(TrayIcons.Recording(recording, hasProblem))
            : _recordings.Any(r => r.Phase == RecordingPhase.Starting) ? TrayIcons.Starting
            : _recordings.Count > 0 ? Frame(TrayIcons.Processing)
            : hasProblem ? TrayIcons.Warning
            : TrayIcons.Idle;

        string text = _recordings.Count == 0 ? "Idle" : string.Join("\n", _recordings.Select(r => r.Phase switch
        {
            RecordingPhase.Starting => $"Starting: {r.Process.TargetName}",
            RecordingPhase.Recording => $"Recording since {r.Process.StartedAt:HH:mm}: {r.Process.TargetName}",
            _ => _finishProgress.TryGetValue(r, out string? doing)
                ? $"Saving ({Stage(doing)}): {r.Process.TargetName}"
                : $"Saving (not finished yet): {r.Process.TargetName}",
        }));
        if (hasProblem)
            text = "NEEDS ATTENTION (open the menu)\n" + text;
        // NotifyIcon.Text throws above 127 characters.
        _tray.Text = Truncate("Meeting Recorder\n" + text, 127);

        _problemItem.Visible = _problemSeparator.Visible = hasProblem;
        _problemItem.Text = _problems.Count switch
        {
            0 => "",
            1 => "Needs attention: " + Truncate(_problems[0], MaxMenuTextLength),
            _ => $"Needs attention: {_problems.Count} problems",
        };
    }

    private Icon Frame(Icon[] frames) => frames[_animationFrame % frames.Length];

    /// <summary>One recording: "Stop recording" stops it. Several: a submenu to stop each one, or all.</summary>
    private void BuildStopMenu()
    {
        _stopItem.Enabled = _recordings.Any(r => r.IsCapturing);
        var capturing = _recordings.Where(r => r.IsCapturing && !r.IsAudio).ToList();
        _stopItem.DropDownItems.Clear();
        if (capturing.Count < 2)
            return;
        foreach (var recording in capturing)
        {
            _stopItem.DropDownItems.Add(new ToolStripMenuItem(Truncate(recording.Process.TargetName, MaxMenuTextLength), null,
                (_, _) => StopByHand(recording)) { ToolTipText = recording.Process.TargetName });
        }
        _stopItem.DropDownItems.Add(new ToolStripSeparator());
        _stopItem.DropDownItems.Add(new ToolStripMenuItem("Stop all", null, (_, _) => StopAll()));
    }

    /// <summary>
    /// Records something the user must act on: logged, and the tray icon shows a warning until they look at it.
    /// Warnings are not kept across restarts; the log has them.
    /// </summary>
    private void AddProblem(string text)
    {
        WarningLog.Append(text);
        _problems.Add($"{DateTime.Now:HH:mm}  {text}");
        RefreshIcon();
        _tray.ShowBalloonTip(10000, "Meeting Recorder needs attention", text, ToolTipIcon.Warning);
    }

    private void ShowProblems()
    {
        if (_problems.Count == 0)
            return;
        string details = string.Join("\n\n", _problems);
        MessageBox.Show(details + $"\n\nThe warning icon clears when you close this message. All warnings are kept in {WarningLog.LogPath}.",
            "Meeting Recorder: needs attention", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        _problems.Clear();
        RefreshIcon();
    }

    private void CheckHealth()
    {
        foreach (var recording in _recordings.ToList())
        {
            TimeSpan inPhase = DateTime.UtcNow - recording.PhaseSince;
            TimeSpan quiet = DateTime.UtcNow - recording.LastProgress;
            if (recording.Phase == RecordingPhase.Starting && inPhase > StartTimeout)
                recording.Process.Kill($"Recording did not start within {StartTimeout.TotalSeconds:0} seconds.");
            else if (recording.Phase == RecordingPhase.Saving && recording.IsFinishing && quiet > FinishStallLimit)
                recording.Process.Kill($"Finishing got stuck: nothing happened for {quiet.TotalMinutes:0} minutes"
                    + (_finishProgress.TryGetValue(recording, out string? doing) ? $" while {Stage(doing)}." : "."));
            else if (recording.Phase == RecordingPhase.Saving && !recording.IsFinishing && inPhase > SaveLimit(recording))
                recording.Process.Kill($"Saving did not finish within {SaveLimit(recording).TotalMinutes:0} minutes; the files may be incomplete.");
        }
        if (_recordings.Any(r => r.Phase == RecordingPhase.Recording))
            CheckDiskSpace();
    }

    /// <summary>A worker's saving takes longer the longer it recorded; finishing is judged by its progress instead.</summary>
    private static TimeSpan SaveLimit(ActiveRecording recording) =>
        SaveTimeout + TimeSpan.FromSeconds(Math.Max(0, (recording.PhaseSince.ToLocalTime() - recording.Process.StartedAt).TotalMinutes) * 5);

    private void CheckDiskSpace()
    {
        if (_lowDiskReported)
            return;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(EnsureRoot())!);
            if (drive.AvailableFreeSpace < LowDiskSpaceBytes)
            {
                _lowDiskReported = true;
                AddProblem($"Low disk space: {drive.AvailableFreeSpace / (double)(1L << 30):0.0} GB left on {drive.Name}. "
                    + "Free up space or the recording may fail.");
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
        }
    }

    private void ToggleAutoRecord(AutoRecorder recorder, ToolStripMenuItem item)
    {
        bool on = !_settings.IsAutoRecordOn(recorder.App);
        _settings.AutoRecord[recorder.App.Id] = on;
        item.Checked = on;
        recorder.Reset();
        _autoRecordTimer.Enabled = _autoRecorders.Any(r => _settings.IsAutoRecordOn(r.App));
        try
        {
            _settings.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddProblem($"Could not save the auto-record setting: {ex.Message}");
        }
    }

    private void BuildStartMenu()
    {
        var items = _startItem.DropDownItems;
        items.Clear();

        var screens = Screen.AllScreens;
        if (screens.Length == 1)
        {
            items.Add(StartItem("Full screen", RecordingTarget.ForDisplay(screens[0].DeviceName)));
        }
        else
        {
            for (int i = 0; i < screens.Length; i++)
            {
                var screen = screens[i];
                string label = $"Full screen: display {i + 1} ({screen.Bounds.Width}x{screen.Bounds.Height}){(screen.Primary ? ", main" : "")}";
                items.Add(StartItem(label, RecordingTarget.ForDisplay(screen.DeviceName)));
            }
        }

        items.Add(new ToolStripSeparator());
        var windows = WindowList.GetRecordableWindows();
        if (windows.Count == 0)
            items.Add(new ToolStripMenuItem("(no windows found)") { Enabled = false });
        foreach (var window in windows)
        {
            var item = StartItem(Truncate(window.Title, MaxMenuTextLength), RecordingTarget.ForWindow(window));
            item.ToolTipText = window.Title;
            items.Add(item);
        }
    }

    /// <summary>A "Start recording" entry; ticked and disabled while that target is already being recorded.</summary>
    private ToolStripMenuItem StartItem(string label, RecordingTarget target)
    {
        bool busy = IsBeingRecorded(target);
        return new ToolStripMenuItem(label, null, (_, _) => StartRecording(target)) { Checked = busy, Enabled = !busy };
    }

    private bool IsBeingRecorded(RecordingTarget target) => _recordings.Any(r => r.IsCapturing
        && (target.WindowHandle != IntPtr.Zero
            ? r.Target.WindowHandle == target.WindowHandle
            : target.DisplayDeviceName != null && r.Target.DisplayDeviceName == target.DisplayDeviceName));

    private void BuildRecordingsMenu()
    {
        var items = _recordingsItem.DropDownItems;
        items.Clear();

        var recent = Directory.Exists(_settings.RecordingsRoot)
            ? new DirectoryInfo(_settings.RecordingsRoot).GetDirectories()
                .OrderByDescending(d => d.CreationTimeUtc)
                .Take(MaxRecentRecordings)
                .ToList()
            : [];

        if (recent.Count == 0)
            items.Add(new ToolStripMenuItem("(no recordings yet)") { Enabled = false });

        foreach (var folder in recent)
        {
            var active = _recordings.FirstOrDefault(r => string.Equals(folder.FullName.TrimEnd('\\'),
                r.Process.FolderPath?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            if (active != null)
            {
                string status = active.Phase == RecordingPhase.Saving ? "saving" : "recording";
                items.Add(new ToolStripMenuItem($"{Truncate(folder.Name, MaxMenuTextLength)} ({status})") { Enabled = false });
                continue;
            }
            var folderItem = new ToolStripMenuItem(Truncate(folder.Name, MaxMenuTextLength));
            folderItem.DropDownItems.Add(new ToolStripMenuItem("Open folder", null, (_, _) => OpenFolder(folder.FullName)));
            folderItem.DropDownItems.Add(new ToolStripSeparator());
            foreach (var file in folder.GetFiles().OrderBy(f => f.Name))
                folderItem.DropDownItems.Add(new ToolStripMenuItem($"{file.Name} ({FormatSize(file.Length)})", null, (_, _) => OpenFile(file.FullName)));
            items.Add(folderItem);
        }
    }

    private void BuildDeviceMenu(ToolStripMenuItem parent, DataFlow flow, Func<string> getId, Action<string> setId)
    {
        var items = parent.DropDownItems;
        items.Clear();
        string current = getId();

        void Add(string label, string id) =>
            items.Add(new ToolStripMenuItem(label, null, (_, _) => SaveDevice(setId, id)) { Checked = current == id });

        Add("Off", AppSettings.DisabledDevice);
        if (flow == DataFlow.Render)
        {
            // Every app's sound is recorded whatever device it plays on, so there is no device to choose.
            Add("Every app, on any speaker or headset", AppSettings.DefaultDevice);
            return;
        }
        try
        {
            string now = AudioDevices.ChooseMicrophone(null, null)?.DeviceName ?? "none connected";
            Add($"Automatic: the one in use (now {now})", AppSettings.DefaultDevice);
            items.Add(new ToolStripSeparator());
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                using (device)
                    Add(device.FriendlyName, device.ID);
            }
        }
        catch (Exception ex)
        {
            items.Add(new ToolStripMenuItem($"(cannot list devices: {ex.Message})") { Enabled = false });
        }
    }

    private void SaveDevice(Action<string> setId, string id)
    {
        setId(id);
        try
        {
            _settings.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddProblem($"Could not save the audio device choice: {ex.Message}");
        }
    }

    private void ChangeRecordingsRoot()
    {
        if (_recordings.Count > 0)
            return;
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose where new recordings are saved",
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(_settings.RecordingsRoot) ? _settings.RecordingsRoot : "",
            ShowNewFolderButton = true,
        };
        if (dialog.ShowDialog() != DialogResult.OK || string.IsNullOrEmpty(dialog.SelectedPath))
            return;

        string previous = _settings.RecordingsRoot;
        try
        {
            string probe = Path.Combine(dialog.SelectedPath, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            _settings.RecordingsRoot = dialog.SelectedPath;
            _settings.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _settings.RecordingsRoot = previous;
            MessageBox.Show($"Recordings can't be saved to {dialog.SelectedPath}:\n{ex.Message}", "Meeting Recorder",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _lowDiskReported = false;
        ShowBalloon("Recordings folder changed", $"New recordings go to {_settings.RecordingsRoot}. Existing ones stay where they are.", ToolTipIcon.Info);
    }

    /// <summary>
    /// Starts recording <paramref name="target"/> next to any recordings already running, into a folder of its own or,
    /// for an auto-recorded <paramref name="call"/>, into the call's folder. Returns false when it isn't started: the
    /// target is already being recorded, its window is gone, the app is exiting, or it failed.
    /// </summary>
    private bool StartRecording(RecordingTarget target, MeetingCall? call = null, bool softwareEncoder = false,
        long? audioStart = null, RecordingOutput? into = null)
    {
        if (_exitAfterStop || IsBeingRecorded(target))
            return false;
        if (target.WindowHandle != IntPtr.Zero && !WindowList.IsAlive(target.WindowHandle))
        {
            if (call == null)
                ShowBalloon("Window is gone", "That window was closed. Pick another one.", ToolTipIcon.Info);
            return false;
        }

        ActiveRecording? recording = null;
        try
        {
            string videoFile = into?.VideoFileName
                ?? (call == null ? RecordingSession.VideoFileName : target.IsShare ? call.NextShareFile : call.NextVideoFile);
            var output = into ?? (call == null
                ? new RecordingOutput(SoftwareEncoder: softwareEncoder, AudioStart: audioStart)
                : new RecordingOutput(call.Folder, videoFile, AudioFiles: target.IsAudioOnly, SoftwareEncoder: softwareEncoder,
                    AudioStart: audioStart));
            var process = new RecordingProcess(_ui, target, output);
            var added = recording = new ActiveRecording(process, target, call, videoFile);
            if (call != null && target.IsAudioOnly)
                call.Audio = added;
            else if (target.IsShare)
                call?.Shares.Add(added);
            else
                call?.Videos.Add(added);
            process.Started += _ =>
            {
                if (added.Phase != RecordingPhase.Starting)
                    return;
                added.Enter(RecordingPhase.Recording);
                RefreshState();
            };
            process.Warning += (_, text) => AddProblem(text);
            process.Log += (_, text) => AudioLog($"[{target.Name}] {text}");
            process.Stopping += _ =>
            {
                if (!added.IsCapturing)
                    return;
                added.Enter(RecordingPhase.Saving);
                RefreshState();
            };
            process.Finished += (_, error) => OnRecordingFinished(added, error);
            if (_recordings.Count == 0)
                _lowDiskReported = false;
            _recordings.Add(added);
            RefreshState();
            process.Start();
            CheckDiskSpace();
            return true;
        }
        catch (Exception ex)
        {
            if (recording != null)
            {
                _recordings.Remove(recording);
                call?.Videos.Remove(recording);
                call?.Shares.Remove(recording);
                if (call?.Audio == recording)
                    call.Audio = null;
            }
            RefreshState();
            AddProblem($"Could not start recording: {ex.Message}");
            return false;
        }
    }

    private void StopRecording(ActiveRecording recording)
    {
        if (!recording.IsCapturing)
            return;
        recording.Enter(RecordingPhase.Saving);
        RefreshState();
        recording.Process.Stop();
    }

    /// <summary>Stops one recording from the menu; stopping the last window of a call ends the call.</summary>
    private void StopByHand(ActiveRecording recording)
    {
        StopRecording(recording);
        recording.Call?.Recorder.OnStoppedByHand(recording);
    }

    private void StopAll()
    {
        foreach (var recorder in _autoRecorders)
            recorder.EndCall("stopped from the tray");
        foreach (var recording in _recordings.Where(r => r.IsCapturing).ToList())
            StopRecording(recording);
    }

    private void OnRecordingFinished(ActiveRecording recording, string? error)
    {
        RecordingProcess session = recording.Process;
        _recordings.Remove(recording);
        RefreshState();
        if (recording.IsFinishing)
        {
            OnFinished(recording, error);
            ExitIfDone();
            return;
        }
        if (error != null)
            NoteVideoDied(recording, error);
        if (recording.Call is { } call)
        {
            call.Recorder.OnRecordingFinished(recording, error);
            ExitIfDone();
            return;
        }

        // A recording started by hand that failed is carried on in the same folder, so the rest of it is still recorded.
        if (error != null && RecoverByHand(recording, error))
            return;
        if (error != null)
            AddProblem($"Recording failed: {error}");
        // Whatever was saved, even of a failed recording, gets its sound and README.md.
        if (session.FolderPath != null && Directory.Exists(session.FolderPath))
            StartFinishing(session.FolderPath, auto: false, null, session.EndNote);
        else if (session.FolderPath != null)
            AddProblem($"Could not finish saving {session.FolderPath}: the folder wasn't found. The video may not play to "
                + "the end until it's finished; the app finishes it the next time it starts.");
        ExitIfDone();
    }

    /// <summary>
    /// Writes the end of a video whose worker died before it could: without it the finisher takes the video as lasting
    /// to the end of the recording and README.md says nothing about the picture stopping early.
    /// </summary>
    private void NoteVideoDied(ActiveRecording recording, string error)
    {
        if (recording.IsAudio || recording.Process.StartedSaving || recording.Process.CapturedFor == null
            || recording.Process.FolderPath is not { } folder || !Directory.Exists(folder))
            return;
        new RecordingJournal(folder, "call").Write(new JournalEntry
        {
            Kind = JournalEntry.VideoEnd, File = recording.VideoFile, Error = error,
        });
    }

    /// <summary>
    /// Carries on a recording started by hand whose worker failed: a new worker records the same target into the same
    /// folder, as the folder's next video file and on the same clock, so only the moment of the failure is missing
    /// instead of the rest of the recording. Without the graphics card's encoder, which is what fails. Returns false
    /// when there is nothing to carry on: the app is exiting, the folder or the target is gone, or it has failed
    /// <see cref="MaxRecoveriesByHand"/> times already.
    /// </summary>
    private bool RecoverByHand(ActiveRecording recording, string error)
    {
        if (_exitAfterStop || recording.IsFinishing || recording.Process.FolderPath is not { } folder
            || !Directory.Exists(folder))
            return false;
        int done = _recoveriesByHand.GetValueOrDefault(folder);
        if (done >= MaxRecoveriesByHand)
            return false;
        string videoFile = NextVideoFile(folder);
        var into = new RecordingOutput(folder, videoFile, AudioFiles: true, SoftwareEncoder: true,
            AudioStart: AudioClock(folder));
        if (!StartRecording(recording.Target, null, into: into))
            return false;
        _recoveriesByHand[folder] = done + 1;
        WarningLog.Append($"Recording {Path.GetFileName(folder)} failed: {error} Recording \"{recording.Target.Name}\" "
            + $"again at once as {videoFile}.");
        return true;
    }

    /// <summary>The folder's next free numbered video file (video-2.mp4, video-3.mp4, ...).</summary>
    private static string NextVideoFile(string folder)
    {
        for (int number = 2; ; number++)
        {
            string name = RecordingSession.NumberedVideoFileName(number);
            if (!File.Exists(Path.Combine(folder, name)) && !File.Exists(Path.Combine(folder, RecordingSession.TempFileName(name))))
                return name;
        }
    }

    /// <summary>The clock the folder's files are on, so audio recorded from now on lines up with them.</summary>
    private static long? AudioClock(string folder)
    {
        var entries = RecordingJournal.ReadAll(folder);
        var starts = entries.Where(e => e.Kind == JournalEntry.TrackStart).Select(e => e.Qpc).ToList();
        return starts.Count > 0 ? starts.Min() : entries.Count > 0 ? entries.Min(e => e.Qpc) : null;
    }

    /// <summary>
    /// Finishes a recording folder in a <see cref="RecordingFinisher"/> process, shown as saving until it is done. Runs
    /// while the app is exiting too, so nothing is left half done.
    /// </summary>
    private void StartFinishing(string folder, bool auto, MeetingCall? call, string? endNote = null)
    {
        var process = RecordingProcess.ForFinishing(_ui, folder, auto);
        var finishing = new ActiveRecording(process, new RecordingTarget(Path.GetFileName(folder), IntPtr.Zero, null), call, "")
        {
            IsFinishing = true,
            FinishAuto = auto,
        };
        finishing.Enter(RecordingPhase.Saving);
        process.Warning += (_, text) => AddProblem(text);
        process.Log += (_, text) => call?.Recorder.LogFinishing(text);
        process.Progress += (_, text) => OnFinishProgress(finishing, text);
        process.Dropped += (_, text) =>
        {
            WarningLog.Append(text);
            call?.Recorder.LogFinishing(text);
        };
        process.Finished += (_, error) => OnRecordingFinished(finishing, error);
        _finishNotes[finishing] = endNote;
        _recordings.Add(finishing);
        RefreshState();
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _recordings.Remove(finishing);
            RefreshState();
            AddProblem($"Could not finish saving {Path.GetFileName(folder)}: {ex.Message}");
        }
    }

    /// <summary>
    /// A finisher said how far it has got: it is still working, so it isn't given up on, and the tray says what it is
    /// doing. Each stage is logged once, so a recording that took long can be looked into afterwards.
    /// </summary>
    private void OnFinishProgress(ActiveRecording finishing, string text)
    {
        finishing.NoteProgress();
        bool newStage = !_finishProgress.TryGetValue(finishing, out string? last) || Stage(last) != Stage(text);
        _finishProgress[finishing] = text;
        if (newStage)
            finishing.Call?.Recorder.LogFinishing($"Finishing {Path.GetFileName(finishing.Process.FolderPath ?? "")}: {text}");
        RefreshIcon();
    }

    /// <summary>What a finisher is doing, without how far it has got: "adding the sound to video.mp4 (12%)".</summary>
    private static string Stage(string progress) => progress.Split(" (")[0];

    private void OnFinished(ActiveRecording finishing, string? error)
    {
        _finishNotes.Remove(finishing, out string? endNote);
        _finishProgress.Remove(finishing);
        string folder = finishing.Process.FolderPath ?? "";
        if (error != null && FinishAgain(finishing, folder, error, endNote))
            return;
        _finishAttempts.Remove(folder);
        if (finishing.Call is { } call)
        {
            call.Recorder.OnCallFinished(call, folder, error);
            return;
        }
        if (error != null)
        {
            AddProblem($"Could not finish saving {Path.GetFileName(folder)}: {error}");
            return;
        }
        if (!Directory.Exists(folder))
            return;
        _lastFolder = folder;
        if (!_exitAfterStop && _problems.Count == 0)
            ShowBalloon("Recording saved", Join(endNote ?? "", "Click to open " + Path.GetFileName(folder)), ToolTipIcon.Info);
    }

    /// <summary>
    /// Finishing a folder failed or got stuck while its files are still there: it is finished again at once instead of
    /// being left half done, with raw audio files, videos without sound and no README.md. A stuck Media Foundation
    /// writer or a killed finisher gets through on the next run. False when there is nothing left to finish, the app
    /// is exiting, or the tries are used up; the problem is then raised as before.
    /// </summary>
    private bool FinishAgain(ActiveRecording finishing, string folder, string error, string? endNote)
    {
        if (folder.Length == 0 || _exitAfterStop || !Directory.Exists(folder) || !RecordingJournal.Paths(folder).Any())
            return false;
        int done = _finishAttempts.GetValueOrDefault(folder);
        if (done >= MaxFinishRetries)
            return false;
        _finishAttempts[folder] = done + 1;
        string note = $"Finishing {Path.GetFileName(folder)} failed: {error} Finishing it again "
            + $"(try {done + 2} of {MaxFinishRetries + 1}).";
        WarningLog.Append(note);
        finishing.Call?.Recorder.LogFinishing(note);
        StartFinishing(folder, finishing.FinishAuto, finishing.Call, endNote);
        return true;
    }

    /// <summary>
    /// Finishes the recordings left unfinished by an earlier run that was killed or crashed: folders in the recordings
    /// folder that still hold journals and haven't been written to for a while.
    /// </summary>
    private void FinishUnfinishedFolders()
    {
        try
        {
            if (!Directory.Exists(_settings.RecordingsRoot))
                return;
            foreach (var folder in new DirectoryInfo(_settings.RecordingsRoot).EnumerateDirectories())
            {
                var journals = RecordingJournal.Paths(folder.FullName).ToList();
                if (journals.Count == 0 || folder.EnumerateFiles().Any(f => DateTime.UtcNow - f.LastWriteTimeUtc < UnfinishedQuietTime))
                    continue;
                bool auto = RecordingJournal.ReadAll(folder.FullName).Any(e => e.Kind == JournalEntry.Recording && e.Auto == true);
                AudioLog($"Finishing {folder.Name}, left unfinished by an earlier run.");
                StartFinishing(folder.FullName, auto, null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AudioLog($"Could not look for unfinished recordings: {ex.Message}");
        }
    }

    /// <summary>Appends to audio.log: devices, which sources each recording uses, switches and device changes.</summary>
    private static void AudioLog(string text) => LogFile.Append(AppPaths.AudioLogPath, text.Replace(" | ", "\n    "), multiline: true);

    IReadOnlyCollection<ActiveRecording> IAutoRecordHost.Recordings => _recordings;

    bool IAutoRecordHost.IsExiting => _exitAfterStop;

    string IAutoRecordHost.EnsureRecordingsRoot() => EnsureRoot();

    bool IAutoRecordHost.StartRecording(RecordingTarget target, MeetingCall call, bool softwareEncoder, long? audioStart) =>
        StartRecording(target, call, softwareEncoder, audioStart);

    void IAutoRecordHost.StopRecording(ActiveRecording recording) => StopRecording(recording);

    void IAutoRecordHost.FinishCall(MeetingCall call)
    {
        if (!Directory.Exists(call.Folder))
            return;
        StartFinishing(call.Folder, auto: true, call);
    }

    void IAutoRecordHost.AddProblem(string text) => AddProblem(text);

    void IAutoRecordHost.ShowBalloon(string title, string text, ToolTipIcon icon) => ShowBalloon(title, text, icon);

    void IAutoRecordHost.OnCallSaved(string folder)
    {
        _lastFolder = folder;
        if (!_exitAfterStop && _problems.Count == 0)
            ShowBalloon("Recording saved", "Click to open " + Path.GetFileName(folder), ToolTipIcon.Info);
    }

    /// <summary>
    /// Answers a close request from install/uninstall (App deployment standard v2.2, section 4.4): exits when idle;
    /// while a recording is starting, running or saving it refuses and carries on.
    /// </summary>
    private void OnExitRequested()
    {
        if (_recordings.Count == 0)
        {
            ExitNow();
            return;
        }
        _exitRefused.Set();
        ShowBalloon("Install postponed",
            "An install tried to close Meeting Recorder while recording and was refused. Run it again once the recording is saved.",
            ToolTipIcon.Info);
    }

    private void Exit()
    {
        _exitAfterStop = true;
        StopAll();
        RefreshState();
        ExitIfDone();
    }

    /// <summary>Exits once the last recording is saved, after Exit was chosen while recording.</summary>
    private void ExitIfDone()
    {
        if (_exitAfterStop && _recordings.Count == 0)
            ExitNow();
    }

    private void ExitNow()
    {
        _deviceWatcher?.Dispose();
        _watchdog.Dispose();
        _animation.Dispose();
        _autoRecordTimer.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        ExitThread();
    }

    private string EnsureRoot()
    {
        Directory.CreateDirectory(_settings.RecordingsRoot);
        return _settings.RecordingsRoot;
    }

    private void ShowBalloon(string title, string text, ToolTipIcon icon) =>
        _tray.ShowBalloonTip(5000, title, string.IsNullOrEmpty(text) ? title : text, icon);

    private void OpenWarningLog()
    {
        if (File.Exists(WarningLog.LogPath))
            OpenFile(WarningLog.LogPath);
        else
            ShowBalloon("No warnings logged", "Nothing has needed attention so far.", ToolTipIcon.Info);
    }

    private static void OpenFolder(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });

    private static void OpenFile(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private static string Join(string first, string second) =>
        string.IsNullOrEmpty(second) ? first : first + "\n" + second;

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..(max - 3)] + "...";

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };
}
