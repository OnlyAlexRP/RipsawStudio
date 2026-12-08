using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Imaging;
using RipsawStudio.Audio;
using RipsawStudio.Interop;
using RipsawStudio.Record;
using RipsawStudio.Render;
using RipsawStudio.Render.FrameGen;

namespace RipsawStudio.Capture;

public sealed class EngineStats
{
    public double CaptureFps { get; init; }
    /// <summary>Frames actually put on screen per second. Below CaptureFps means the display is the bottleneck.</summary>
    public double PresentFps { get; init; }
    public double PresentMs { get; init; }
    /// <summary>Time spent waiting for the display before a frame is presented.</summary>
    public double VSyncWaitMs { get; init; }
    /// <summary>
    /// Milliseconds between the app receiving a frame and that frame being on screen.
    /// This is the delay the app is responsible for; the card's own delay is on top.
    /// </summary>
    public double PipelineMs { get; init; }
    public bool VSyncOn { get; init; }
    public double DisplayRefreshHz { get; init; }
    /// <summary>Frames handed to the display that it has not shown yet.</summary>
    public int QueuedFrames { get; init; }
    public long FramesDropped { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Format { get; init; } = "";
    public bool Gpu { get; init; }
    public double AudioBufferedMs { get; init; }
    public float AudioPeak { get; init; }
    public TimeSpan RecordingElapsed { get; init; }
    /// <summary>Size of the file being recorded, in bytes. Zero when not recording.</summary>
    public long RecordingBytes { get; init; }
    /// <summary>Free space on the drive being recorded to, or -1 when unknown.</summary>
    public long FreeDiskBytes { get; init; } = -1;
    /// <summary>The encoder the recording actually runs on, e.g. "NVIDIA NVENC".</summary>
    public string RecordingEncoder { get; init; } = "";
    /// <summary>Whether the rolling replay buffer is running.</summary>
    public bool ReplayArmed { get; init; }
    /// <summary>How much of the replay window is actually saveable right now.</summary>
    public double ReplayBufferedSeconds { get; init; }
    /// <summary>Why the buffer is not running, when that is because something failed.</summary>
    public string? ReplayError { get; init; }
    /// <summary>Seconds since the last frame arrived while live; large means no signal.</summary>
    public double SecondsSinceFrame { get; init; }
    /// <summary>Frame generation's live numbers, or empty when it is off.</summary>
    public string FrameGen { get; init; } = "";
}

/// <summary>A recording started, stopped or moved on to a new file without the UI asking.</summary>
public sealed class RecordingChangedEventArgs : EventArgs
{
    public required bool Recording { get; init; }
    /// <summary>The file now being written, when still recording.</summary>
    public string? Path { get; init; }
    /// <summary>A file that was just closed and is being finalised.</summary>
    public string? FinishedPath { get; init; }
    /// <summary>Why, when it was not the user's doing.</summary>
    public string? Message { get; init; }
    public bool IsError { get; init; }
}

/// <summary>
/// Owns the whole pipeline on two dedicated MTA threads. The capture thread reads frames,
/// records them and runs commands; the render thread draws and presents. Splitting them is
/// what stops a wait on the display from delaying the next read. Both stay MTA so no COM
/// call is ever marshalled between apartments, which is a real per-frame cost at 60 Hz.
/// The UI talks to the engine only through posted commands.
/// </summary>
public sealed class CaptureEngine : IDisposable
{
    /// <summary>Recording stops by itself below this much free space, so the file can still be finalised.</summary>
    private const long MinFreeBytes = 512L * 1024 * 1024;

    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _recordLock = new();
    /// <summary>Guards the presenter against the capture thread and the render thread at once.</summary>
    private readonly object _presenterLock = new();
    private readonly AutoResetEvent _frameReady = new(false);
    /// <summary>Guards the handoff slot. Kept separate from the event so neither is used as the other.</summary>
    private readonly object _slotLock = new();
    private Thread? _thread;
    private Thread? _renderThread;
    private volatile bool _alive = true;

    /// <summary>
    /// The single slot the capture thread hands frames to. Only the newest frame is kept:
    /// if the display cannot keep up, the older frame is dropped rather than queued, because
    /// showing a stale frame late is worse than not showing it at all.
    /// </summary>
    private PendingFrame? _pending;

    private sealed class PendingFrame
    {
        public required IMFSample Sample { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        /// <summary>When the capture thread got it, so we can report how stale it was on screen.</summary>
        public required long ArrivalTicks { get; init; }
        /// <summary>Which presenter the frame's surface belongs to; a GPU switch makes it unusable.</summary>
        public required int Generation { get; init; }
    }

    private Presenter? _presenter;
    private volatile int _presenterGeneration;
    private VideoSource? _source;
    /// <summary>
    /// The take being written, or null. Swapped out under <see cref="_recordLock"/> and then
    /// finalised elsewhere, so stopping never holds the capture thread through a finalise.
    /// </summary>
    private Recorder? _recorder;
    private readonly ReplayBuffer _replay = new();
    private readonly List<Task> _finalizing = new();

    private List<EncoderInfo>? _encoders;
    private readonly Dictionary<string, EncoderDevice> _encoderDevices = new(StringComparer.OrdinalIgnoreCase);
    private RecordSettings _recordSettings = new();

    private VideoDeviceInfo? _device;
    private VideoFormat? _formatInUse;
    private int _frameWidth, _frameHeight;
    private uint _fpsNum = 60, _fpsDen = 1;
    private Guid _outputSubtype;
    private bool _streaming;
    private bool _softwareFallback;
    private string? _adapter;
    private PictureSettings _picture = new();

    // ---- frame generation (see FrameGenPipeline) ----
    /// <summary>What the user asked for. Replaced whole; the render thread acts on it.</summary>
    private volatile FrameGenSettings _frameGenWanted = new();
    /// <summary>The live pipeline. Render thread, under the presenter lock.</summary>
    private FrameGenPipeline? _fg;
    /// <summary>What the live pipeline, or the one being built, was made for; empty when off.</summary>
    private string _fgKey = "";
    private Task<FrameGenPipeline>? _fgBuild;
    /// <summary>
    /// The pipeline is live: the capture thread hands every frame over in order (not just the
    /// newest) and leaves recording and replay to the render thread.
    /// </summary>
    private volatile bool _fgActive;
    private volatile int _fgMultiplier = 1;
    private bool _fgDisplayToken;
    // Frame generation's display slot: when it came free, when the last one was given up, and
    // the duplicated display wait it comes through (see DisplayWait).
    private long _slotAt, _slotWantedAt;
    private WaitHandle? _displayWait;
    private Presenter? _displayWaitOwner;
    private int _displayWaitVersion = -1;
    private bool _fgWarned;
    private readonly ConcurrentQueue<PendingFrame> _fgFrames = new();
    private readonly PreciseWait _preciseWait = new();
    /// <summary>Which thread feeds the take and the replay buffer, fixed when each one starts.</summary>
    private volatile bool _recorderFg, _replayFg;
    // The rate each was started at: the recording cap or the multiplier can change it.
    private uint _recorderFps, _replayFps;

    private IntPtr _pendingHwnd;
    private int _pendingWidth, _pendingHeight;

    private long _framesDropped;
    private double _presentMsAvg;
    private double _waitMsAvg;
    private double _pipelineMsAvg;
    private long _fpsWindowStart;
    private long _fpsWindowFrames;
    private long _presentWindowFrames;
    private double _measuredFps;
    private double _measuredPresentFps;
    private long _lastFrameTicks;
    private volatile PerfTrace? _trace;

    private long _recordStartTicks;
    private string? _recordBasePath;
    private int _recordPart;
    private long _lastDiskCheck;
    private long _freeDiskBytes = -1;
    private string _recordingEncoder = "";

    private readonly List<(string Path, TaskCompletionSource<string> Completion)> _screenshots = new();

    public AudioMonitor Audio { get; } = new();

