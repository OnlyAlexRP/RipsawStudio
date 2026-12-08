using System.Diagnostics;
using System.Runtime.InteropServices;
using RipsawStudio.Interop;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RipsawStudio.Render.FrameGen;

/// <summary>
/// Frame generation for the live stream: decodes every captured frame, has the generator fill
/// in the frames between each pair, and lines everything up on one timeline that the preview
/// and the encoder both read. Render thread only, under the presenter lock.
///
/// Timing. Real frame n arrives at a(n). The k-th of the m-1 frames between n-1 and n belongs
/// at a(n-1) + k*(a(n) - a(n-1))/m, the real frame at a(n). Everything is shown a delay D after
/// its time, with D just long enough for the generated frames to be ready when due:
/// D = (1 - 1/m) * pair interval + time from arrival to the pair being done + margin. D only
/// ever drifts slowly: a jump would freeze or skip the picture for as long as the jump.
/// a(n) is the arrival as the source's own clock tells it, which is steadier than the moment the
/// USB stack hands the frame over.
///
/// Nothing here waits on the GPU. Repeat detection reads its answer back a frame or so later,
/// and generation reports its end through an event the render thread wakes on.
///
/// When the GPU takes longer for a pair than the source takes to deliver one, generation stops
/// and real frames go straight through with no added delay. Generating one pair in three looked
/// worse than none: motion went smooth, rough, rough.
/// </summary>
internal sealed class FrameGenPipeline : IDisposable
{
    private readonly Presenter _presenter;
    private readonly IFrameGenerator _generator;
    private readonly int _width, _height, _multiplier;
    private readonly long _sourceInterval;
    private readonly double _sourceFps;

    /// <summary>One picture on the timeline, real or generated.</summary>
    private sealed class Output
    {
        public required VideoFrame Frame { get; init; }
        /// <summary>Stopwatch ticks of the moment it represents (capture clock).</summary>
        public required long Time { get; init; }
        /// <summary>Generator ticket; 0 for a frame that is ready as soon as it is queued.</summary>
        public ulong Ticket { get; init; }
        /// <summary>The screen has already waited for it once (it was due before it was done).</summary>
        public bool Waited;
    }

    private readonly Queue<Output> _display = new();
    private readonly Queue<Output> _encode = new();
    private Output? _shown;
    private bool _encoding;

    // Frames go back to the pool once nothing refers to them: the timeline queues, the last
    // real frame (the next pair's start), the repeat check and a generation still using them.
    private readonly Stack<VideoFrame> _free = new();
    private readonly Dictionary<VideoFrame, int> _refs = new();
    private int _allocated;
    // The generator keeps a view of every frame it has seen; 24 frames cover the deepest
    // timeline (3X: two pairs in flight plus the display and encode backlog) with room spare.
    private const int MaxFrames = 24;

    private VideoFrame? _last;
    private long _lastTime = -1;
    // Newest captured frame whose repeat check is settled (see DrainEncode).
    private long _settled = long.MinValue / 2;

    // The encoders get a constant rate (editors handle variable frame rates badly): a grid of
    // _encodeMultiplier frames per source frame, each slot filled with the timeline frame nearest it.
    private int _encodeMultiplier;
    private Output? _held;
    private long _gridStart = long.MinValue, _gridCount;

    /// <summary>A generation in flight; <see cref="DoneAt"/> is stamped from a pool thread.</summary>
    private sealed class Job(ulong ticket, long submitted, double leadMs, VideoFrame[] held) : IDisposable
    {
        public readonly ulong Ticket = ticket;
        public readonly long Submitted = submitted;   // Stopwatch timestamp
        /// <summary>From the closing frame's arrival to the submission (hand-over and repeat check).</summary>
        public readonly double LeadMs = leadMs;
        public readonly VideoFrame[] Held = held;
        public readonly ManualResetEvent Event = new(false);
        public RegisteredWaitHandle? Registration;
        public long DoneAt;

        public void Dispose()
        {
            Registration?.Unregister(null);
            Event.Dispose();
        }
    }
    private readonly List<Job> _jobs = new();
    private readonly AutoResetEvent _completed = new(false);

