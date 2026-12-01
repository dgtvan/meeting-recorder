using System.Runtime.InteropServices;

namespace MeetingRecorder;

/// <summary>What an <see cref="AutoRecorder"/> needs from the tray: its recordings, and a way to tell the user.</summary>
interface IAutoRecordHost
{
    IReadOnlyCollection<ActiveRecording> Recordings { get; }

    /// <summary>True once the app is exiting; no recording starts then.</summary>
    bool IsExiting { get; }

    /// <summary>Creates the recordings folder if needed and returns it.</summary>
    string EnsureRecordingsRoot();

    /// <summary>
    /// Starts recording a window or a call's audio into the call's folder; false when it didn't start.
    /// <paramref name="softwareEncoder"/> encodes without the graphics card, for a window recorded again after its
    /// encoder failed; <paramref name="audioStart"/> is the clock the audio files join, for one started again mid-call.
    /// </summary>
    bool StartRecording(RecordingTarget target, MeetingCall call, bool softwareEncoder = false, long? audioStart = null);

    void StopRecording(ActiveRecording recording);

    /// <summary>
    /// Finishes the folder of a call whose recordings are all saved (<see cref="RecordingFinisher"/>); calls
    /// <see cref="AutoRecorder.OnCallFinished"/> once done.
    /// </summary>
    void FinishCall(MeetingCall call);

    /// <summary>Something the user must act on: logged, and the tray shows a warning until they look at it.</summary>
    void AddProblem(string text);

    void ShowBalloon(string title, string text, ToolTipIcon icon);

    /// <summary>A call's folder is complete; it is the one to open from the tray now.</summary>
    void OnCallSaved(string folder);
}

/// <summary>
/// Auto-records one meeting app's calls, checked every few seconds by the tray. Once a call has been seen for a few
/// seconds it records every meeting window into the call's folder (a call on hold keeps its own window, so it is
/// recorded too) and the call's audio with the first one. It stops a window's video as soon as the window closes, and
/// the whole call once no meeting window is open or the app is out of the call for a few seconds.
/// </summary>
/// <remarks>
/// While the user shares their screen in a recorded call, what they share is recorded too (share.mp4), found the
/// moment a window is shown or hidden; the finisher cuts it into the meeting's video. The meeting app minimizes its
/// meeting window during a share, so the cut back is where it shows again, or <see cref="ShareEndGrace"/> after the
/// share stopped, written to the call's journal (<see cref="JournalEntry.ShareEnd"/>).
/// </remarks>
sealed class AutoRecorder(IMeetingApp app, IAutoRecordHost host)
{
    /// <summary>How often <see cref="Check"/> is called.</summary>
    public const int CheckMilliseconds = 3000;
    /// <summary>
    /// How many times one call's recordings are started again after one of them failed part way through. A capture or
    /// encoder that fails at once would otherwise record nothing but a few seconds over and over.
    /// </summary>
    private const int MaxRecoveries = 10;
    /// <summary>
    /// How many times a recording that failed before its first frame is started again in one call: fewer, because a
    /// window that cannot be captured at all fails at once, every time.
    /// </summary>
    private const int MaxStartRetries = 3;
    // A call must be seen twice to start (skips a quick device test) and be gone four times in a row to stop (rides
    // out a device switch mid-call).
    private const int CallStartedChecks = 2;
    private const int CallEndedChecks = 4;
    // A call whose meeting windows are all closed ends after two checks, long enough for Teams to replace the
    // pre-join screen with the meeting window.
    private const int NoWindowChecks = 2;
    private static readonly TimeSpan ShareEndGrace = TimeSpan.FromSeconds(5);
    // Window events come in bursts; the share is looked at once a burst settles.
    private const int ShareCheckDelayMs = 100;