    public event EventHandler<string>? Status;
    public event EventHandler<string>? Failed;
    public event EventHandler<EngineStats>? Stats;
    /// <summary>The input changed resolution or format mid-stream.</summary>
    public event EventHandler? SourceFormatChanged;
    /// <summary>The preview stopped on its own - the card was unplugged or stopped sending.</summary>
    public event EventHandler? StreamLost;
    public event EventHandler<RecordingChangedEventArgs>? RecordingChanged;

    public bool IsStreaming => _streaming;
    /// <summary>The source's frame rate, 0 before the first start.</summary>
    public double SourceFps
    {
        get
        {
            uint num = _fpsNum, den = _fpsDen;
            return den == 0 ? 0 : (double)num / den;
        }
    }

    public bool IsRecording => _recorder?.IsRecording == true;
    public string? RecordingPath => _recorder?.FilePath;

    /// <summary>True while the rolling replay buffer is actually keeping segments.</summary>
    public bool IsReplayArmed => _replay.IsRunning;
    /// <summary>Seconds currently saveable from the replay buffer.</summary>
    public double ReplayBufferedSeconds => _replay.BufferedSeconds;
    /// <summary>Whether what the buffer is keeping has a sound track in it.</summary>
    public bool ReplayHasAudio => _replay.HasAudio;

    private bool _replayEnabled;
    /// <summary>
    /// Whether the replay buffer should run. It only actually runs while the preview is
    /// live, so setting this before starting arms it as soon as there is something to keep.
    /// </summary>
    public bool ReplayEnabled
    {
        get => _replayEnabled;
        set { _replayEnabled = value; Post(ApplyReplayState); }
    }

    private string? _replayError;
    private int _replayBufferSeconds = 60;
    public int ReplayBufferSeconds
    {
        get => _replayBufferSeconds;
        set { _replayBufferSeconds = value; Post(() => _replay.BufferSeconds = value); }
    }

    /// <summary>
    /// Re-checks whether the buffer should be running. Worth calling once audio is up, so
    /// the first segment already has a sound stream in it - the joined clip takes its layout
    /// from the first segment, so a silent one there means a silent replay.
    /// </summary>
    public void RefreshReplay() => Post(ApplyReplayState);

    /// <summary>
    /// Takes a copy of the recording settings. A running replay buffer is restarted when the
    /// picture side changed (encoder, codec, bitrate...), since its segments must all match.
    /// </summary>
    public void SetRecordSettings(RecordSettings settings)
    {
        var copy = settings.Clone();
        Audio.SeparateMicTrack = copy.SeparateMicTrack;
        Post(() =>
        {
            bool videoChanged = !SameVideo(_recordSettings, copy);
            bool micTrackChanged = _recordSettings.SeparateMicTrack != copy.SeparateMicTrack;
            _recordSettings = copy;
            if ((videoChanged || micTrackChanged) && _replay.IsRunning)
            {
                _replay.Stop();
                if (micTrackChanged) Status?.Invoke(this, Tr("Instant replay buffer cleared: the microphone track changed."));
                ApplyReplayState();
            }
            // A file's tracks are fixed once it starts, so a new layout needs a new file.
            if (micTrackChanged && IsRecording)
                ContinueRecordingInNewFile(
                    next => Tr("The microphone track changed, recording continues in {0}", Path.GetFileName(next)),
                    ex => Tr("Recording stopped: the microphone track changed and a new file could not be started ({0})", ex.Message));
            // The cap on recordings with frame generation may have changed the rate.
            OnFrameGenModeChanged();
        });
    }

    private static bool SameVideo(RecordSettings a, RecordSettings b) =>
        a.Codec == b.Codec && a.EncoderId == b.EncoderId && a.RateControl == b.RateControl &&
        a.VideoBitrateKbps == b.VideoBitrateKbps && a.Quality == b.Quality &&
        a.KeyframeSeconds == b.KeyframeSeconds && a.FullRangeSource == b.FullRangeSource &&
        a.AudioOffsetMs == b.AudioOffsetMs && a.AudioBitrateKbps == b.AudioBitrateKbps;

    private bool _vsync;
    public bool VSync
    {
        get => _vsync;
        set { _vsync = value; Post(() => { if (_presenter is not null) _presenter.VSync = value; }); }
    }

    private ScalingMode _scaling = ScalingMode.Fit;
    public ScalingMode Scaling
    {
        get => _scaling;
        set { _scaling = value; Post(() => { if (_presenter is not null) _presenter.Scaling = value; }); }
    }

    private AspectMode _aspect = AspectMode.Auto;
    public AspectMode Aspect
    {
        get => _aspect;
        set { _aspect = value; Post(() => { if (_presenter is not null) _presenter.Aspect = value; }); }
    }

    /// <summary>Brightness, contrast, saturation, range and matrix, applied on the GPU.</summary>
    public void SetPicture(PictureSettings picture)
    {
        var copy = picture.Clone();
        Post(() =>
        {
            _picture = copy;
            lock (_presenterLock) _presenter?.SetPicture(copy);
        });
    }

    /// <summary>
    /// Frame generation for the preview, recordings and the replay buffer. Turning it on or off
    /// carries a running take on in a new file and restarts the replay buffer, because the
    /// frame rate they are written at changes.
    /// </summary>
    public void SetFrameGen(FrameGenSettings settings)
    {
        _frameGenWanted = settings.Clone();
        _frameReady.Set();
    }

    /// <summary>Which frame generation methods can run on the preview's GPU, and why not.</summary>
    public Task<List<FrameGenAvailability>> FrameGenAvailabilityAsync() =>
        Invoke(() => FrameGenCatalog.Check(_presenter));

    /// <summary>Every GPU that could drive the preview.</summary>
    public Task<List<string>> ListAdaptersAsync() => Invoke(Presenter.ListAdapters);

    /// <summary>Every H.264 / HEVC encoder on this machine, hardware and software.</summary>
    public Task<List<EncoderInfo>> ListEncodersAsync() => Invoke(() => Encoders().ToList());

    /// <summary>Name of the GPU the preview is drawn on, for picking the default encoder.</summary>
    public Task<string?> PreviewAdapterAsync() => Invoke(() => _presenter?.AdapterName);

    private List<EncoderInfo> Encoders()
    {
        if (_encoders is not null) return _encoders;
        try { _encoders = EncoderCatalog.Enumerate(); }
        catch { _encoders = new List<EncoderInfo>(); }
        return _encoders;
    }

    /// <summary>
    /// Rebuilds the whole graphics pipeline on a different GPU. The capture device has to be
    /// reopened too, because its frames are allocated by the old device.
    /// </summary>
    public Task SwitchAdapterAsync(string? adapter) =>
        Invoke(() =>
        {
            if (string.Equals(adapter, _adapter, StringComparison.OrdinalIgnoreCase)) return true;
            _adapter = adapter;

            var device = _device;
            var format = _formatInUse;
            bool wasStreaming = _streaming;

            StopCore();
            _source?.Dispose();
            _source = null;

            lock (_presenterLock)
            {
                _presenterGeneration++;
                _presenter?.Dispose();
                _presenter = new Presenter(_adapter)
                {
                    VSync = _vsync,
                    Scaling = _scaling,
                    Aspect = _aspect,
                };
                _presenter.SetPicture(_picture);
                if (_pendingHwnd != IntPtr.Zero)
                    _presenter.AttachWindow(_pendingHwnd, _pendingWidth, _pendingHeight);
                Status?.Invoke(this, Tr("Graphics: {0}", _presenter.AdapterDetail));
            }
            if (wasStreaming && device is not null && format is not null) StartCore(device, format);
            return true;
        });

    public CaptureEngine(string? adapter = null)
    {
        _adapter = adapter;
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "RipsawStudio.Capture",
            Priority = ThreadPriority.Highest,
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();

        _renderThread = new Thread(RenderThreadMain)
        {
            IsBackground = true,
            Name = "RipsawStudio.Render",
            Priority = ThreadPriority.Highest,
        };
        _renderThread.SetApartmentState(ApartmentState.MTA);
        _renderThread.Start();
        Audio.DataAvailable += OnAudioData;
        Audio.Status += (_, m) => Status?.Invoke(this, m);
        _replay.Status += (_, m) => Status?.Invoke(this, m);
    }