    // Repeat detection: each captured frame is compared with the one captured before it (a
    // repeat of a repeat is still the same picture), into a ring of staging textures read back
    // once the GPU is done with them.
    private sealed record Check(VideoFrame Frame, long Time, int Slot, long Pushed, double LagMs, ulong Fence);
    private readonly Queue<Check> _checks = new();
    private VideoFrame? _previousCapture;
    private readonly ID3D11Texture2D _diffTarget;
    private readonly ID3D11RenderTargetView _diffRtv;
    private readonly ID3D11Texture2D[] _diffStaging = new ID3D11Texture2D[4];
    private int _nextStaging;
    private readonly byte[] _diffRow;
    // Rings the render thread (through _completed) the moment the GPU has a check's answer,
    // where polling for it cost up to 2 ms a frame. Null where Direct3D 11.4 fences are missing.
    private readonly ID3D11Fence? _checkFence;
    private readonly ID3D11DeviceContext4? _checkContext;
    private ulong _checkValue;

    // Last 16 pairs: GPU time per pair (how loaded the card is, median in _generationP50). Last
    // 64 pairs (two seconds at 30 fps): from the frame's arrival to the pair being done, what
    // the delay must cover (p95 in _generationMs).
    private readonly Queue<double> _generationSamples = new();
    private readonly Queue<double> _latencySamples = new();
    private const int LatencyWindow = 64;
    private double _generationMs, _generationP50;
    private double _pairMs;         // average interval between distinct source frames
    private double _delayMs;
    // Extra margin learnt from generated frames that missed their refresh on screen.
    private double _lateMs;
    // Source clock (100 ns) to capture clock over the last 32 frames, see Steady.
    private readonly long[] _offsets = new long[32];
    private int _offsetCount, _offsetNext;
    private long _lastPts = long.MinValue / 2, _lastArrival, _lastSteady = long.MinValue / 2;
    private bool _overloaded;
    private double _pausedP50;
    private long _lastProbe, _previousDone;
    private int _warmup;

    public string Name => _generator.Name;
    public Presenter Presenter => _presenter;
    public int Multiplier => _multiplier;
    /// <summary>Pairs generated and pairs the GPU had no time for, since the last read.</summary>
    public int PairsGenerated, PairsSkipped, Repeats;
    /// <summary>Frames dropped to get a refresh of delay back (see CatchUp), since the start.</summary>
    public int CatchUps;
    public double DelayMs => _delayMs;
    public double PairMs => _pairMs;
    /// <summary>Median GPU time per pair under load (the last one measured before a pause).</summary>
    public double LoadMs => _overloaded ? _pausedP50 : _generationP50;
    /// <summary>The GPU cannot generate at the source's rate: real frames go straight through.</summary>
    public bool Overloaded => _overloaded;
    /// <summary>Set when a generation finishes, so the render thread can wake for it.</summary>
    public WaitHandle Completed => _completed;