    private readonly MeetingLog _log = new(app);
    // Meeting windows auto-recorded during this call: one that was stopped by hand or failed waits for the next call.
    private readonly HashSet<IntPtr> _tried = [];
    private int _callChecks;
    private int _noCallChecks;
    private int _noWindowChecks;
    private bool _callSeen;
    private MeetingCall? _call;
    private ActiveRecording? _share;
    // When the share being recorded stopped (local time and journal clock), while waiting for the meeting window.
    private (DateTime Time, long Qpc)? _shareGone;
    private WindowEvents? _windowEvents;
    private System.Windows.Forms.Timer? _shareCheck;
    private Rectangle? _unmatchedShare;
    // A share that failed to record isn't tried again until the user shares something else.
    private RecordingTarget? _failedShare;
    // Window recordings of this call started again after one failed, and whether to leave the graphics card's encoder
    // alone for the rest of the call.
    private int _recoveries;
    private int _startRetries;
    private bool _softwareEncoder;

    public IMeetingApp App => app;

    /// <summary>Forgets what the last checks saw, e.g. after auto-record was turned back on.</summary>
    public void Reset() => _callChecks = _noCallChecks = 0;

    public void Check()
    {
        if (_call is { IsYoung: false, HeldProblems.Count: > 0 } lasting)
            RaiseHeldProblems(lasting);
        // Meeting apps close the meeting window the moment the call ends, so this is the quickest end signal. Teams
        // also replaces the window mid-call (the pre-join screen, which already holds the microphone, becomes the
        // meeting window on Join); the new window is recorded below like any other, and the call's audio carries on.
        foreach (var recording in host.Recordings.Where(r => r.Call?.Recorder == this && !r.IsAudio && !r.IsShare && r.IsCapturing
                     && !WindowList.IsAlive(r.Target.WindowHandle)).ToList())
            host.StopRecording(recording);
        // With every meeting window gone for a moment the call is over, well before the app lets go of the microphone.
        if (_call != null && app.FindMeetingWindows(onScreenOnly: false).Count == 0)
        {
            if (++_noWindowChecks >= NoWindowChecks)
                EndCall("no meeting window open");
        }
        else
        {
            _noWindowChecks = 0;
        }

        bool inCall;
        try
        {
            inCall = app.IsCallActive();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // Audio devices can be mid-change; the next check decides.
            return;
        }

        if (!inCall)
        {
            _callChecks = 0;
            if (++_noCallChecks < CallEndedChecks)
                return;
            _tried.Clear();
            EndCall("the app left the call");
            if (_callSeen)
            {
                _callSeen = false;
                _log.Reset();
                _log.Append("Call over.");
            }
            return;
        }

        _noCallChecks = 0;
        if (!_callSeen)
        {
            _callSeen = true;
            _log.Append("Call seen.");
        }
        _log.SnapshotIfChanged();
        if (++_callChecks < CallStartedChecks || host.IsExiting)
            return;
        foreach (var window in app.FindMeetingWindows())
        {
            if (!_tried.Add(window.Handle))
                continue;
            bool first = _call == null;
            if (StartWindow(window))
                host.ShowBalloon(first ? $"Recording {app.DisplayName} meeting" : $"Also recording another {app.DisplayName} window",
                    $"{window.Title}\nStops by itself when the meeting ends.", ToolTipIcon.Info);
        }
        WatchShares(_call != null);
        CheckShare();
    }

    /// <summary>Listens to window events while a call is recorded, to catch a screen share starting and ending at once.</summary>
    private void WatchShares(bool on)
    {
        if (on && _windowEvents == null)
        {
            _shareCheck = new System.Windows.Forms.Timer { Interval = ShareCheckDelayMs };
            _shareCheck.Tick += (_, _) =>
            {
                _shareCheck!.Stop();
                CheckShare();
            };
            _windowEvents = new WindowEvents();
            _windowEvents.Changed += () =>
            {
                if (!_shareCheck.Enabled)
                    _shareCheck.Start();
            };
        }
        else if (!on && _windowEvents != null)
        {
            _windowEvents.Dispose();
            _windowEvents = null;
            _shareCheck!.Dispose();
            _shareCheck = null;
        }
    }