    // ---- public API (callable from the UI thread) --------------------------------------

    public void SetWindow(IntPtr hwnd, int width, int height) =>
        Post(() =>
        {
            _pendingHwnd = hwnd;
            _pendingWidth = width;
            _pendingHeight = height;
            lock (_presenterLock) _presenter?.AttachWindow(hwnd, width, height);
        });

    public void Resize(int width, int height) =>
        Post(() =>
        {
            _pendingWidth = width;
            _pendingHeight = height;
            lock (_presenterLock) _presenter?.Resize(width, height);
        });

    /// <summary>
    /// Enumerated here rather than on the UI thread so every Media Foundation call in the
    /// app happens on one MTA thread, after MFStartup has definitely run.
    /// </summary>
    public Task<List<VideoDeviceInfo>> EnumerateDevicesAsync() =>
        Invoke(DeviceEnumerator.EnumerateVideoDevices);

    public Task<string> DescribeAdapterAsync() =>
        Invoke(() => _presenter?.AdapterDetail ?? Tr("Direct3D failed to start"));

    public Task<string> DescribePacingAsync() =>
        Invoke(() => _presenter?.PacingDescription ?? "no renderer");

    public Task<List<VideoFormat>> QueryFormatsAsync(VideoDeviceInfo device) =>
        Invoke(() =>
        {
            OpenSource(device);
            return _source!.EnumerateFormats();
        });

    public Task StartAsync(VideoDeviceInfo device, VideoFormat format) =>
        Invoke(() => { StartCore(device, format); return true; });

    public Task StopAsync() => Invoke(() => { StopCore(); return true; });

    public Task StartRecordingAsync(string path) =>
        Invoke(() =>
        {
            if (!_streaming) throw new InvalidOperationException(Tr("Start the preview before recording."));
            if (IsRecording) return true;
            var free = FreeBytes(path);
            if (free >= 0 && free < MinFreeBytes * 2)
                throw new InvalidOperationException(Tr("Only {0} MB free on that drive. Free some space first.", free / 1024 / 1024));

            _recordBasePath = path;
            _recordPart = 1;
            StartRecorderCore(path);
            _recordStartTicks = _clock.Elapsed.Ticks;
            Status?.Invoke(this, Tr("Recording with {0}", _recordingEncoder));
            return true;
        });

    /// <summary>
    /// Stops the take and finalises it in the background. Deliberately not posted to the
    /// capture thread: that thread can be stuck inside ReadSample when the card loses its
    /// signal, and stopping a recording must work regardless.
    /// </summary>
    public async Task<string?> StopRecordingAsync()
    {
        return await DetachAndFinish();
    }

    /// <summary>Capture thread only. Builds a recorder for the current stream and makes it live.</summary>
    private void StartRecorderCore(string path)
    {
        var settings = _recordSettings.Clone();
        var plan = BuildPlan(settings);
        var recorder = new Recorder();
        bool fg = _fgActive;
        var (subtype, fpsNum) = EncodeFormat(fg);
        recorder.Start(path, settings, plan, settings.Container, subtype,
                       _frameWidth, _frameHeight, fpsNum, _fpsDen, Audio.CaptureFormat);
        _recorderFg = fg;
        _recorderFps = fpsNum;
        _recordingEncoder = recorder.ActiveEncoder is { Length: > 0 } active && active != "unknown"
            ? $"{active} {(plan.Codec == VideoCodec.Hevc ? "HEVC" : "H.264")}"
            : plan.Description;
        if (recorder.AudioProblem is { } problem) Failed?.Invoke(this, Tr("Recording: {0}", problem));
        lock (_recordLock) _recorder = recorder;
        _lastDiskCheck = 0;
    }

    /// <summary>
    /// Takes the recorder out of the capture loop and finalises it on a pool thread. The
    /// returned task completes once the file is playable. Callable from any thread.
    /// </summary>
    private Task<string?> DetachAndFinish()
    {
        Recorder? recorder;
        lock (_recordLock)
        {
            recorder = _recorder;
            _recorder = null;
        }
        if (recorder is null) return Task.FromResult<string?>(null);

        string? path = recorder.FilePath;
        var task = Task.Run(() =>
        {
            try { recorder.Stop(); }
            catch (Exception ex) { Failed?.Invoke(this, Tr("Finalising the recording failed: {0}", ex.Message)); }
            return path;
        });
        lock (_finalizing)
        {
            _finalizing.RemoveAll(t => t.IsCompleted);
            _finalizing.Add(task);
        }
        return task;
    }

    /// <summary>Stops a take the user did not stop, and tells the UI why.</summary>
    private void EndRecordingUnasked(string message, bool isError)
    {
        if (!IsRecording) return;
        string? path = RecordingPath;
        _ = DetachAndFinish();
        RecordingChanged?.Invoke(this, new RecordingChangedEventArgs
        {
            Recording = false,
            FinishedPath = path,
            Message = message,
            IsError = isError,
        });
    }

    /// <summary>
    /// Works out which encoder to build and on which device. Capture thread only. A GPU
    /// encoder on the preview's own GPU takes the captured surfaces as they are; one on
    /// another GPU gets copies through system memory, since surfaces cannot cross adapters.
    /// </summary>
    private EncoderPlan BuildPlan(RecordSettings settings)
    {
        var previewAdapter = _presenter?.AdapterName;
        var encoder = EncoderCatalog.Resolve(Encoders(), settings.Codec, settings.EncoderId, previewAdapter);
        if (encoder is null)
        {
            // Nothing enumerated at all (a stripped-down Windows, or the enumeration failed):
            // let the sink writer find whatever it can, the way the app always used to.
            return new EncoderPlan(settings.Codec, true, _presenter?.DeviceManager, false, "Automatic");
        }
        if (!encoder.Hardware) return EncoderPlan.Software(settings.Codec);

        if (EncoderCatalog.Same(encoder.AdapterName, previewAdapter) && !_softwareFallback)
            return new EncoderPlan(settings.Codec, true, _presenter?.DeviceManager, false, encoder.Label);

        if (!_encoderDevices.TryGetValue(encoder.AdapterName!, out var device))
        {
            device = new EncoderDevice(encoder.AdapterName!);
            _encoderDevices[encoder.AdapterName!] = device;
        }
        return new EncoderPlan(settings.Codec, true, device.DeviceManager, true, encoder.Label);
    }

    /// <summary>
    /// Writes the last <paramref name="seconds"/> out of the replay buffer. Rolling the open
    /// segment happens on the capture thread; joining the segments does not.
    /// </summary>
    public Task<string> SaveReplayAsync(int seconds, string path)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                _replay.SaveAsync(seconds, path, _clock.Elapsed.Ticks).ContinueWith(task =>
                {
                    if (task.IsFaulted) tcs.TrySetException(task.Exception!.InnerExceptions);
                    else if (task.IsCanceled) tcs.TrySetCanceled();
                    else tcs.TrySetResult(task.Result);
                }, TaskScheduler.Default);
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    /// <summary>Starts or stops the buffer to match what has been asked for. Capture thread only.</summary>
    private void ApplyReplayState()
    {
        _replay.BufferSeconds = _replayBufferSeconds;
        var audioFormat = Audio.CaptureFormat;

        if (!_replayEnabled || !_streaming)
        {
            if (_replay.IsRunning) _replay.Stop();
            return;
        }

        // Nothing to re-check when audio turns up late - which it does every launch, the
        // preview starting before the audio endpoint. Segments carry picture only, and the
        // sound ring resizes itself around whatever arrives.
        if (_replay.IsRunning) return;

        _replayError = null;
        try
        {
            var settings = _recordSettings.Clone();
            bool fg = _fgActive;
            var (subtype, fpsNum) = EncodeFormat(fg);
            _replay.Start(settings, BuildPlan(settings), subtype,
                          _frameWidth, _frameHeight, fpsNum, _fpsDen, audioFormat, _clock.Elapsed.Ticks);
            _replayFg = fg;
            _replayFps = fpsNum;
        }
        catch (Exception ex)
        {
            // Remembered as well as announced: a toast is gone in seconds, and otherwise the
            // Record page would sit there saying it was waiting for a preview that is running.
            _replayEnabled = false;
            _replayError = ex.Message;
            Failed?.Invoke(this, Tr("Instant replay could not start: {0}", ex.Message));
        }
    }