    public FrameGenPipeline(Presenter presenter, IFrameGenerator generator,
                            int width, int height, int multiplier, double sourceFps)
    {
        _presenter = presenter;
        _generator = generator;
        _width = width;
        _height = height;
        _multiplier = multiplier;
        _encodeMultiplier = multiplier;
        _sourceFps = Math.Max(1, sourceFps);
        _sourceInterval = (long)(10_000_000 / _sourceFps);
        _pairMs = 1000 / Math.Max(1, sourceFps);

        var device = presenter.Device;
        int dw = (width + 7) / 8, dh = (height + 7) / 8;
        _diffTarget = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)dw, Height = (uint)dh, MipLevels = 1, ArraySize = 1,
            Format = Format.R8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget,
        });
        _diffRtv = device.CreateRenderTargetView(_diffTarget);
        for (int i = 0; i < _diffStaging.Length; i++)
            _diffStaging[i] = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)dw, Height = (uint)dh, MipLevels = 1, ArraySize = 1,
                Format = Format.R8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
            });
        _diffRow = new byte[dw];
        try
        {
            using var device5 = device.QueryInterface<ID3D11Device5>();
            _checkFence = device5.CreateFence<ID3D11Fence>(0, Vortice.Direct3D11.FenceFlags.None);
            _checkContext = presenter.Context.QueryInterface<ID3D11DeviceContext4>();
        }
        catch
        {
            _checkFence?.Dispose();
            _checkFence = null;
        }
    }

    /// <summary>
    /// Whether the encoder reads the timeline. While off, frames leave the timeline as soon as
    /// the preview is done with them.
    /// </summary>
    public bool Encoding
    {
        get => _encoding;
        set
        {
            if (_encoding == value) return;
            _encoding = value;
            if (!value)
            {
                while (_encode.Count > 0) Release(_encode.Dequeue().Frame);
                ResetGrid();
            }
        }
    }

    /// <summary>
    /// Frames the encoders get per source frame, 1 to <see cref="Multiplier"/>: fewer than the
    /// preview shows when recordings are capped (60 fps for editing software).
    /// </summary>
    public int EncodeMultiplier
    {
        get => _encodeMultiplier;
        set
        {
            value = Math.Clamp(value, 1, _multiplier);
            if (_encodeMultiplier == value) return;
            _encodeMultiplier = value;
            ResetGrid();
        }
    }

    private void ResetGrid()
    {
        if (_held is not null) Release(_held.Frame);
        _held = null;
        _gridStart = long.MinValue;
    }

    private VideoFrame? Acquire()
    {
        VideoFrame? frame = null;
        if (_free.Count > 0) frame = _free.Pop();
        else if (_allocated < MaxFrames)
        {
            frame = new VideoFrame(_presenter.Device, _width, _height, shared: true);
            _allocated++;
        }
        if (frame is not null) _refs[frame] = 1;
        return frame;
    }

    private void Retain(VideoFrame frame) => _refs[frame]++;

    private void Release(VideoFrame frame)
    {
        if (--_refs[frame] > 0) return;
        _refs.Remove(frame);
        _free.Push(frame);
    }

    /// <summary>Puts a frame on the timeline; the queues take their own references.</summary>
    private void Enqueue(Output output)
    {
        Retain(output.Frame);
        _display.Enqueue(output);
        if (_encoding)
        {
            Retain(output.Frame);
            _encode.Enqueue(output);
        }
    }

    /// <summary>
    /// Adds one captured frame that arrived at <paramref name="arrival"/> and is handed in at
    /// <paramref name="now"/> (capture clock). Returns false when it could not be used (no free
    /// frame, no picture).
    /// </summary>
    public bool Push(IMFSample sample, long arrival, long now)
    {
        Poll();
        long time = Steady(sample, arrival);
        // From the frame's time on the timeline, not its arrival: whatever made it arrive later
        // than its timestamp says (USB, a decoder sharing the GPU) is delay the timeline must cover.
        double lagMs = Math.Max(0, now - time) / 10_000.0;
        var current = Acquire();
        if (current is null) return false;
        if (!_presenter.Decode(sample, _width, _height, current))
        {
            Release(current);
            return false;
        }

        if (_previousCapture is not null && _checks.Count < _diffStaging.Length)
        {
            int slot = _nextStaging;
            _nextStaging = (_nextStaging + 1) % _diffStaging.Length;
            _presenter.Shaders.Diff(_previousCapture.Srv, current.Srv, _width, _height, _diffRtv);
            _presenter.Context.CopyResource(_diffStaging[slot], _diffTarget);
            if (_checkFence is not null)
            {
                _checkContext!.Signal(_checkFence, ++_checkValue);
                _checkFence.SetEventOnCompletion(_checkValue, _completed.SafeWaitHandle.DangerousGetHandle());
            }
            // Off to the GPU now rather than with the next present: the pair waits on this answer.
            _presenter.Context.Flush();
            Retain(current);
            _checks.Enqueue(new Check(current, time, slot, Stopwatch.GetTimestamp(), lagMs, _checkValue));
        }
        else
        {
            // No answer to wait for: earlier frames still waiting on theirs go first.
            FlushChecks(wait: true);
            AddUnique(current, time, Stopwatch.GetTimestamp(), lagMs);
        }

        if (_previousCapture is not null) Release(_previousCapture);
        _previousCapture = current;   // keeps the reference from Acquire
        Poll();
        return true;
    }

    /// <summary>
    /// The frame's time on the timeline. Arrivals carry the USB hand-over's jitter (about 0.3 ms,
    /// now and then 1.5 ms), enough to move a frame to the neighbouring refresh when the display
    /// runs in step with the source. The source's timestamps are steady, so the timeline uses
    /// them, set against the capture clock by the earliest arrival of the last 32 frames: the
    /// jitter only ever delays, and a window rather than an all-time low follows a source clock
    /// that drifts against the PC's.
    /// </summary>
    private long Steady(IMFSample sample, long arrival)
    {
        long time = arrival;
        if (!MfHelpers.Failed(sample.GetSampleTime(out long pts)))
        {
            long offset = arrival - pts;
            // The source restarted its clock, or its timestamps do not move with the frames (none,
            // or a fixed value): start over from this arrival, which is then the time as it is.
            bool broken = pts <= _lastPts || Math.Abs((pts - _lastPts) - (arrival - _lastArrival)) > 500_000;
            if (_offsetCount > 0 && (broken || Math.Abs(offset - _offsets[(_offsetNext + _offsets.Length - 1) % _offsets.Length]) > 500_000))
                _offsetCount = 0;
            _lastPts = pts;
            _lastArrival = arrival;
            time = pts + LowestOffset(offset);
        }
        // Never backwards, whatever the source does: the timeline is in order.
        time = Math.Max(time, _lastSteady + 1);
        _lastSteady = time;
        return time;
    }

    private long LowestOffset(long offset)
    {
        _offsets[_offsetNext] = offset;
        _offsetNext = (_offsetNext + 1) % _offsets.Length;
        if (_offsetCount < _offsets.Length) _offsetCount++;
        long low = long.MaxValue;
        for (int i = 0; i < _offsetCount; i++)
            low = Math.Min(low, _offsets[(_offsetNext + _offsets.Length - 1 - i) % _offsets.Length]);
        return low;
    }

    /// <summary>
    /// Settles the repeat checks the GPU has answered, oldest first. With <paramref name="wait"/>
    /// every pending one is settled, waiting if it must (only when the checks stop, rare).
    /// </summary>
    private void FlushChecks(bool wait)
    {
        var context = _presenter.Context;
        while (_checks.Count > 0)
        {
            var check = _checks.Peek();
            var staging = _diffStaging[check.Slot];
            // Past its fence the GPU is done with it: a waiting Map returns at once, where a
            // non-waiting one can still be refused for a moment.
            bool answered = _checkFence is not null && _checkFence.CompletedValue >= check.Fence;
            if (_checkFence is not null && !answered && !wait) return;
            var hr = context.Map(staging, 0, Vortice.Direct3D11.MapMode.Read,
                                 wait || answered ? Vortice.Direct3D11.MapFlags.None : Vortice.Direct3D11.MapFlags.DoNotWait, out var map);
            if (hr.Failure) return;   // still drawing: try again on the next turn
            bool repeat = true;
            try
            {
                // Capture cards pass digital repeats through bit for bit; 2 levels allows for a
                // card that dithers.
                const byte threshold = 2;
                int rows = (_height + 7) / 8;
                for (int y = 0; y < rows && repeat; y++)
                {
                    Marshal.Copy(map.DataPointer + y * (int)map.RowPitch, _diffRow, 0, _diffRow.Length);
                    foreach (byte b in _diffRow) if (b > threshold) { repeat = false; break; }
                }
            }
            finally { context.Unmap(staging, 0); }

            _checks.Dequeue();
            _settled = Math.Max(_settled, check.Time);
            if (repeat) Interlocked.Increment(ref Repeats);
            else AddUnique(check.Frame, check.Time, check.Pushed, check.LagMs);
            Release(check.Frame);
        }
    }

    /// <summary>A frame with a new picture: generation for the pair it closes, then onto the timeline.</summary>
    /// <param name="arrival">Its time on the timeline (capture clock).</param>
    /// <param name="pushed">Stopwatch time the frame was handed in: the repeat check may have held it since.</param>
    /// <param name="lagMs">From its arrival to being handed in.</param>
    private void AddUnique(VideoFrame current, long arrival, long pushed, double lagMs)
    {
        Retain(current);
        if (_last is not null)
        {
            long gap = arrival - _lastTime;
            _pairMs = _pairMs * 0.9 + Math.Min(gap / 10_000.0, 100) * 0.1;
            UpdateOverload();
            // After a still stretch (menus, pause) the next motion starts from where it is:
            // morphing across half a second of nothing would only smear it.
            bool continuous = gap < _sourceInterval * 3;
            // A second pair may queue behind the first: one slow pass (the encoder taking the GPU
            // for a moment) then costs a few ms of lateness instead of a whole missing frame.
            // Both run on one D3D12 queue, so they never share the network's buffers at once.
            bool busy = _jobs.Count >= 2;
            // While paused, one pair a second is still generated (and not shown) to learn
            // whether the graphics card has caught up.
            bool probe = _overloaded && Stopwatch.GetElapsedTime(_lastProbe).TotalSeconds >= 1;
            ulong ticket = 0;
            var outputs = new VideoFrame[_multiplier - 1];
            if (continuous && !busy && (!_overloaded || probe))
            {
                int got = 0;
                for (; got < outputs.Length; got++)
                {
                    var f = Acquire();
                    if (f is null) break;
                    outputs[got] = f;
                }
                if (got == outputs.Length)
                {
                    try { ticket = _generator.Generate(_last, current, outputs); }
                    catch { ticket = 0; }
                }
                if (ticket == 0)
                    for (int i = 0; i < got; i++) Release(outputs[i]);
            }

            if (ticket != 0)
            {
                Retain(_last);
                Retain(current);
                foreach (var o in outputs) Retain(o);
                long submitted = Stopwatch.GetTimestamp();
                var job = new Job(ticket, submitted, lagMs + (submitted - pushed) * 1000.0 / Stopwatch.Frequency, new[] { _last, current }.Concat(outputs).ToArray());
                // The GPU's finish is timed on a pool thread the moment the fence passes: the
                // render thread can be inside a vsync wait then, and would read it 16 ms late.
                job.Registration = ThreadPool.RegisterWaitForSingleObject(job.Event, (_, _) =>
                {
                    Volatile.Write(ref job.DoneAt, Stopwatch.GetTimestamp());
                    try { _completed.Set(); } catch (ObjectDisposedException) { }
                }, null, Timeout.Infinite, executeOnlyOnce: true);
                _generator.SignalWhenDone(ticket, job.Event);
                _jobs.Add(job);
                if (probe) _lastProbe = Stopwatch.GetTimestamp();
                else
                {
                    Interlocked.Increment(ref PairsGenerated);
                    // A skipped pair adds nothing: repeating the earlier frame in its slots would
                    // put a stutter into recordings that the source never had.
                    for (int k = 1; k < _multiplier; k++)
                        Enqueue(new Output { Frame = outputs[k - 1], Time = _lastTime + gap * k / _multiplier, Ticket = ticket });
                }
                foreach (var o in outputs) Release(o);   // the timeline and the job hold them now
            }
            else if (continuous) Interlocked.Increment(ref PairsSkipped);
            Release(_last);
        }

        Enqueue(new Output { Frame = current, Time = arrival });
        _last = current;
        _lastTime = arrival;
        UpdateDelay();
    }

    /// <summary>
    /// Generation stops when the median pair takes longer than the source's own interval, and
    /// starts again when the source slows down enough (a game dropping to 30 fps).
    /// </summary>
    private void UpdateOverload()
    {
        if (!_overloaded)
        {
            if (_generationSamples.Count >= 8 && _generationP50 > _pairMs * 1.1)
            {
                _overloaded = true;
                _pausedP50 = _generationP50;
            }
            return;
        }
        if (_generationSamples.Count >= 3)
        {
            // Back on once the last few probes fit, with a margin so it does not flap.
            var recent = _generationSamples.TakeLast(3).Order().ToArray();
            if (recent[1] * 1.05 < _pairMs)
            {
                _overloaded = false;
                _generationSamples.Clear();
                foreach (var ms in recent) _generationSamples.Enqueue(ms);
            }
        }
    }

    private void UpdateDelay()
    {
        // 1 ms covers picking, drawing and presenting the frame once it is done.
        double target = _overloaded || _generationSamples.Count == 0
            ? 0
            : (1 - 1.0 / _multiplier) * _pairMs + _generationMs + 1 + _lateMs;
        // The margin fades (about 1.5 ms a second at 30 fps) once frames make their refresh.
        _lateMs = Math.Max(0, _lateMs - 0.05);
        if (_delayMs == 0 && !_overloaded && _generationSamples.Count > 0)
        {
            // The first measurement sets it outright: nothing has been shown with a delay yet.
            _delayMs = target;
            return;
        }
        // Up: at most 0.25 ms per frame (1.5 % of a 60 fps frame), the picture runs that much
        // slower for a moment, which nobody sees, instead of freezing. Down while paused: 2 ms
        // per frame, so the added latency is gone within a second.
        double down = _overloaded ? 2 : 0.25;
        _delayMs += Math.Clamp(target - _delayMs, -down, 0.25);
    }

    /// <summary>Settles answered repeat checks, releases finished generations and times them.</summary>
    public void Poll()
    {
        // Finished generations leave first, so the frames settled below find room to start theirs.
        while (_jobs.Count > 0)
        {
            var job = _jobs[0];
            if (!_generator.IsDone(job.Ticket)) break;   // in order, as they finish (one queue)
            // Stamped on a pool thread as the fence passed. When that thread is late (the pool
            // busy building a pipeline) the job still leaves now; it just goes untimed.
            long doneAt = Volatile.Read(ref job.DoneAt);
            bool timed = doneAt != 0;
            if (!timed) doneAt = Stopwatch.GetTimestamp();
            // Timed from when the GPU could start it: a pair queued behind another would
            // otherwise count the other's time as its own.
            long start = Math.Max(job.Submitted, _previousDone);
            _previousDone = doneAt;
            double ms = (doneAt - start) * 1000.0 / Stopwatch.Frequency;
            // The first passes run slow while the GPU and its shaders warm up.
            if (_warmup < 3) _warmup++;
            else if (timed && ms > 0)
            {
                _generationSamples.Enqueue(ms);
                if (_generationSamples.Count > 16) _generationSamples.Dequeue();
                _generationP50 = _generationSamples.Order().ElementAt(_generationSamples.Count / 2);
                // What the screen waits on: the repeat check, a pair queued ahead, then the work.
                _latencySamples.Enqueue(job.LeadMs + (doneAt - job.Submitted) * 1000.0 / Stopwatch.Frequency);
                if (_latencySamples.Count > LatencyWindow) _latencySamples.Dequeue();
                var sorted = _latencySamples.Order().ToArray();
                // Near the top rather than the top: one slow pair should not set everyone's
                // delay. A frame a little later than this usually still makes its refresh.
                _generationMs = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
            }
            foreach (var f in job.Held) Release(f);
            job.Dispose();
            _jobs.RemoveAt(0);
        }
        FlushChecks(wait: false);
    }

    /// <summary>
    /// The newest frame due on screen by <paramref name="now"/>, or null when nothing new is
    /// due. A generated frame that is due but not finished is waited for, unless strict pacing
    /// is on or the frame after it is due as well; then it is skipped.
    /// <paramref name="slotAt"/> is when the display slot came free (about a vblank) and
    /// <paramref name="refresh"/> one refresh, both capture clock: a present later than a refresh
    /// after the slot, less the compositor's lead, only makes the refresh after.
    /// </summary>
    public VideoFrame? NextForDisplay(long now, long slotAt, long refresh)
    {
        long deadline = slotAt + refresh - PresentLead;
        Poll();
        long delay = (long)(_delayMs * 10_000);
        long reach = Reach(now, slotAt, refresh);
        Output? pick = null;
        while (_display.Count > 0)
        {
            var o = _display.Peek();
            if (o.Time + delay > reach) break;
            if (o.Ticket != 0 && !_generator.IsDone(o.Ticket))
            {
                if (o.Time + delay > now) break;   // only early: it simply goes on its due time

                bool nextDue = _display.Count > 1 && _display.ElementAt(1).Time + delay <= now;
                if (!nextDue)
                {
                    o.Waited = true;
                    break;
                }
                _display.Dequeue();
                Release(o.Frame);
                Interlocked.Increment(ref PairsSkipped);   // finished too late is as good as skipped
                // Timing alone misses what else shares the GPU (the encoder, the game's own
                // scene): each miss widens the margin a little, up to half a 60 Hz refresh.
                _lateMs = Math.Min(_lateMs + 1, 8);
                continue;
            }
            _display.Dequeue();
            if (pick is not null) Release(pick.Frame);
            pick = o;
        }
        if (pick is null) return null;
        // Waited for and presented too late for the refresh it was due in: the frame before it
        // stayed up a refresh longer. That breaks the rhythm: widen.
        if (pick.Waited && now > deadline && pick.Time + delay <= deadline) _lateMs = Math.Min(_lateMs + 1, 8);
        if (CatchUp(pick, now, slotAt, refresh, delay))
        {
            Release(pick.Frame);
            return null;
        }
        if (pick.Ticket != 0) _generator.BeforeRead(pick.Ticket);
        if (_shown is not null) Release(_shown.Frame);
        _shown = pick;
        return pick.Frame;
    }

    // A present needs to reach the compositor this long before the vblank.
    private const long PresentLead = 15_000;
    // Presented on its due time, a frame due this close to the coming vblank misses the
    // compositor now and then; the frame before then stays up a refresh longer and every frame
    // after waits a refresh in the queue. Ready that late in the refresh, it goes up a little
    // early instead: the screen still shows one frame per refresh, a refresh sooner.
    private const long EarlyLead = 40_000;

    /// <summary>How far ahead of <paramref name="now"/> a ready frame may go up: up to the coming vblank once inside its last <see cref="EarlyLead"/>.</summary>
    private static long Reach(long now, long slotAt, long refresh) =>
        now >= slotAt + refresh - EarlyLead ? Math.Max(now, slotAt + refresh) : now;
    // Catching up: presents in a row that went out late as a slot came free, the last catch-up,
    // and how long to wait before the next one.
    private int _behind;
    private long _lastCatchUp = long.MinValue / 2, _catchUpGap = 10_000_000;

    /// <summary>
    /// Whether to drop <paramref name="pick"/> to get a refresh back. Once one frame is presented
    /// late (a slow pair, a busy compositor), every frame after it is still presented as soon as
    /// the slot comes free, but the slot only comes free when the frame before has gone up: each
    /// one then waits a whole refresh in the display queue. Nothing in the rhythm shows it, only
    /// the delay, and it lasts until a frame is left out. So when several presents in a row went
    /// out well after their due time, right as the slot came, and the next frame can make the
    /// coming refresh on its own due time, this one is dropped. One skipped frame, a refresh less
    /// delay from then on. If the gain does not hold (a compositor that needs the frame earlier
    /// than assumed), the next try waits twice as long, up to half a minute.
    /// </summary>
    private bool CatchUp(Output pick, long now, long slotAt, long refresh, long delay)
    {
        long late = now - (pick.Time + delay);
        // Only meaningful while every refresh gets a frame of its own.
        if (_pairMs / _multiplier < refresh / 10_000.0 * 0.9) { _behind = 0; return false; }
        if (late < 20_000) { _behind = 0; return false; }            // on time: all is well
        if (late < 30_000 || now - slotAt > 20_000) return false;
        if (++_behind < 4) return false;
        if (now - _lastCatchUp < _catchUpGap) return false;
        Output? following = null;
        foreach (var o in _display) { following = o; break; }
        // It must make the coming refresh: due before it (inside its last few ms it goes up early, see Reach) and ready.
        if (following is null || following.Time + delay > slotAt + refresh) return false;
        if (following.Ticket != 0 && !_generator.IsDone(following.Ticket)) return false;
        // Back behind within three seconds of the last catch-up: it does not hold here.
        _catchUpGap = now - _lastCatchUp < 30_000_000 ? Math.Min(_catchUpGap * 2, 300_000_000) : 10_000_000;
        _lastCatchUp = now;
        _behind = 0;
        Interlocked.Increment(ref CatchUps);
        return true;
    }

    /// <summary>
    /// When the next frame on the timeline falls due (capture clock), or null when none is
    /// waiting. A due frame still generating has the generator's completion to wake on; then the
    /// frame after it counts, as it decides whether the late one is skipped.
    /// </summary>
    public long? NextShowDue(long now, long slotAt, long refresh)
    {
        long delay = (long)(_delayMs * 10_000);
        long early = slotAt + refresh - EarlyLead;
        foreach (var o in _display)
        {
            long due = o.Time + delay;
            if (due > now || o.Ticket == 0 || _generator.IsDone(o.Ticket))
                return due > early && due <= slotAt + refresh && now < early ? early : due;
        }
        return null;
    }

    /// <summary>When to look at the oldest repeat check (capture clock), or null: soon without a fence, as a fallback with one.</summary>
    public long? NextCheckDue => _checks.Count > 0 ? _checks.Peek().Time + (_checkFence is null ? 10_000 : 50_000) : null;

    /// <summary>
    /// Hands the encoder every slot of its constant-rate grid that can be settled now, in order,
    /// with its time and duration. Each slot gets the newest timeline frame no later than half a
    /// slot past it: the matching generated frame when the multipliers line up, the nearest one
    /// otherwise, and the real frame again while generation is paused or a pair was skipped, so the
    /// file never loses its rate. A generated frame holds back everything after it until it is finished.
    /// </summary>
    public void DrainEncode(Action<VideoFrame, long, long> write)
    {
        double interval = 10_000_000.0 / (_sourceFps * _encodeMultiplier);
        long half = (long)(interval / 2);
        // Every frame still to come lies after this: the next pair's frames come after the last
        // real one, and a pair never spans 3 source frames, so they come less than 3 source frames
        // before the next captured frame, which comes after every frame already settled.
        long horizon = Math.Max(_lastTime, _settled - 3 * _sourceInterval);
        while (true)
        {
            if (_encode.Count > 0)
            {
                var o = _encode.Peek();
                // A first frame, or one after a long gap (the source stalled): the grid starts on it
                // rather than filling seconds of nothing with copies in one go.
                if (_gridStart == long.MinValue || o.Time - Slot(interval) > 10_000_000)
                {
                    _gridStart = o.Time;
                    _gridCount = 0;
                }
                if (o.Time <= Slot(interval) + half)
                {
                    if (o.Ticket != 0 && !_generator.IsDone(o.Ticket)) return;
                    _encode.Dequeue();
                    if (o.Ticket != 0) _generator.BeforeRead(o.Ticket);
                    if (_held is not null) Release(_held.Frame);
                    _held = o;   // keeps the queue's reference
                    continue;
                }
            }
            else if (_held is null || Slot(interval) + half >= horizon) return;
            // The slot is settled: nothing nearer it can come any more.
            write(_held!.Frame, Slot(interval), (long)interval);
            _gridCount++;
        }
    }

    private long Slot(double interval) => _gridStart + (long)Math.Round(_gridCount * interval);

    public void Dispose()
    {
        // The generator may still be writing into these: it is disposed (and drained) first.
        _generator.Dispose();
        foreach (var job in _jobs) job.Dispose();
        _jobs.Clear();
        foreach (var f in _refs.Keys.Concat(_free)) f.Dispose();
        _refs.Clear();
        _free.Clear();
        foreach (var s in _diffStaging) s.Dispose();
        _diffRtv.Dispose();
        _diffTarget.Dispose();
        _checkFence?.Dispose();
        _checkContext?.Dispose();
        _completed.Dispose();
    }
}