    /// <summary>
    /// Starts recording what the user shares, switches when they share something else, and once the share stopped
    /// marks the cut back to the meeting window and stops recording it.
    /// </summary>
    private void CheckShare()
    {
        if (_call is not { } call || host.IsExiting)
            return;
        SharedContent? share;
        try
        {
            share = app.FindShare();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return;
        }

        if (_share is { } current)
        {
            if (share != null && (share.Target == null || SameTarget(share.Target, current.Target)))
            {
                _shareGone = null;
                return;
            }
            if (share?.Target is { } other)
            {
                EndShare(current, (DateTime.Now, RecordingJournal.Now()), "the user shares something else");
                StartShare(call, other);
                return;
            }
            var now = (DateTime.Now, RecordingJournal.Now());
            _shareGone ??= now;
            if (IsMeetingWindowShown(call))
                EndShare(current, now, "the meeting window shows again");
            else if (now.Item1 - _shareGone.Value.Time >= ShareEndGrace)
                EndShare(current, _shareGone.Value, "the share stopped");
            else if (_shareCheck is { Enabled: false } timer)
                timer.Start();
            return;
        }

        if (share?.Target is not { } shared || !SameTarget(shared, _failedShare))
            _failedShare = null;
        if (share?.Target is { } target && _failedShare == null)
            StartShare(call, target);
        else if (share != null && share.Bounds != _unmatchedShare)
            _log.Append($"Screen share at {share.Bounds} matches no window or display; not recorded yet.");
        _unmatchedShare = share is { Target: null } ? share.Bounds : null;
    }

    private void StartShare(MeetingCall call, RecordingTarget target)
    {
        _shareGone = null;
        _log.Append($"Recording the screen share ({target.Description}) as {call.NextShareFile}");
        if (host.StartRecording(target, call))
            _share = call.Shares.LastOrDefault(r => r.Target == target);
        else
            _failedShare = target;
    }

    /// <summary>Marks where the video cuts back to the meeting window and stops recording the share.</summary>
    private void EndShare(ActiveRecording share, (DateTime Time, long Qpc) cut, string reason)
    {
        _share = null;
        _shareGone = null;
        new RecordingJournal(share.Call!.Folder, "call").Write(new JournalEntry
        {
            Kind = JournalEntry.ShareEnd, File = share.VideoFile, Time = cut.Time, Qpc = cut.Qpc,
        });
        _log.Append($"Screen share {share.VideoFile} ended: {reason}.");
        if (share.IsCapturing)
            host.StopRecording(share);
    }

    private static bool SameTarget(RecordingTarget a, RecordingTarget? b) => b != null
        && (a.WindowHandle != IntPtr.Zero ? a.WindowHandle == b.WindowHandle
            : b.WindowHandle == IntPtr.Zero && a.DisplayDeviceName == b.DisplayDeviceName);

    /// <summary>True when one of the call's recorded meeting windows is on screen again (not minimized or hidden).</summary>
    private bool IsMeetingWindowShown(MeetingCall call) => call.Videos.Any(v => v.IsCapturing
        && WindowList.IsAlive(v.Target.WindowHandle) && MeetingWindows.NotShownReason(v.Target.WindowHandle) == null);