    /// <summary>
    /// Saves the next frame as a PNG. Several requests in a row each get a file; the pixels are
    /// read back on the capture thread, but the PNG is encoded on the pool - encoding a 1080p
    /// frame takes long enough to drop several frames if it ran inline.
    /// </summary>
    public Task<string> ScreenshotAsync(string path)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            if (!_streaming) { tcs.TrySetException(new InvalidOperationException(Tr("No live picture to capture."))); return; }
            _screenshots.Add((path, tcs));
        });
        return tcs.Task;
    }

    /// <summary>
    /// Records per-frame timings for a few seconds and returns a written report.
    /// Averages hide the problems that matter here, which are almost always occasional
    /// long frames rather than a raised mean.
    /// </summary>
    public Task<string> RunTraceAsync(int seconds)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            if (!_streaming)
            {
                tcs.TrySetException(new InvalidOperationException(Tr("Start the preview before tracing.")));
                return;
            }
            _trace = new PerfTrace(_clock.Elapsed.Ticks, seconds, _framesDropped, tcs);
        });
        return tcs.Task;
    }

    private void CheckTrace()
    {
        var trace = _trace;
        if (trace is null || !trace.IsFinished(_clock.Elapsed.Ticks)) return;
        _trace = null;
        try
        {
            trace.Completion.TrySetResult(trace.BuildReport(new TraceContext
            {
                Width = _frameWidth,
                Height = _frameHeight,
                Format = _outputSubtype == Guid.Empty ? "" : Mf.DescribeSubtype(_outputSubtype),
                SourceFps = _fpsDen == 0 ? 0 : (double)_fpsNum / _fpsDen,
                Gpu = _presenter?.AdapterDetail ?? "none",
                DisplayHz = _presenter?.DisplayRefreshHz ?? 0,
                DisplayAdapter = _presenter is { CrossAdapter: true } p ? p.DisplayAdapterName : null,
                VSync = _vsync,
                Pacing = _presenter?.PacingDescription ?? "no renderer",
                SoftwarePath = _softwareFallback,
                DroppedAtEnd = Interlocked.Read(ref _framesDropped),
                AudioBufferedMs = Audio.BufferedMs,
                AudioFormat = Audio.CaptureFormat is { } f ? $"{f.SampleRate} Hz, {f.Channels} ch" : "not running",
                ReplayArmed = _replay.IsRunning,
                Recording = IsRecording,
                MicRunning = Audio.MicRunning,
            }));
        }
        catch (Exception ex)
        {
            trace.Completion.TrySetException(ex);
        }
    }

    /// <summary>Drops any frames sitting in the driver, which resets accumulated delay.</summary>
    public void FlushPipeline() => Post(() => _source?.Flush());

    // ---- engine thread -----------------------------------------------------------------

    private void ThreadMain()
    {
        MfHelpers.Startup();
        try
        {
            var presenter = new Presenter(_adapter) { VSync = _vsync, Scaling = _scaling, Aspect = _aspect };
            if (_pendingHwnd != IntPtr.Zero)
                presenter.AttachWindow(_pendingHwnd, _pendingWidth, _pendingHeight);
            lock (_presenterLock) _presenter = presenter;
        }
        catch (Exception ex)
        {
            Failed?.Invoke(this, Tr("Direct3D could not start: {0}", ex.Message));
        }

        long lastStats = 0;
        while (_alive)
        {
            DrainCommands();
            if (!_alive) break;

            if (_streaming)
            {
                PumpOneFrame();
            }
            else
            {
                _wake.Wait(50);
                _wake.Reset();
            }

            long now = _clock.ElapsedMilliseconds;
            if (now - lastStats >= 500)
            {
                lastStats = now;
                CheckDisk(now);
                PublishStats();
                CheckTrace();
            }
        }

        _replay.Dispose();
        // At shutdown the finalise has to happen before the process goes, so it runs inline.
        Recorder? last;
        lock (_recordLock) { last = _recorder; _recorder = null; }
        try { last?.Dispose(); } catch { }
        _source?.Dispose();
        lock (_presenterLock)
        {
            _presenter?.Dispose();
            _presenter = null;
        }
        foreach (var device in _encoderDevices.Values) device.Dispose();
        _encoderDevices.Clear();
        MfHelpers.Shutdown();
    }

    private void DrainCommands()
    {
        while (_commands.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception ex) { Failed?.Invoke(this, ex.Message); }
        }
    }

    private void PumpOneFrame()
    {
        IMFSample? sample = null;
        try
        {
            sample = _source!.ReadSample(out var flags, out _);

            if (flags.HasFlag(Mf.SourceReaderFlags.EndOfStream))
            {
                Failed?.Invoke(this, Tr("The capture device stopped sending video (unplugged, or claimed by another app)."));
                StopCore();
                StreamLost?.Invoke(this, EventArgs.Empty);
                return;
            }
            if (flags.HasFlag(Mf.SourceReaderFlags.CurrentMediaTypeChanged) ||
                flags.HasFlag(Mf.SourceReaderFlags.NativeMediaTypeChanged))
            {
                ApplyFormatChange();
            }
            if (sample is null) return;   // stream tick: no picture this time round
            _lastFrameTicks = _clock.Elapsed.Ticks;

            if (_screenshots.Count > 0) TakeScreenshots(sample);

            long frameDuration = _fpsNum == 0 ? 166_667 : 10_000_000L * _fpsDen / _fpsNum;

            // Two writers cannot share one sample: each stamps its own time on it, and a sink
            // writer may still be reading that time after WriteSample returns. So when both
            // are running the replay gets a clone - buffer references only, no pixels copied.
            // With only one of them running there is nothing to collide with, and the clone
            // is skipped: it is three COM calls and an allocation on the per-frame path.
            // With frame generation on, the render thread writes the generated stream instead.
            if (_replay.IsRunning && !_replayFg)
            {
                bool contested = IsRecording && !_recorderFg;
                IMFSample? clone = null;
                try
                {
                    if (contested) clone = MfHelpers.CloneSample(sample);
                    _replay.WriteVideo(clone ?? sample, _clock.Elapsed.Ticks, frameDuration);
                }
                catch (Exception ex) { Failed?.Invoke(this, Tr("Instant replay: {0}", ex.Message)); }
                finally { MfHelpers.Release(clone); }
            }

            string? writeError = null;
            lock (_recordLock)
            {
                if (_recorder is { IsRecording: true } recorder && !_recorderFg)
                {
                    try { recorder.WriteVideo(sample, _clock.Elapsed.Ticks, frameDuration); }
                    catch (Exception ex) { writeError = ex.Message; }
                }
            }
            // A failed write does not get better by retrying every frame - a full disk, a
            // pulled USB drive. Close what has been written so far so it stays playable.
            if (writeError is not null) EndRecordingUnasked(Tr("Recording stopped: {0}", writeError), isError: true);

            // Ownership moves to the render thread here, so this thread must not release it
            // and must go straight back to reading. Never blocking on the display is the
            // whole point: a stalled reader means frames pile up in the driver.
            HandOff(sample, _frameWidth, _frameHeight);
            sample = null;
            _fpsWindowFrames++;
            _trace?.AddCapture(_clock.Elapsed.Ticks);
        }
        catch (MfException ex)
        {
            Failed?.Invoke(this, ex.Message);
            StopCore();
            StreamLost?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            long dropped = Interlocked.Increment(ref _framesDropped);
            if (dropped % 60 == 1) Failed?.Invoke(this, ex.Message);
        }
        finally
        {
            MfHelpers.Release(sample);
        }
    }

    private void HandOff(IMFSample sample, int width, int height)
    {
        PendingFrame? displaced;
        var frame = new PendingFrame
        {
            Sample = sample,
            Width = width,
            Height = height,
            ArrivalTicks = _clock.Elapsed.Ticks,
            Generation = _presenterGeneration,
        };
        if (_fgActive)
        {
            // Frame generation needs every frame, in order. A few frames of slack absorb a
            // slow generation; beyond that the oldest goes, as the newest-only slot would.
            _fgFrames.Enqueue(frame);
            while (_fgFrames.Count > 4 && _fgFrames.TryDequeue(out var old))
            {
                MfHelpers.Release(old.Sample);
                Interlocked.Increment(ref _framesDropped);
            }
            _frameReady.Set();
            return;
        }
        lock (_slotLock)
        {
            displaced = _pending;
            _pending = frame;
        }
        if (displaced is not null)
        {
            // The render thread never got to it - that is a dropped frame, by design.
            MfHelpers.Release(displaced.Sample);
            Interlocked.Increment(ref _framesDropped);
        }
        _frameReady.Set();
    }

    private PendingFrame? TakePending()
    {
        lock (_slotLock)
        {
            var frame = _pending;
            _pending = null;
            return frame;
        }
    }

    private void DiscardPending()
    {
        var frame = TakePending();
        if (frame is not null) MfHelpers.Release(frame.Sample);
    }

    /// <summary>
    /// Draws and presents, on its own thread. Separating this from capture is what stops the
    /// vsync wait from delaying the next ReadSample - with them on one thread, every refresh
    /// spent waiting was a refresh the card spent queueing frames we would then show late.
    /// </summary>
    private void RenderThreadMain()
    {
        while (_alive)
        {
            if (!_streaming)
            {
                if (_fgKey.Length > 0) StopFrameGen();
                _frameReady.WaitOne(50);
                continue;
            }

            UpdateFrameGen();
            if (_fgActive)
            {
                FrameGenStep();
                continue;
            }
            // A frame the capture thread queued just as frame generation went off.
            while (_fgFrames.TryDequeue(out var stray)) MfHelpers.Release(stray.Sample);

            // 1. Get something to show BEFORE waiting on the display. Waiting first and then
            //    finding nothing to draw costs a whole refresh, because the next attempt has
            //    to wait for the following vblank - which halves the rate we present at
            //    whenever capture and display drift out of phase.
            var frame = TakePending();
            if (frame is null)
            {
                _frameReady.WaitOne(20);
                continue;
            }

            // 2. Block until the display can accept a frame - ALWAYS, not only with vsync on.
            //    The frame-latency object is a semaphore that each Present consumes, so
            //    presenting without waiting unbalances it permanently: the queue stays full
            //    and the block moves inside Present, where it costs a refresh of delay
            //    because the frame is then chosen before the block instead of after it.
            //    With vsync off the wait costs nothing, because tearing presents retire at once.
            //    Held under the lock so a GPU switch cannot dispose the presenter mid-wait.
            long waitStart = _clock.Elapsed.Ticks;
            lock (_presenterLock) _presenter?.WaitForDisplay();
            double frameWaitMs = (_clock.Elapsed.Ticks - waitStart) / 10_000.0;
            _waitMsAvg = _waitMsAvg == 0 ? frameWaitMs : _waitMsAvg * 0.9 + frameWaitMs * 0.1;

            // 3. A newer frame may have landed while we waited. Show that one instead:
            //    the frame we were holding is already stale by a refresh.
            var newer = TakePending();
            if (newer is not null)
            {
                MfHelpers.Release(frame.Sample);
                Interlocked.Increment(ref _framesDropped);
                frame = newer;
            }

            try
            {
                // A frame captured before a GPU switch is a surface on the old device.
                if (frame.Generation != _presenterGeneration) continue;

                long t0 = _clock.Elapsed.Ticks;
                lock (_presenterLock) _presenter?.Present(frame.Sample, frame.Width, frame.Height);
                long done = _clock.Elapsed.Ticks;
                double ms = (done - t0) / 10_000.0;
                _presentMsAvg = _presentMsAvg == 0 ? ms : _presentMsAvg * 0.9 + ms * 0.1;
                double lag = (done - frame.ArrivalTicks) / 10_000.0;
                _pipelineMsAvg = _pipelineMsAvg == 0 ? lag : _pipelineMsAvg * 0.9 + lag * 0.1;
                Interlocked.Increment(ref _presentWindowFrames);
                _trace?.AddPresent(done, frameWaitMs, ms, lag, _presenter?.QueuedFrames ?? 0);
            }
            catch (Exception ex)
            {
                Failed?.Invoke(this, Tr("Display: {0}", ex.Message));
            }
            finally
            {
                MfHelpers.Release(frame.Sample);
            }
        }
        DiscardPending();
        StopFrameGen();
    }

    // ---- frame generation, render thread -----------------------------------------------

    /// <summary>
    /// Matches the pipeline to what is asked for: tears it down when the settings, the input
    /// or the GPU change, builds the new one on the pool (loading a model takes seconds, and
    /// the preview keeps running meanwhile), and takes it live once built.
    /// </summary>
    private void UpdateFrameGen()
    {
        var wanted = _frameGenWanted;
        var presenter = _presenter;
        int w = _frameWidth, h = _frameHeight;
        double fps = _fpsDen == 0 || _fpsNum == 0 ? 60 : (double)_fpsNum / _fpsDen;
        var method = wanted.Method;
        int multiplier = FrameGenCatalog.Multiplier(method, fps, presenter?.DisplayRefreshHz ?? 0, wanted.Multiplier);
        string key = wanted.Enabled && presenter is not null && w > 0 && h > 0
            ? $"{_presenterGeneration}|{w}x{h}|{fps:F3}|{multiplier}|{method}"
            : "";

        if (key == _fgKey)
        {
            if (_fgBuild is not { IsCompleted: true } build) return;
            _fgBuild = null;
            if (!build.IsCompletedSuccessfully)
            {
                string reason = build.Exception?.GetBaseException().Message ?? "cancelled";
                Failed?.Invoke(this, Tr("Frame generation could not start: {0}", reason));
                return;
            }
            var pipeline = build.Result;
            lock (_presenterLock)
            {
                if (!ReferenceEquals(pipeline.Presenter, _presenter)) { pipeline.Dispose(); return; }
                _fg = pipeline;
            }
            _fgMultiplier = pipeline.Multiplier;
            _fgWarned = false;
            _fgDisplayToken = false;
            DiscardPending();
            _fgActive = true;
            Post(OnFrameGenModeChanged);
            Status?.Invoke(this, Tr("Frame generation on: {0} {1}X", pipeline.Name, pipeline.Multiplier));
            return;
        }

        StopFrameGen();
        _fgKey = key;
        if (key.Length == 0) return;
        _fgBuild = Task.Run(() =>
        {
            var bridge = new D3D12Bridge(presenter!.Device, presenter.Context, presenter.AdapterLuid);
            IFrameGenerator generator;
            try { generator = FrameGenCatalog.Create(method, bridge, w, h, multiplier); }
            catch { bridge.Dispose(); throw; }
            try { return new FrameGenPipeline(presenter, generator, w, h, multiplier, fps); }
            catch { generator.Dispose(); throw; }
        });
    }

    /// <summary>Takes the pipeline down (and any build in progress). Render thread only.</summary>
    private void StopFrameGen()
    {
        bool wasActive = _fgActive;
        _fgActive = false;
        _fgMultiplier = 1;
        _fgKey = "";
        FrameGenPipeline? old;
        lock (_presenterLock)
        {
            old = _fg;
            _fg = null;
        }
        // Releasing the model waits for the GPU and frees its memory: a few hundred ms the
        // preview would otherwise spend frozen. Nothing else refers to the pipeline now.
        if (old is not null) _ = Task.Run(old.Dispose);
        while (_fgFrames.TryDequeue(out var frame)) MfHelpers.Release(frame.Sample);
        CancelFrameGenBuild();
        if (wasActive) Post(OnFrameGenModeChanged);
    }

    private void CancelFrameGenBuild()
    {
        if (_fgBuild is not { } build) return;
        _fgBuild = null;
        _ = build.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); }, TaskScheduler.Default);
    }

    /// <summary>
    /// Capture thread. When frame generation went on or off, or the rate it records at changed,
    /// the take and the replay buffer are written at a new rate: the take carries on in a new
    /// file, the buffer starts over.
    /// </summary>
    private void OnFrameGenModeChanged()
    {
        bool fg = _fgActive;
        uint fps = EncodeFormat(fg).FpsNum;
        if (IsRecording && (_recorderFg != fg || _recorderFps != fps))
        {
            string message = _recorderFg == fg ? "The recording frame rate changed, recording continues in {0}"
                : fg ? "Frame generation on, recording continues in {0}" : "Frame generation off, recording continues in {0}";
            ContinueRecordingInNewFile(
                next => Tr(message, Path.GetFileName(next)),
                ex => Tr("Recording stopped: frame generation changed and a new file could not be started ({0})", ex.Message));
        }
        if (_replay.IsRunning && (_replayFg != fg || _replayFps != fps))
        {
            _replay.Stop();
            Status?.Invoke(this, Tr("Instant replay buffer cleared: frame generation changed the frame rate."));
        }
        ApplyReplayState();
    }

    /// <summary>
    /// One turn of the render loop with frame generation on. It sleeps on a captured frame, a
    /// finished generation and a free display slot at once: a frame that comes in while the
    /// display is busy is decoded and checked straight away, so the pair it closes starts
    /// generating then, not after the next vblank.
    /// </summary>
    private void FrameGenStep()
    {
        var fg = _fg;
        if (fg is null) return;

        var toWrite = new List<(IMFSample Sample, long Time, long Duration)>();
        bool shown = false;
        long? due = null;
        WaitHandle? display = null;
        try
        {
            lock (_presenterLock)
            {
                var presenter = _presenter;
                if (presenter is null || !ReferenceEquals(fg.Presenter, presenter)) return;

                while (_fgFrames.TryDequeue(out var frame))
                {
                    try
                    {
                        if (frame.Generation == _presenterGeneration && !fg.Push(frame.Sample, frame.ArrivalTicks, _clock.Elapsed.Ticks))
                            Interlocked.Increment(ref _framesDropped);
                    }
                    finally { MfHelpers.Release(frame.Sample); }
                }

                // Hold a display slot first, then pick the frame: the pick is then as fresh as it can be.
                if (!_fgDisplayToken)
                {
                    display = DisplayWait(presenter);
                    if (display is null || display.WaitOne(0)) TookDisplaySlot();
                }

                bool encoding = (_recorderFg && IsRecording) || (_replayFg && _replay.IsRunning);
                fg.Encoding = encoding;
                fg.EncodeMultiplier = EncodeMultiplier();
                if (encoding)
                {
                    var colour = new VideoShaders.Colour(_recordSettings.FullRangeSource,
                        VideoShaders.Resolve(_picture, _frameHeight, false, false).Bt709);
                    fg.DrainEncode((frame, time, duration) =>
                        toWrite.Add((presenter.CreateNv12Sample(frame, colour), time, duration)));
                }

                long now = _clock.Elapsed.Ticks;
                if (_fgDisplayToken)
                {
                    var next = fg.NextForDisplay(now, _slotAt, (long)(presenter.RefreshPeriodMs * 10_000));
                    if (next is not null)
                    {
                        presenter.Show(next);
                        long done = _clock.Elapsed.Ticks;
                        double ms = (done - now) / 10_000.0;
                        _presentMsAvg = _presentMsAvg == 0 ? ms : _presentMsAvg * 0.9 + ms * 0.1;
                        _pipelineMsAvg = fg.DelayMs;
                        Interlocked.Increment(ref _presentWindowFrames);
                        _trace?.AddPresent(done, _waitMsAvg, ms, fg.DelayMs, presenter.QueuedFrames);
                        _fgDisplayToken = false;
                        _slotWantedAt = done;
                        shown = true;
                    }
                }
                else fg.Poll();
                // Nothing to show without a slot: only the repeat checks have a time to keep.
                due = _fgDisplayToken ? Earliest(fg.NextShowDue(now, _slotAt, (long)(presenter.RefreshPeriodMs * 10_000)), fg.NextCheckDue) : fg.NextCheckDue;
            }
        }
        catch (Exception ex)
        {
            Failed?.Invoke(this, Tr("Display: {0}", ex.Message));
        }
        finally
        {
            foreach (var (sample, time, duration) in toWrite) WriteGenerated(sample, time, duration);
        }

        if (shown) return;   // straight back: the next slot is waited on with the rest
        long wait = 200_000;
        if (due is not null)
        {
            // A repeat check the GPU has not answered yet is looked at again every half millisecond.
            wait = Math.Clamp(due.Value - _clock.Elapsed.Ticks, 5_000, 200_000);
        }
        WaitHandle[] wake = display is not null && !_fgDisplayToken
            ? [display, _frameReady, fg.Completed]
            : [_frameReady, fg.Completed];
        if (_preciseWait.Wait(wake, wait) == 0 && wake.Length == 3) TookDisplaySlot();
        else if (!_fgDisplayToken && _clock.Elapsed.Ticks - _slotWantedAt > 1_000_000)
        {
            // No slot for 100 ms: the swap chain may have been rebuilt under a reused handle.
            _displayWaitVersion = -1;
        }
    }

    /// <summary>
    /// What the multiplier gives here, in words: the screen shows at most its refresh rate, so on a
    /// 60 Hz screen a 30 fps game gains nothing past 2X. Counts new pictures, not the signal's
    /// frames: a 30 fps game in a 60 Hz signal repeats every other one.
    /// </summary>
    private string FrameGenRates(FrameGenPipeline fg, int repeatsPerSecond)
    {
        double fps = _fpsDen == 0 ? 0 : (double)_fpsNum / _fpsDen;
        double pictures = Math.Max(1, fps - repeatsPerSecond);
        double hz = _presenter?.DisplayRefreshHz ?? 0;
        if (hz <= 0) hz = 60;
        double shown = Math.Min(pictures * fg.Multiplier, hz);
        string line = Tr("{0:0} new pictures/s, {1:0} FPS on screen ({2:0} Hz), recordings at {3:0} FPS.",
                         pictures, shown, hz, fps * EncodeMultiplier());
        int useful = Math.Max(2, (int)Math.Floor(hz / pictures + 0.05));
        if (fg.Multiplier > useful)
            line += Environment.NewLine + Tr("Your screen shows {0:0} Hz: above {1}X the extra frames are not seen.", hz, useful);
        return line;
    }

    private static long? Earliest(long? a, long? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    /// <summary>The render thread now holds a display slot: it may present one frame.</summary>
    private void TookDisplaySlot()
    {
        long now = _clock.Elapsed.Ticks;
        double waitMs = Math.Max(0, now - _slotWantedAt) / 10_000.0;
        _waitMsAvg = _waitMsAvg == 0 ? waitMs : _waitMsAvg * 0.9 + waitMs * 0.1;
        _fgDisplayToken = true;
        _slotAt = now;
    }

    /// <summary>
    /// The presenter's display wait, duplicated so the render thread can sleep on it next to the
    /// capture and GPU events without the presenter lock. Null when the swap chain has none
    /// (presenting then paces itself). Presenter lock held.
    /// </summary>
    private WaitHandle? DisplayWait(Presenter presenter)
    {
        if (!ReferenceEquals(presenter, _displayWaitOwner) || presenter.DisplayWaitVersion != _displayWaitVersion)
        {
            _displayWait?.Dispose();
            _displayWait = presenter.DuplicateDisplayWait();
            _displayWaitOwner = presenter;
            _displayWaitVersion = presenter.DisplayWaitVersion;
        }
        return _displayWait;
    }

    /// <summary>Render thread: one frame of the generated stream to the take and the replay buffer.</summary>
    private void WriteGenerated(IMFSample sample, long time, long duration)
    {
        try
        {
            if (_replayFg && _replay.IsRunning)
            {
                bool contested = _recorderFg && IsRecording;
                IMFSample? clone = null;
                try
                {
                    if (contested) clone = MfHelpers.CloneSample(sample);
                    _replay.WriteVideo(clone ?? sample, time, duration);
                }
                catch (Exception ex) { Failed?.Invoke(this, Tr("Instant replay: {0}", ex.Message)); }
                finally { MfHelpers.Release(clone); }
            }

            string? writeError = null;
            lock (_recordLock)
            {
                if (_recorder is { IsRecording: true } recorder && _recorderFg)
                {
                    try { recorder.WriteVideo(sample, time, duration); }
                    catch (Exception ex) { writeError = ex.Message; }
                }
            }
            if (writeError is not null) EndRecordingUnasked(Tr("Recording stopped: {0}", writeError), isError: true);
        }
        finally { MfHelpers.Release(sample); }
    }

    private void ApplyFormatChange()
    {
        var current = _source?.GetCurrentOutput();
        if (current is null) return;
        var (subtype, w, h, num, den) = current.Value;
        bool sameFrames = w == _frameWidth && h == _frameHeight && subtype == _outputSubtype;
        bool sameRate = (ulong)num * _fpsDen == (ulong)_fpsNum * den;
        if (sameFrames && sameRate) return;

        _frameWidth = w;
        _frameHeight = h;
        _fpsNum = num;
        _fpsDen = den;
        _outputSubtype = subtype;
        if (_presenter is not null) _presenter.SoftwareStrideHint = _source?.DefaultStride ?? 0;
        Status?.Invoke(this, Tr("Input changed to {0} @ {1} Hz", $"{w}x{h}", ((double)num / den).ToString("0.##")));
        SourceFormatChanged?.Invoke(this, EventArgs.Empty);

        // One file cannot change resolution midway, so the take carries on in a new file
        // rather than just stopping - a console switching mode (docking a Switch, a game
        // going to 4K) used to end the recording while the UI still showed it running.
        if (IsRecording)
            ContinueRecordingInNewFile(
                next => Tr("Input changed to {0}, recording continues in {1}", $"{w}x{h}", Path.GetFileName(next)),
                ex => Tr("Recording stopped: the input changed and a new file could not be started ({0})", ex.Message));

        // Segments of two different sizes cannot be joined, so the buffer starts over.
        if (_replay.IsRunning)
        {
            _replay.Stop();
            Status?.Invoke(this, Tr("Instant replay buffer cleared: the input resolution changed."));
        }
        ApplyReplayState();
    }

    /// <summary>Capture thread. Finalises the take and carries on in the next part file.</summary>
    private void ContinueRecordingInNewFile(Func<string, string> message, Func<Exception, string> failure)
    {
        string? finished = RecordingPath;
        _ = DetachAndFinish();
        try
        {
            string next = NextPartPath();
            StartRecorderCore(next);
            RecordingChanged?.Invoke(this, new RecordingChangedEventArgs
            {
                Recording = true,
                Path = next,
                FinishedPath = finished,
                Message = message(next),
            });
        }
        catch (Exception ex)
        {
            RecordingChanged?.Invoke(this, new RecordingChangedEventArgs
            {
                Recording = false,
                FinishedPath = finished,
                Message = failure(ex),
                IsError = true,
            });
        }
    }

    /// <summary>
    /// What the encoders are fed: the card's own frames, or with frame generation NV12 made
    /// on the GPU at the generated rate.
    /// </summary>
    private (Guid Subtype, uint FpsNum) EncodeFormat(bool frameGen) =>
        frameGen ? (Mf.MFVideoFormat_NV12, _fpsNum * (uint)EncodeMultiplier()) : (_outputSubtype, _fpsNum);

    /// <summary>
    /// Frames recorded per source frame with frame generation on: every one, or as many as fit
    /// under the recording cap. A divisor of the multiplier, so every recorded frame is one the
    /// timeline really has: 30 fps at 4X under a 60 cap records 60 fps, a 60 fps source records 60.
    /// </summary>
    private int EncodeMultiplier()
    {
        int multiplier = Math.Max(1, _fgMultiplier);
        int cap = _recordSettings.FrameGenMaxFps;
        if (cap <= 0 || _fpsNum == 0 || _fpsDen == 0) return multiplier;
        double fps = (double)_fpsNum / _fpsDen;
        // 0.01 of slack: 59.94 and 29.97 fps sources count as 60 and 30.
        int fit = Math.Clamp((int)Math.Floor(cap / fps + 0.01), 1, multiplier);
        while (multiplier % fit != 0) fit--;
        return fit;
    }

    private string NextPartPath()
    {
        _recordPart++;
        string basePath = _recordBasePath ?? Path.Combine(_recordSettings.OutputFolder, "Capture.mp4");
        string dir = Path.GetDirectoryName(basePath) ?? "";
        string name = Path.GetFileNameWithoutExtension(basePath);
        return Path.Combine(dir, $"{name}_part{_recordPart}{Path.GetExtension(basePath)}");
    }

    private void OpenSource(VideoDeviceInfo device)
    {
        StopCore();
        _source?.Dispose();
        _source = null;
        _softwareFallback = false;

        try
        {
            _source = VideoSource.Open(device, _presenter?.DeviceManager);
        }
        catch (MfException)
        {
            // Some drivers refuse the D3D path outright; system memory still works.
            _source = VideoSource.Open(device, null);
            _softwareFallback = true;
        }
        _device = device;
    }

    private void StartCore(VideoDeviceInfo device, VideoFormat format)
    {
        if (_source is null || !ReferenceEquals(_device, device))
            OpenSource(device);

        Guid preferred = _softwareFallback ? Mf.MFVideoFormat_RGB32 : Mf.MFVideoFormat_NV12;
        try
        {
            _source!.SetFormat(format, preferred);
        }
        catch (MfException) when (!_softwareFallback)
        {
            // Retry the whole device without GPU surfaces before giving up on the format.
            _source?.Dispose();
            _source = VideoSource.Open(device, null);
            _softwareFallback = true;
            _source.SetFormat(format, Mf.MFVideoFormat_RGB32);
            Status?.Invoke(this, Tr("GPU path unavailable for this format, using the software path."));
        }

        _formatInUse = format;
        _frameWidth = format.Width;
        _frameHeight = format.Height;
        _fpsNum = format.FpsNumerator;
        _fpsDen = format.FpsDenominator;
        _outputSubtype = _source.OutputSubtype;

        var current = _source.GetCurrentOutput();
        if (current is not null)
        {
            _frameWidth = current.Value.Width;
            _frameHeight = current.Value.Height;
            _outputSubtype = current.Value.Subtype;
        }
        if (_presenter is not null) _presenter.SoftwareStrideHint = _source.DefaultStride;

        Interlocked.Exchange(ref _framesDropped, 0);
        _fpsWindowFrames = 0;
        _fpsWindowStart = _clock.ElapsedMilliseconds;
        _lastFrameTicks = _clock.Elapsed.Ticks;
        _streaming = true;
        ApplyReplayState();
        Status?.Invoke(this, Tr("Preview on: {0}", $"{_frameWidth}x{_frameHeight} {Mf.DescribeSubtype(_outputSubtype)}") +
                             (_softwareFallback ? " (" + Tr("software") + ")" : " (GPU)"));
        if (_presenter is { CrossAdapter: true } crossed)
            Status?.Invoke(this, Tr("This screen is plugged into {0}, not the graphics card drawing the preview, so Windows has to copy every frame across: about 30 ms of extra delay with frame generation. Choose {0} under Capture > Source.", crossed.DisplayAdapterName));
    }

    private void StopCore()
    {
        if (!_streaming) return;
        _streaming = false;
        DiscardPending();
        lock (_presenterLock) _presenter?.ReleaseSurfaces();
        _replay.Stop();
        EndRecordingUnasked(Tr("Recording stopped: the preview stopped."), isError: false);
        _source?.Flush();
        foreach (var (_, completion) in _screenshots)
            completion.TrySetException(new InvalidOperationException(Tr("The preview stopped.")));
        _screenshots.Clear();
    }

    private void TakeScreenshots(IMFSample sample)
    {
        var requests = _screenshots.ToArray();
        _screenshots.Clear();
        int width = _frameWidth, height = _frameHeight;
        byte[] pixels;
        int stride;
        try
        {
            if (_presenter is null) throw new InvalidOperationException(Tr("The renderer is not ready."));
            lock (_presenterLock) (pixels, stride) = _presenter.ReadFrameBgra(sample, width, height);
        }
        catch (Exception ex)
        {
            foreach (var (_, completion) in requests) completion.TrySetException(ex);
            Failed?.Invoke(this, Tr("Screenshot failed: {0}", ex.Message));
            return;
        }

        _ = Task.Run(() =>
        {
            foreach (var (path, completion) in requests)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
                    var data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                                               ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                    try
                    {
                        for (int y = 0; y < height; y++)
                            System.Runtime.InteropServices.Marshal.Copy(pixels, y * stride, data.Scan0 + y * data.Stride, stride);
                    }
                    finally { bitmap.UnlockBits(data); }
                    bitmap.Save(path, ImageFormat.Png);
                    completion.TrySetResult(path);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                    Failed?.Invoke(this, Tr("Screenshot failed: {0}", ex.Message));
                }
            }
        });
    }

    private void OnAudioData(object? sender, AudioDataEventArgs e)
    {
        if (_replay.IsRunning)
        {
            try { _replay.WriteAudio(e.Buffer, e.Count, e.Format, _clock.Elapsed.Ticks, e.MicBuffer); }
            catch (Exception ex) { Failed?.Invoke(this, Tr("Instant replay: {0}", ex.Message)); }
        }

        if (!IsRecording) return;
        lock (_recordLock)
        {
            if (_recorder is not { IsRecording: true } recorder) return;
            try { recorder.WriteAudio(e.Buffer, e.Count, e.Format, _clock.Elapsed.Ticks, e.MicBuffer); }
            catch (Exception ex) { Failed?.Invoke(this, Tr("Audio write failed: {0}", ex.Message)); }
        }
    }

    /// <summary>Every couple of seconds while recording: stop cleanly before the disk fills.</summary>
    private void CheckDisk(long nowMs)
    {
        var path = RecordingPath;
        if (path is null) { _freeDiskBytes = -1; return; }
        if (nowMs - _lastDiskCheck < 2000) return;
        _lastDiskCheck = nowMs;
        _freeDiskBytes = FreeBytes(path);
        if (_freeDiskBytes >= 0 && _freeDiskBytes < MinFreeBytes)
            EndRecordingUnasked(Tr("Recording stopped: the drive is almost full."), isError: true);
    }

    private static long FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is null ? -1 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }

    private void PublishStats()
    {
        long now = _clock.ElapsedMilliseconds;
        long window = now - _fpsWindowStart;
        if (window >= 500)
        {
            _measuredFps = _fpsWindowFrames * 1000.0 / window;
            _measuredPresentFps = Interlocked.Exchange(ref _presentWindowFrames, 0) * 1000.0 / window;
            _fpsWindowFrames = 0;
            _fpsWindowStart = now;
        }

        string frameGen = "";
        if (_fgActive && _fg is { } fg)
        {
            int generated = Interlocked.Exchange(ref fg.PairsGenerated, 0);
            int skipped = Interlocked.Exchange(ref fg.PairsSkipped, 0);
            int repeats = Interlocked.Exchange(ref fg.Repeats, 0);
            frameGen = $"{fg.Name} {fg.Multiplier}X: {generated * 2} pairs/s, {skipped * 2} skipped, {repeats * 2} repeats/s, GPU {fg.LoadMs:0} ms, delay {fg.DelayMs:0} ms";
            _trace?.AddFrameGen(_clock.Elapsed.Ticks, fg.Name, fg.Multiplier, generated, skipped, repeats,
                                fg.LoadMs, fg.DelayMs, fg.Overloaded, Volatile.Read(ref fg.CatchUps));
            if (fg.Overloaded) frameGen = Tr("{0} {1}X paused: the graphics card needs {2:0} ms per frame, the source gives {3:0} ms. Real frames shown without delay.", fg.Name, fg.Multiplier, fg.LoadMs, fg.PairMs);
            else frameGen += Environment.NewLine + FrameGenRates(fg, repeats * 2);
            // Once per start: the graphics card is too slow for this frame rate.
            if (!_fgWarned && fg.Overloaded)
            {
                _fgWarned = true;
                Status?.Invoke(this, Tr("{0} cannot keep up with this frame rate on {1}. Frame generation pauses, and resumes by itself if the game runs at a lower frame rate.",
                                        fg.Name, _presenter?.AdapterName ?? ""));
            }
        }

        long recordingBytes = 0;
        if (RecordingPath is { } path)
        {
            try { recordingBytes = new FileInfo(path).Length; } catch { }
        }

        Stats?.Invoke(this, new EngineStats
        {
            CaptureFps = _measuredFps,
            PresentFps = _measuredPresentFps,
            PresentMs = _presentMsAvg,
            VSyncWaitMs = _waitMsAvg,
            PipelineMs = _pipelineMsAvg,
            VSyncOn = _vsync,
            DisplayRefreshHz = _presenter?.DisplayRefreshHz ?? 0,
            QueuedFrames = _presenter?.QueuedFrames ?? 0,
            FramesDropped = Interlocked.Read(ref _framesDropped),
            Width = _frameWidth,
            Height = _frameHeight,
            Format = _outputSubtype == Guid.Empty ? "" : Mf.DescribeSubtype(_outputSubtype),
            Gpu = !_softwareFallback,
            AudioBufferedMs = Audio.BufferedMs,
            AudioPeak = Audio.PeakLevel,
            RecordingElapsed = IsRecording
                ? TimeSpan.FromTicks(_clock.Elapsed.Ticks - _recordStartTicks)
                : TimeSpan.Zero,
            RecordingBytes = recordingBytes,
            FreeDiskBytes = _freeDiskBytes,
            RecordingEncoder = IsRecording ? _recordingEncoder : "",
            ReplayArmed = _replay.IsRunning,
            ReplayBufferedSeconds = Math.Min(_replay.BufferedSeconds, _replayBufferSeconds),
            ReplayError = _replayError ?? _replay.LastError,
            SecondsSinceFrame = _streaming ? (_clock.Elapsed.Ticks - _lastFrameTicks) / 10_000_000.0 : 0,
            FrameGen = frameGen,
        });
    }

    // ---- plumbing ----------------------------------------------------------------------

    private void Post(Action action)
    {
        _commands.Enqueue(action);
        _wake.Set();
    }

    private Task<T> Invoke<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { tcs.TrySetResult(func()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        Audio.Dispose();
        _alive = false;
        _wake.Set();
        _frameReady.Set();
        bool renderStopped = _renderThread?.Join(2000) ?? true;
        bool captureStopped = _thread?.Join(5000) ?? true;
        _renderThread = null;
        _thread = null;

        // A take stopped a moment before closing is still being finalised on the pool, and
        // the pool's threads die with the process - which would leave that file unplayable.
        Task[] pending;
        lock (_finalizing) pending = _finalizing.Where(t => !t.IsCompleted).ToArray();
        if (pending.Length > 0) Task.WaitAll(pending, TimeSpan.FromSeconds(15));

        // Only release the wait handles once nothing can still be waiting on them. A thread
        // that missed its deadline would otherwise fault on a disposed handle.
        if (renderStopped && captureStopped)
        {
            _wake.Dispose();
            _frameReady.Dispose();
            _preciseWait.Dispose();
            _displayWait?.Dispose();
        }
    }
}
