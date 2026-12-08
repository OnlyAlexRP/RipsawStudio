namespace RipsawStudio.Render.FrameGen;

/// <summary>The frame generation methods Ripsaw offers, as saved in the settings.</summary>
public enum FrameGenMethod
{
    /// <summary>NVIDIA Video Frame Generation (Video Effects SDK): RTX 40/50, 2X to 8X.</summary>
    Vfg,
    /// <summary>AMD FidelityFX FSR 3.1 frame generation: any DirectX 12 GPU, 2X.</summary>
    Fsr3,
    /// <summary>Ripsaw's own frame generation: any DirectX 12 GPU, 2X to 8X.</summary>
    Rsfg,
}

/// <summary>
/// What the user sets for frame generation: on or off, the method and the multiplier. Everything
/// else (the light setting on slow GPUs, repeat detection) Ripsaw works out itself. Copied, never shared.
/// </summary>
public sealed class FrameGenSettings
{
    public bool Enabled { get; set; }

    public FrameGenMethod Method { get; set; } = FrameGenMethod.Rsfg;

    /// <summary>Output frames per real frame, 2, 4, 6 or 8; 0 = automatic (from the screen's refresh rate).</summary>
    public int Multiplier { get; set; }

    public FrameGenSettings Clone() => (FrameGenSettings)MemberwiseClone();
}

/// <summary>
/// One frame generation backend. All calls come from the render thread with the
/// presenter's lock held, so implementations need no locking of their own.
/// </summary>
internal interface IFrameGenerator : IDisposable
{
    /// <summary>Short name for status lines and traces, e.g. "FSR 3.1".</summary>
    string Name { get; }

    /// <summary>
    /// Queues the in-between frames from <paramref name="previous"/> to <paramref name="current"/>
    /// into <paramref name="outputs"/>, at times k/(outputs.Count+1). Returns at once with a
    /// ticket, or 0 when nothing was queued for this pair and the caller shows the real frames
    /// only. The inputs must stay untouched and the outputs unread until <see cref="IsDone"/>.
    /// </summary>
    ulong Generate(VideoFrame previous, VideoFrame current, IReadOnlyList<VideoFrame> outputs);

    /// <summary>Whether the GPU has finished the work behind <paramref name="ticket"/>. Never blocks.</summary>
    bool IsDone(ulong ticket);

    /// <summary>Orders the preview's Direct3D 11 work after the finished <paramref name="ticket"/>.</summary>
    void BeforeRead(ulong ticket);

    /// <summary>Sets <paramref name="done"/> once the work behind <paramref name="ticket"/> is finished.</summary>
    void SignalWhenDone(ulong ticket, EventWaitHandle done);
}

/// <summary>Whether a method can run here, and why not when it cannot.</summary>
public sealed record FrameGenAvailability(FrameGenMethod Method, bool Available, string Reason);