    /// <summary>Starts recording a meeting window into the current call's folder, starting the call first if needed.</summary>
    private bool StartWindow(WindowInfo window)
    {
        if (host.Recordings.Any(r => r.IsCapturing && r.Target.WindowHandle == window.Handle))
            return false;
        if (_call == null)
        {
            try
            {
                var startedAt = DateTime.Now;
                _call = new MeetingCall(this, RecordingSession.CreateFolder(host.EnsureRecordingsRoot(), startedAt, window.Title), startedAt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                host.AddProblem($"Could not start recording: {ex.Message}");
                return false;
            }
            _log.Append($"Call recording started in {_call.Folder}");
            // The meeting app's process, whose microphone is the one to record.
            var meetingApp = ProcessTree.ForWindow(window.Handle);
            host.StartRecording(RecordingTarget.ForAudio($"{app.DisplayName} call \"{window.Title}\"", meetingApp?.Id), _call);
        }
        _log.Append($"Recording window {window.Handle} \"{window.Title}\" as {_call.NextVideoFile}");
        return host.StartRecording(RecordingTarget.ForWindow(window), _call, _softwareEncoder);
    }

    /// <summary>Stops every recording of the current call; its folder is tidied up once the last one is saved.</summary>
    public void EndCall(string reason)
    {
        if (_call is not { } call)
            return;
        _log.Append($"Call recording ending: {reason}.");
        _call = null;
        _share = null;
        _shareGone = null;
        _recoveries = 0;
        _startRetries = 0;
        _softwareEncoder = false;
        WatchShares(false);
        _noWindowChecks = 0;
        call.Ended = true;
        foreach (var recording in host.Recordings.Where(r => r.Call == call).ToList())
            host.StopRecording(recording);
        FinishCallIfSaved(call);
    }

    /// <summary>A window was stopped from the menu; stopping the last window of the call ends the call.</summary>
    public void OnStoppedByHand(ActiveRecording recording)
    {
        if (recording.Call is { } call && call == _call
            && !host.Recordings.Any(r => r.Call == call && !r.IsAudio && !r.IsShare && r.IsCapturing))
            EndCall("its last window was stopped by hand");
    }

    /// <summary>
    /// Called when a recording of one of this app's calls has exited. A window that failed before its first frame while
    /// another window of the call is recorded is only logged: Teams opens windows with the meeting's title that can't
    /// be captured. So is one whose window closed before the recording started.
    /// </summary>
    public void OnRecordingFinished(ActiveRecording recording, string? error)
    {
        var call = recording.Call!;
        string length = recording.Process.CapturedFor is { } captured ? $"{captured.TotalSeconds:0} s" : "never started";
        _log.Append($"{(recording.IsAudio ? "Call audio" : recording.VideoFile)} ({recording.Target.Name}) ended: {length}"
            + (error != null ? $", failed: {error}" : "."));
        if (recording == _share)
            _share = null;
        if (error != null && recording.IsShare)
        {
            if (recording.Process.CapturedFor == null)
                _failedShare = recording.Target;
            // A share that was already being recorded is recorded again by the next CheckShare, within seconds, so
            // only those seconds are missing from the call's video: logged, not raised.
            bool recordedAgain = recording.Process.CapturedFor != null
                && recording.Call == _call && _call is { Ended: false } && !host.IsExiting;
            if (recordedAgain)
                WarningLog.Append($"{app.DisplayName} recording {recording.VideoFile} of the screen share "
                    + $"({recording.Target.Name}) failed after {length}: {error} Recording the share again.");
            else
                host.AddProblem($"Your screen share was not recorded: {error}");
        }
        else if (error != null && Recover(recording, error))
        {
            // Logged, not raised: the rest of the call is being recorded, and README.md says where it was cut off.
            WarningLog.Append($"{app.DisplayName} recording {(recording.IsAudio ? "audio" : recording.VideoFile)} "
                + $"({recording.Target.Name}) failed: {error} Recording it again at once.");
        }
        else if (error != null)
        {
            bool neverStarted = !recording.IsAudio && recording.Process.CapturedFor == null;
            if (neverStarted && call.Videos.Any(v => v != recording && v.Process.CapturedFor != null))
                WarningLog.Append($"{app.DisplayName} window not recorded ({recording.Target.Name}), the call's other windows are: {error}");
            else if (neverStarted && !IsMeetingWindowOpen(recording.Target.WindowHandle))
                _log.Append($"Window {recording.Target.WindowHandle} closed before its recording started; nothing to record.");
            else if (neverStarted && call.IsYoung)
            {
                // After a call ends Teams can still show its window for a moment, too briefly to record.
                call.HeldProblems.Add($"Recording failed: {error}");
                _log.Append("Problem held until the call proves longer than a moment.");
            }
            else
                host.AddProblem($"Recording failed: {error}");
        }
        FinishCallIfSaved(call);
    }

    /// <summary>
    /// Records what a failed recording was recording again, at once, while the call is still running: the call's audio
    /// into the same folder on the same clock, or a meeting window as the call's next video file, which the next
    /// <see cref="Check"/> starts within seconds. The rest of the call is then recorded instead of lost. A window is
    /// recorded again without the graphics card's encoder, because that is what fails. Returns false when there is
    /// nothing to recover: the call or the window is gone, the app is exiting, or the call has used up its tries.
    /// </summary>
    private bool Recover(ActiveRecording recording, string error)
    {
        if (recording.IsShare || recording.Call != _call || _call is not { Ended: false } call || host.IsExiting)
            return false;
        if (!recording.IsAudio && !IsMeetingWindowOpen(recording.Target.WindowHandle))
            return false;
        // A recording that never got a frame is a different failure from one cut off mid-call, and gets fewer tries.
        if (recording.Process.CapturedFor == null)
        {
            if (++_startRetries > MaxStartRetries)
                return false;
        }
        else if (++_recoveries > MaxRecoveries)
        {
            _log.Append($"{(recording.IsAudio ? "The call's audio" : recording.VideoFile)} failed and was not recorded "
                + $"again: this call has already started {MaxRecoveries} recording(s) over.");
            return false;
        }

        if (recording.IsAudio)
        {
            _log.Append($"The call's audio stopped ({error}); recording it again into the same folder, on the same clock.");
            return host.StartRecording(recording.Target, call, audioStart: AudioClock(call));
        }
        _softwareEncoder = true;
        _tried.Remove(recording.Target.WindowHandle);
        _log.Append($"{recording.VideoFile} failed ({error}); recording \"{recording.Target.Name}\" again as "
            + $"{call.NextVideoFile}, without the graphics card's encoder.");
        return true;
    }

    /// <summary>
    /// The clock the call's files are on: the first moment one of its audio files started, from the journals. Audio
    /// recorded from now on joins it, so every file in the folder still lines up with the videos.
    /// </summary>
    private static long? AudioClock(MeetingCall call)
    {
        var entries = RecordingJournal.ReadAll(call.Folder);
        var starts = entries.Where(e => e.Kind == JournalEntry.TrackStart).Select(e => e.Qpc).ToList();
        return starts.Count > 0 ? starts.Min() : entries.Count > 0 ? entries.Min(e => e.Qpc) : null;
    }

    /// <summary>
    /// False when the window is gone or no longer a meeting window: Teams closes or hides a meeting window that has
    /// just opened when the user leaves or rejoins, and a recording started on it in that moment fails.
    /// </summary>
    private bool IsMeetingWindowOpen(IntPtr handle)
    {
        try
        {
            return WindowList.IsAlive(handle) && app.FindMeetingWindows(onScreenOnly: false).Any(w => w.Handle == handle);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return true;
        }
    }

    private void FinishCallIfSaved(MeetingCall call)
    {
        if (call.Ended && !call.Finishing && !host.Recordings.Any(r => r.Call == call))
        {
            call.Finishing = true;
            host.FinishCall(call);
        }
    }

    private void RaiseHeldProblems(MeetingCall call)
    {
        foreach (string problem in call.HeldProblems)
            host.AddProblem(problem);
        call.HeldProblems.Clear();
    }

    /// <summary>A line from the finisher of one of this app's calls, for meetings.log.</summary>
    public void LogFinishing(string text) => _log.Append(text);

    /// <summary>A call's folder is finished (<paramref name="folder"/> is its final path), or finishing failed.</summary>
    public void OnCallFinished(MeetingCall call, string folder, string? error)
    {
        if (error == null && !Directory.Exists(folder))
        {
            foreach (string problem in call.HeldProblems)
                _log.Append($"Not raised, the call was dropped as too short: {problem}");
            call.HeldProblems.Clear();
        }
        RaiseHeldProblems(call);
        if (error != null)
        {
            host.AddProblem($"Could not finish the {app.DisplayName} recording {Path.GetFileName(call.Folder)}: {error}");
            return;
        }
        if (Directory.Exists(folder))
            host.OnCallSaved(folder);
    }
}
