using System.Runtime.InteropServices;
using RipsawStudio.Interop;

namespace RipsawStudio.Record;

/// <summary>What the clip editor needs to know about a video file, read once when it opens.</summary>
internal sealed class ClipInfo
{
    public long DurationHns { get; private init; }
    public int Width { get; private init; }
    public int Height { get; private init; }
    public double Fps { get; private init; }
    /// <summary>Times of the frames a lossless cut can start on, in order.</summary>
    public long[] Keyframes { get; private init; } = Array.Empty<long>();
    public int AudioTracks { get; private init; }
    /// <summary>H.264 video: its start can be cut at any frame (see <see cref="ClipExporter.Export"/>).</summary>
    public bool H264 { get; private init; }

    /// <summary>Reads the file's layout and scans its keyframes. Demuxing only, so a minute of video takes a fraction of a second.</summary>
    public static ClipInfo Read(string path)
    {
        MfHelpers.Check(Mf.MFCreateSourceReaderFromURL(path, null, out var reader), "MFCreateSourceReaderFromURL(clip)");
        try
        {
            int width = 0, height = 0, audio = 0;
            double fps = 0;
            bool h264 = false;
            for (uint index = 0; ; index++)
            {
                if (MfHelpers.Failed(reader.GetCurrentMediaType(index, out var type)) || type is null) break;
                try
                {
                    var major = MfHelpers.GetGuid(type, Mf.MF_MT_MAJOR_TYPE);
                    if (major == Mf.MFMediaType_Audio) audio++;
                    else if (major == Mf.MFMediaType_Video && width == 0)
                    {
                        (uint w, uint h) = MfHelpers.Unpack(MfHelpers.GetU64(type, Mf.MF_MT_FRAME_SIZE));
                        (uint num, uint den) = MfHelpers.Unpack(MfHelpers.GetU64(type, Mf.MF_MT_FRAME_RATE));
                        width = (int)w;
                        height = (int)h;
                        fps = den == 0 ? 0 : (double)num / den;
                        h264 = MfHelpers.GetGuid(type, Mf.MF_MT_SUBTYPE) == Mf.MFVideoFormat_H264;
                    }
                }
                finally { MfHelpers.Release(type); }
            }
            if (width == 0) throw new InvalidOperationException(Tr("This file has no video."));

            // No output type is set, so the reader hands over the compressed samples as stored.
            reader.SetStreamSelection(Mf.ALL_STREAMS, false);
            reader.SetStreamSelection(Mf.FIRST_VIDEO_STREAM, true);
            var keyframes = new List<long>();
            long last = 0;
            while (true)
            {
                int hr = reader.ReadSample(Mf.FIRST_VIDEO_STREAM, 0, out _, out uint flags, out long time, out var sample);
                if (MfHelpers.Failed(hr)) break;
                try
                {
                    if (sample is not null)
                    {
                        last = Math.Max(last, time);
                        if (MfHelpers.GetU32(sample, Mf.MFSampleExtension_CleanPoint) != 0) keyframes.Add(time);
                    }
                    if (((Mf.SourceReaderFlags)flags).HasFlag(Mf.SourceReaderFlags.EndOfStream)) break;
                }
                finally { MfHelpers.Release(sample); }
            }
            keyframes.Sort();
            if (keyframes.Count == 0) keyframes.Add(0);

            long duration = ReadDuration(reader);
            if (duration <= 0) duration = last + (fps > 0 ? (long)(10_000_000 / fps) : 0);
            return new ClipInfo
            {
                DurationHns = duration,
                Width = width,
                Height = height,
                Fps = fps,
                Keyframes = keyframes.ToArray(),
                AudioTracks = audio,
                H264 = h264,
            };
        }
        finally { MfHelpers.Release(reader); }
    }

    /// <summary>The last keyframe at or before <paramref name="hns"/>: a lossless cut can only start on one.</summary>
    public long KeyframeAtOrBefore(long hns)
    {
        int index = Array.BinarySearch(Keyframes, hns);
        if (index >= 0) return Keyframes[index];
        index = ~index - 1;
        return index >= 0 ? Keyframes[index] : Keyframes[0];
    }

    private static long ReadDuration(IMFSourceReader reader)
    {
        var key = Mf.MF_PD_DURATION;
        IntPtr variant = Marshal.AllocHGlobal(24);
        try
        {
            for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(variant, i, 0);
            if (MfHelpers.Failed(reader.GetPresentationAttribute(Mf.MEDIASOURCE, ref key, variant))) return 0;
            return Marshal.ReadInt16(variant) == 21 /* VT_UI8 */ ? Marshal.ReadInt64(variant, 8) : 0;
        }
        finally { Marshal.FreeHGlobal(variant); }
    }

    /// <summary>Moves a reader to <paramref name="hns"/>. It lands on the keyframe at or before it.</summary>
    public static void Seek(IMFSourceReader reader, long hns)
    {
        IntPtr variant = Marshal.AllocHGlobal(24);
        try
        {
            for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(variant, i, 0);
            Marshal.WriteInt16(variant, 0, 20);   // VT_I8
            Marshal.WriteInt64(variant, 8, Math.Max(0, hns));
            var format = Guid.Empty;
            MfHelpers.Check(reader.SetCurrentPosition(ref format, variant), "SetCurrentPosition");
        }
        finally { Marshal.FreeHGlobal(variant); }
    }
}

/// <summary>
/// A clip's audio tracks from a given point on, decoded and mixed with a gain per track. The
/// editor plays it and the export encodes it, so what you hear is what gets saved.
/// </summary>
internal sealed class ClipAudio : IDisposable
{
    private readonly List<TrackReader> _tracks = new();
    private float[] _scratch = Array.Empty<float>();

    /// <summary>Per track, 1 = as recorded. Read on every block, so changes apply while playing.</summary>
    public float[] Gains { get; }
    public int SampleRate => _tracks[0].Rate;
    public int Channels => _tracks[0].Channels;

    private ClipAudio(List<TrackReader> tracks)
    {
        _tracks = tracks;
        Gains = Enumerable.Repeat(1f, tracks.Count).ToArray();
    }

    /// <summary>Null when the file has no sound that can be decoded.</summary>
    public static ClipAudio? Open(string path)
    {
        var tracks = new List<TrackReader>();
        try
        {
            for (int n = 0; ; n++)
            {
                var track = TrackReader.Open(path, n);
                if (track is null) break;
                // Tracks are summed sample by sample, so one in another layout cannot join the mix.
                if (tracks.Count > 0 && (track.Rate != tracks[0].Rate || track.Channels != tracks[0].Channels))
                {
                    track.Dispose();
                    continue;
                }
                tracks.Add(track);
            }
        }
        catch
        {
            foreach (var t in tracks) t.Dispose();
            throw;
        }
        return tracks.Count == 0 ? null : new ClipAudio(tracks);
    }

    public int TrackCount => _tracks.Count;

    public void Seek(long hns)
    {
        foreach (var track in _tracks) track.Seek(hns);
    }

    /// <summary>Mixes up to <paramref name="frames"/> frames into <paramref name="destination"/>. Returns how many; 0 once every track has ended.</summary>
    public int Read(float[] destination, int frames)
    {
        int samples = frames * Channels;
        if (_scratch.Length < samples) _scratch = new float[samples];
        Array.Clear(destination, 0, samples);
        int produced = 0;
        for (int i = 0; i < _tracks.Count; i++)
        {
            int got = _tracks[i].Read(_scratch, frames);
            float gain = Gains[i];
            for (int s = 0; s < got * Channels; s++) destination[s] += _scratch[s] * gain;
            produced = Math.Max(produced, got);
        }
        return produced;
    }

    public void Dispose()
    {
        foreach (var track in _tracks) track.Dispose();
    }

    /// <summary>One audio track decoded to float, lined up on the position it was sought to.</summary>
    private sealed class TrackReader : IDisposable
    {
        private IMFSourceReader? _reader;
        private readonly uint _stream;
        private float[] _buffer = Array.Empty<float>();
        private int _start, _count;   // in frames
        private long _target;
        private bool _primed, _ended;
        private long _dropFrames;

        public int Rate { get; }
        public int Channels { get; }

        private TrackReader(IMFSourceReader reader, uint stream, int rate, int channels)
        {
            _reader = reader;
            _stream = stream;
            Rate = rate;
            Channels = channels;
        }

        /// <summary>The <paramref name="ordinal"/>th audio track of the file, or null when there is no such track.</summary>
        public static TrackReader? Open(string path, int ordinal)
        {
            MfHelpers.Check(Mf.MFCreateSourceReaderFromURL(path, null, out var reader), "MFCreateSourceReaderFromURL(clip audio)");
            try
            {
                // Windows' MP4 source lists the tracks in reverse file order (measured on its own
                // files and on ffmpeg's: mic, game, video), and its stream IDs follow that list, not
                // the track IDs. The first track in the file is the one players play, so reverse it.
                // shortcut: relies on that ordering, read the track IDs from the moov box if it ever changes.
                var audioStreams = new List<uint>();
                for (uint index = 0; ; index++)
                {
                    if (MfHelpers.Failed(reader.GetCurrentMediaType(index, out var type)) || type is null) break;
                    try { if (MfHelpers.GetGuid(type, Mf.MF_MT_MAJOR_TYPE) == Mf.MFMediaType_Audio) audioStreams.Add(index); }
                    finally { MfHelpers.Release(type); }
                }
                audioStreams.Reverse();
                foreach (uint index in audioStreams.Skip(ordinal).Take(1))
                {
                    reader.SetStreamSelection(Mf.ALL_STREAMS, false);
                    reader.SetStreamSelection(index, true);
                    MfHelpers.Check(Mf.MFCreateMediaType(out var wanted), "MFCreateMediaType(clip audio)");
                    try
                    {
                        MfHelpers.SetGuid(wanted, Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Audio);
                        MfHelpers.SetGuid(wanted, Mf.MF_MT_SUBTYPE, Mf.MFAudioFormat_Float);
                        MfHelpers.Check(reader.SetCurrentMediaType(index, IntPtr.Zero, wanted), "SetCurrentMediaType(float audio)");
                    }
                    finally { MfHelpers.Release(wanted); }

                    MfHelpers.Check(reader.GetCurrentMediaType(index, out var actual), "GetCurrentMediaType(audio)");
                    try
                    {
                        int rate = (int)MfHelpers.GetU32(actual!, Mf.MF_MT_AUDIO_SAMPLES_PER_SECOND);
                        int channels = (int)MfHelpers.GetU32(actual!, Mf.MF_MT_AUDIO_NUM_CHANNELS);
                        if (rate <= 0 || channels <= 0) break;
                        var track = new TrackReader(reader, index, rate, channels);
                        reader = null!;
                        return track;
                    }
                    finally { MfHelpers.Release(actual); }
                }
                return null;
            }
            finally { if (reader is not null) MfHelpers.Release(reader); }
        }

        public void Seek(long hns)
        {
            ClipInfo.Seek(_reader!, hns);
            _target = hns;
            _start = _count = 0;
            _primed = _ended = false;
            _dropFrames = 0;
        }

        public int Read(float[] destination, int frames)
        {
            int filled = 0;
            while (filled < frames)
            {
                if (_count == 0)
                {
                    if (!Fill()) break;
                    continue;
                }
                int take = Math.Min(frames - filled, _count);
                Array.Copy(_buffer, _start * Channels, destination, filled * Channels, take * Channels);
                _start += take;
                _count -= take;
                filled += take;
            }
            return filled;
        }

        /// <summary>Decodes the next packet into the buffer. False at the end of the track.</summary>
        private bool Fill()
        {
            while (!_ended)
            {
                int hr = _reader!.ReadSample(_stream, 0, out _, out uint flags, out long time, out var sample);
                if (MfHelpers.Failed(hr)) { _ended = true; break; }
                try
                {
                    if (((Mf.SourceReaderFlags)flags).HasFlag(Mf.SourceReaderFlags.EndOfStream)) _ended = true;
                    if (sample is null) continue;
                    if (!Load(sample, time)) continue;
                    return true;
                }
                finally { MfHelpers.Release(sample); }
            }
            return false;
        }

        private bool Load(IMFSample sample, long time)
        {
            MfHelpers.Check(sample.ConvertToContiguousBuffer(out var media), "ConvertToContiguousBuffer(audio)");
            try
            {
                MfHelpers.Check(media.Lock(out IntPtr data, out _, out uint length), "IMFMediaBuffer::Lock(audio)");
                try
                {
                    int frames = (int)(length / 4) / Channels;
                    int lead = 0;
                    if (!_primed)
                    {
                        // A seek lands on the packet holding the target, or a little before it.
                        // What comes before the target is dropped, and a gap before the first
                        // packet is filled with silence, so every track starts on the same sample.
                        _primed = true;
                        long offset = (time - _target) * Rate / 10_000_000;
                        if (offset < 0) _dropFrames = -offset;
                        else lead = (int)Math.Min(offset, Rate * 10L);
                    }
                    int skip = (int)Math.Min(_dropFrames, frames);
                    _dropFrames -= skip;
                    int keep = frames - skip;
                    int total = lead + keep;
                    if (total == 0) return false;

                    if (_buffer.Length < total * Channels) _buffer = new float[total * Channels * 2];
                    Array.Clear(_buffer, 0, lead * Channels);
                    if (keep > 0) Marshal.Copy(data + skip * Channels * 4, _buffer, lead * Channels, keep * Channels);
                    _start = 0;
                    _count = total;
                    return true;
                }
                finally { media.Unlock(); }
            }
            finally { MfHelpers.Release(media); }
        }

        public void Dispose()
        {
            if (_reader is not null) MfHelpers.Release(_reader);
            _reader = null;
        }
    }
}

/// <summary>
/// Saves part of a clip as a new file: the picture is copied as stored, from a keyframe, so it
/// loses nothing and takes seconds; the sound is mixed to one track with the editor's gains and
/// encoded again, since a mix cannot be copied.
/// </summary>
internal static class ClipExporter
{
    public static void Export(string source, long startHns, long endHns, float[]? gains, int audioBitrateKbps,
                              string output, IProgress<double>? progress, CancellationToken cancel, long[]? keyframes = null)
    {
        IMFSinkWriter? writer = null;
        IMFSourceReader? video = null;
        ClipAudio? audio = null;
        string? head = null;
        try
        {
            MfHelpers.Check(Mf.MFCreateSourceReaderFromURL(source, null, out video), "MFCreateSourceReaderFromURL(export)");
            video.SetStreamSelection(Mf.ALL_STREAMS, false);
            video.SetStreamSelection(Mf.FIRST_VIDEO_STREAM, true);

            MfHelpers.Check(Mf.MFCreateAttributes(out var attrs, 2), "MFCreateAttributes(export)");
            try
            {
                MfHelpers.SetU32(attrs, Mf.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 0);
                MfHelpers.SetU32(attrs, Mf.MF_SINK_WRITER_DISABLE_THROTTLING, 1);
                MfHelpers.Check(Mf.MFCreateSinkWriterFromURL(output, IntPtr.Zero, attrs, out writer), "MFCreateSinkWriterFromURL(export)");
            }
            finally { MfHelpers.Release(attrs); }

            MfHelpers.Check(video.GetCurrentMediaType(Mf.FIRST_VIDEO_STREAM, out var videoType), "GetCurrentMediaType(export video)");
            uint videoStream;
            byte[] sourceHeader;
            uint width, height, bitrate;
            ulong frameRate;
            try
            {
                sourceHeader = Blob(videoType!, Mf.MF_MT_MPEG_SEQUENCE_HEADER);
                (width, height) = MfHelpers.Unpack(MfHelpers.GetU64(videoType!, Mf.MF_MT_FRAME_SIZE));
                frameRate = MfHelpers.GetU64(videoType!, Mf.MF_MT_FRAME_RATE);
                bitrate = MfHelpers.GetU32(videoType!, Mf.MF_MT_AVG_BITRATE);
                if (MfHelpers.GetGuid(videoType!, Mf.MF_MT_SUBTYPE) != Mf.MFVideoFormat_H264) keyframes = null;   // HEVC: keyframe starts only
                // Input type = output type: the sink writer passes the samples through untouched.
                MfHelpers.Check(writer.AddStream(videoType!, out videoStream), "AddStream(export video)");
                MfHelpers.Check(writer.SetInputMediaType(videoStream, videoType!, null), "SetInputMediaType(export video)");
            }
            finally { MfHelpers.Release(videoType); }

            audio = ClipAudio.Open(source);
            uint audioStream = 0;
            int channels = 0, rate = 0;
            if (audio is not null)
            {
                for (int i = 0; i < audio.TrackCount && gains is not null && i < gains.Length; i++) audio.Gains[i] = gains[i];
                channels = Math.Min(2, audio.Channels);
                rate = audio.SampleRate;
                if (MfHelpers.Failed(AacStream.Add(writer, audioBitrateKbps, rate, channels, out audioStream)))
                {
                    audio.Dispose();
                    audio = null;
                }
            }

            MfHelpers.Check(writer.BeginWriting(), "IMFSinkWriter::BeginWriting(export)");

            // A start between two keyframes: the frames up to the next keyframe are encoded again,
            // the rest is copied as it is. Without the keyframes the start is taken as it comes.
            var (fpsNum, fpsDen) = MfHelpers.Unpack(frameRate);
            long half = fpsNum > 0 ? 5_000_000L * Math.Max(1u, fpsDen) / fpsNum : 0;
            long copyFrom = startHns;
            if (keyframes is { Length: > 0 })
            {
                long before = KeyframeAtOrBefore(keyframes, startHns);
                copyFrom = before;
                if (startHns - before > half)
                {
                    copyFrom = Array.Find(keyframes, k => k > startHns + half);
                    if (copyFrom <= startHns) copyFrom = long.MaxValue;   // no keyframe left: all of it is encoded
                    head = Path.Combine(Path.GetTempPath(), $"ripsaw-head-{Guid.NewGuid():N}.mp4");
                    long first = EncodeHead(source, before, startHns - half, Math.Min(copyFrom, endHns) - half,
                                            width, height, frameRate, bitrate, head, cancel);
                    // The file keeps the recording's parameter sets, so the head's must decode the same way;
                    // when they do not (another encoder), the start goes back to the keyframe.
                    if (first < 0 || !SameParameterSets(HeadHeader(head), sourceHeader)) { copyFrom = startHns = before; head = DeleteHead(head); }
                    else startHns = first;
                }
                else startHns = before;
            }

            ClipInfo.Seek(video, copyFrom == long.MaxValue ? startHns : copyFrom);
            // The AAC encoder puts 1024 samples of priming in front of the sound and Windows' MP4
            // sink writes no edit list to hide them, so the sound would come out 21 ms later on
            // every export. Starting the read that much further in cancels it (measured: 0 ms).
            if (audio is not null) audio.Seek(startHns + 1024L * 10_000_000 / rate);
            long length = endHns - startHns;
            long audioFrames = 0;
            long totalAudioFrames = rate > 0 ? length * rate / 10_000_000 : 0;
            var mix = new float[1024 * Math.Max(1, audio?.Channels ?? 1)];
            var pcm = new byte[1024 * 2 * Math.Max(1, channels)];

            void WriteAudioUpTo(long frames)
            {
                if (audio is null) return;
                frames = Math.Min(frames, totalAudioFrames);
                while (audioFrames < frames)
                {
                    int want = (int)Math.Min(1024, frames - audioFrames);
                    int got = audio.Read(mix, want);
                    if (got == 0) { audioFrames = totalAudioFrames; return; }
                    int bytes = ToPcm16(mix, got, audio.Channels, channels, pcm);
                    MfHelpers.Check(AacStream.Write(writer!, audioStream, pcm, 0, bytes, rate, channels,
                                                    audioFrames * 10_000_000 / rate), "WriteSample(export audio)");
                    audioFrames += got;
                }
            }

            bool wroteVideo = false;
            void WriteVideo(IMFSample sample, long at)
            {
                sample.SetSampleTime(at);
                MfHelpers.Check(writer!.WriteSample(videoStream, sample), "WriteSample(export video)");
                wroteVideo = true;
                if (rate > 0) WriteAudioUpTo(at * rate / 10_000_000);
                progress?.Report(Math.Clamp((double)at / Math.Max(1, length), 0, 1));
            }

            if (head is not null) CopyHead(head, WriteVideo, cancel);
            while (copyFrom < endHns)
            {
                cancel.ThrowIfCancellationRequested();
                int hr = video.ReadSample(Mf.FIRST_VIDEO_STREAM, 0, out _, out uint flags, out long time, out var sample);
                if (MfHelpers.Failed(hr)) throw new MfException(hr, "ReadSample(export video)");
                try
                {
                    if (sample is not null && time >= copyFrom && time < endHns) WriteVideo(sample, time - startHns);
                    if (((Mf.SourceReaderFlags)flags).HasFlag(Mf.SourceReaderFlags.EndOfStream) || time >= endHns) break;
                }
                finally { MfHelpers.Release(sample); }
            }
            if (!wroteVideo) throw new InvalidOperationException(Tr("Nothing to save between those two points."));
            WriteAudioUpTo(totalAudioFrames);

            MfHelpers.Check(writer.FinalizeWriting(), "IMFSinkWriter::Finalize(export)");
            progress?.Report(1);
        }
        catch
        {
            // An unfinalised MP4 never plays, so it must not be left looking like a saved clip.
            MfHelpers.Release(writer);
            writer = null;
            try { if (File.Exists(output)) File.Delete(output); } catch { }
            throw;
        }
        finally
        {
            MfHelpers.Release(writer);
            MfHelpers.Release(video);
            audio?.Dispose();
            if (head is not null) DeleteHead(head);
        }
    }

    private static long KeyframeAtOrBefore(long[] keyframes, long hns)
    {
        int index = Array.BinarySearch(keyframes, hns);
        if (index >= 0) return keyframes[index];
        index = ~index - 1;
        return index >= 0 ? keyframes[index] : keyframes[0];
    }

    private static string? DeleteHead(string path)
    {
        try { File.Delete(path); } catch { }
        return null;
    }

    /// <summary>
    /// Decodes from <paramref name="keyframe"/> and encodes the frames from <paramref name="from"/>
    /// up to <paramref name="until"/> into a file of their own. Returns the first frame's time, or -1.
    /// </summary>
    private static long EncodeHead(string source, long keyframe, long from, long until, uint width, uint height,
                                   ulong frameRate, uint bitrate, string path, CancellationToken cancel)
    {
        // The GPU's encoder makes parameter sets closest to the recording's; the software one always works.
        try { return EncodeHead(source, keyframe, from, until, width, height, frameRate, bitrate, path, cancel, true); }
        catch (OperationCanceledException) { throw; }
        catch { DeleteHead(path); }
        return EncodeHead(source, keyframe, from, until, width, height, frameRate, bitrate, path, cancel, false);
    }

    private static long EncodeHead(string source, long keyframe, long from, long until, uint width, uint height,
                                   ulong frameRate, uint bitrate, string path, CancellationToken cancel, bool hardware)
    {
        IMFSourceReader? reader = null;
        IMFSinkWriter? writer = null;
        try
        {
            MfHelpers.Check(Mf.MFCreateAttributes(out var attrs, 1), "MFCreateAttributes(head read)");
            try
            {
                MfHelpers.SetU32(attrs, Mf.MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1);
                MfHelpers.Check(Mf.MFCreateSourceReaderFromURL(source, attrs, out reader), "MFCreateSourceReaderFromURL(head)");
            }
            finally { MfHelpers.Release(attrs); }
            reader.SetStreamSelection(Mf.ALL_STREAMS, false);
            reader.SetStreamSelection(Mf.FIRST_VIDEO_STREAM, true);
            MfHelpers.Check(Mf.MFCreateMediaType(out var decoded), "MFCreateMediaType(head decoded)");
            try
            {
                MfHelpers.SetGuid(decoded, Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video);
                MfHelpers.SetGuid(decoded, Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_NV12);
                // The picture's own size, packed rows: the decoder's padded height stays behind.
                MfHelpers.SetU64(decoded, Mf.MF_MT_FRAME_SIZE, MfHelpers.Pack(width, height));
                MfHelpers.SetU32(decoded, Mf.MF_MT_DEFAULT_STRIDE, width);
                MfHelpers.Check(reader.SetCurrentMediaType(Mf.FIRST_VIDEO_STREAM, IntPtr.Zero, decoded), "SetCurrentMediaType(head)");
            }
            finally { MfHelpers.Release(decoded); }
            // The decoder keeps its own coded size (1088 rows for 1080p): its frames are cropped on the way.
            MfHelpers.Check(reader.GetCurrentMediaType(Mf.FIRST_VIDEO_STREAM, out var actual), "GetCurrentMediaType(head)");
            uint codedHeight, stride;
            try
            {
                codedHeight = Math.Max(height, MfHelpers.Unpack(MfHelpers.GetU64(actual!, Mf.MF_MT_FRAME_SIZE)).Low);
                stride = Math.Max(width, MfHelpers.GetU32(actual!, Mf.MF_MT_DEFAULT_STRIDE, width));
            }
            finally { MfHelpers.Release(actual); }

            MfHelpers.Check(Mf.MFCreateAttributes(out var writing, 3), "MFCreateAttributes(head write)");
            try
            {
                MfHelpers.SetU32(writing, Mf.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, hardware ? 1u : 0u);
                MfHelpers.SetU32(writing, Mf.MF_SINK_WRITER_DISABLE_THROTTLING, 1);
                MfHelpers.SetGuid(writing, Mf.MF_TRANSCODE_CONTAINERTYPE, Mf.MFTranscodeContainerType_MPEG4);
                MfHelpers.Check(Mf.MFCreateSinkWriterFromURL(path, IntPtr.Zero, writing, out writer), "MFCreateSinkWriterFromURL(head)");
            }
            finally { MfHelpers.Release(writing); }

            // A little above the recording's rate: these frames are encoded a second time.
            uint rate = Math.Max(bitrate + bitrate / 4, 8_000_000u);
            MfHelpers.Check(Mf.MFCreateMediaType(out var outType), "MFCreateMediaType(head out)");
            uint stream;
            try
            {
                MfHelpers.SetGuid(outType, Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video);
                MfHelpers.SetGuid(outType, Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_H264);
                MfHelpers.SetU32(outType, Mf.MF_MT_AVG_BITRATE, rate);
                MfHelpers.SetU32(outType, Mf.MF_MT_INTERLACE_MODE, 2);
                MfHelpers.SetU32(outType, Mf.MF_MT_MPEG2_PROFILE, Mf.eAVEncH264VProfile_High);
                MfHelpers.SetU64(outType, Mf.MF_MT_FRAME_SIZE, MfHelpers.Pack(width, height));
                MfHelpers.SetU64(outType, Mf.MF_MT_FRAME_RATE, frameRate);
                MfHelpers.SetU64(outType, Mf.MF_MT_PIXEL_ASPECT_RATIO, MfHelpers.Pack(1, 1));
                MfHelpers.SetU32(outType, Mf.MF_MT_VIDEO_NOMINAL_RANGE, 2);
                MfHelpers.Check(writer.AddStream(outType, out stream), "AddStream(head)");
            }
            finally { MfHelpers.Release(outType); }
            MfHelpers.Check(Mf.MFCreateMediaType(out var inType), "MFCreateMediaType(head in)");
            try
            {
                MfHelpers.SetGuid(inType, Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video);
                MfHelpers.SetGuid(inType, Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_NV12);
                MfHelpers.SetU32(inType, Mf.MF_MT_INTERLACE_MODE, 2);
                MfHelpers.SetU64(inType, Mf.MF_MT_FRAME_SIZE, MfHelpers.Pack(width, height));
                MfHelpers.SetU64(inType, Mf.MF_MT_FRAME_RATE, frameRate);
                MfHelpers.SetU64(inType, Mf.MF_MT_PIXEL_ASPECT_RATIO, MfHelpers.Pack(1, 1));
                MfHelpers.SetU32(inType, Mf.MF_MT_VIDEO_NOMINAL_RANGE, 2);
                MfHelpers.Check(writer.SetInputMediaType(stream, inType, null), "SetInputMediaType(head)");
            }
            finally { MfHelpers.Release(inType); }
            MfHelpers.Check(writer.BeginWriting(), "BeginWriting(head)");

            ClipInfo.Seek(reader, keyframe);
            long first = -1;
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                MfHelpers.Check(reader.ReadSample(Mf.FIRST_VIDEO_STREAM, 0, out _, out uint flags, out long time, out var sample), "ReadSample(head)");
                try
                {
                    if (sample is not null && time >= from)
                    {
                        if (time >= until) break;
                        if (first < 0) first = time;
                        var packed = PackNv12(sample, width, height, stride, codedHeight);
                        try
                        {
                            packed.SetSampleTime(time - first);
                            if (sample.GetSampleDuration(out long duration) >= 0) packed.SetSampleDuration(duration);
                            MfHelpers.Check(writer.WriteSample(stream, packed), "WriteSample(head)");
                        }
                        finally { MfHelpers.Release(packed); }
                    }
                    if (((Mf.SourceReaderFlags)flags).HasFlag(Mf.SourceReaderFlags.EndOfStream)) break;
                }
                finally { MfHelpers.Release(sample); }
            }
            if (first < 0) return -1;
            MfHelpers.Check(writer.FinalizeWriting(), "Finalize(head)");
            return first;
        }
        finally
        {
            MfHelpers.Release(writer);
            MfHelpers.Release(reader);
        }
    }

    /// <summary>An NV12 frame as <paramref name="width"/> x <paramref name="height"/> packed rows, whatever the decoder's stride and padding.</summary>
    private static IMFSample PackNv12(IMFSample sample, uint width, uint height, uint stride, uint codedHeight)
    {
        var data = Bytes(sample);
        // The buffer's length tells where the colour plane really starts: decoders pad 1080 to 1088
        // rows without always saying so in the type.
        codedHeight = Math.Max(height, (uint)(data.Length * 2L / 3 / stride));
        int size = (int)(width * height * 3 / 2);
        MfHelpers.Check(Mf.MFCreateMemoryBuffer(size, out var buffer), "MFCreateMemoryBuffer(head frame)");
        try
        {
            MfHelpers.Check(buffer.Lock(out IntPtr dest, out _, out _), "Lock(head frame)");
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(data, (int)(y * stride), dest + (int)(y * width), (int)width);
                int chroma = (int)(stride * codedHeight), packedChroma = (int)(width * height);
                for (int y = 0; y < height / 2; y++)
                    Marshal.Copy(data, chroma + (int)(y * stride), dest + packedChroma + (int)(y * width), (int)width);
            }
            finally { buffer.Unlock(); }
            buffer.SetCurrentLength((uint)size);
            MfHelpers.Check(Mf.MFCreateSample(out var packed), "MFCreateSample(head frame)");
            packed.AddBuffer(buffer);
            return packed;
        }
        finally { MfHelpers.Release(buffer); }
    }

    /// <summary>The encoded head's parameter sets, as its file stores them.</summary>
    private static byte[] HeadHeader(string path)
    {
        MfHelpers.Check(Mf.MFCreateSourceReaderFromURL(path, null, out var reader), "MFCreateSourceReaderFromURL(head header)");
        try
        {
            MfHelpers.Check(reader.GetCurrentMediaType(Mf.FIRST_VIDEO_STREAM, out var type), "GetCurrentMediaType(head header)");
            try { return Blob(type!, Mf.MF_MT_MPEG_SEQUENCE_HEADER); }
            finally { MfHelpers.Release(type); }
        }
        finally { MfHelpers.Release(reader); }
    }

    /// <summary>
    /// Whether frames encoded under parameter sets <paramref name="a"/> decode the same under
    /// <paramref name="b"/>: the file keeps only one of them. The picture parameter sets must match
    /// exactly; the sequence ones only in what a frame's decoding reads, not the level or the
    /// display information (frame rate, colour) that follows.
    /// </summary>
    internal static bool SameParameterSets(byte[] a, byte[] b)
    {
        var na = Nals(a);
        var nb = Nals(b);
        if (na.Count == 0 || na.Count != nb.Count) return false;
        for (int i = 0; i < na.Count; i++)
        {
            if (na[i].Length == 0 || nb[i].Length == 0 || na[i][0] != nb[i][0]) return false;
            bool same = (na[i][0] & 0x1F) == 7
                ? SpsCore(na[i]) is string x && SpsCore(nb[i]) is string y ? x == y : SameButLevel(na[i], nb[i])
                : na[i].AsSpan().SequenceEqual(nb[i]);
            if (!same) return false;
        }
        return true;
    }

    /// <summary>The NAL units of an Annex B block, emulation prevention bytes removed.</summary>
    private static List<byte[]> Nals(byte[] data)
    {
        var nals = new List<byte[]>();
        int i = 0;
        while (i + 3 <= data.Length)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) { i++; continue; }
            int start = i + 3, end = start;
            while (end + 3 <= data.Length && !(data[end] == 0 && data[end + 1] == 0 && (data[end + 2] == 1 || (data[end + 2] == 0 && end + 3 < data.Length && data[end + 3] == 1)))) end++;
            if (end + 3 > data.Length) end = data.Length;
            var nal = new List<byte>(end - start);
            for (int k = start; k < end; k++)
            {
                if (k >= start + 2 && data[k] == 3 && data[k - 1] == 0 && data[k - 2] == 0) continue;
                nal.Add(data[k]);
            }
            nals.Add(nal.ToArray());
            i = end;
        }
        return nals;
    }

    private static bool SameButLevel(byte[] a, byte[] b) =>
        a.Length == b.Length && a.Length > 3 && a.AsSpan(0, 3).SequenceEqual(b.AsSpan(0, 3)) && a.AsSpan(4).SequenceEqual(b.AsSpan(4));

    /// <summary>
    /// An SPS's bits from its id up to the VUI flag, as a string of 0 and 1: everything slice
    /// decoding depends on. Null for the rare layouts this does not read (scaling lists, POC type 1).
    /// </summary>
    private static string? SpsCore(byte[] nal)
    {
        try
        {
            var bits = new System.Text.StringBuilder(nal.Length * 8);
            for (int i = 4; i < nal.Length; i++) bits.Append(Convert.ToString(nal[i], 2).PadLeft(8, '0'));   // after header, profile, flags, level
            string all = bits.ToString();
            int pos = 0;
            int Bit() => all[pos++] - '0';
            long Ue()
            {
                int zeros = 0;
                while (Bit() == 0) zeros++;
                long value = 0;
                for (int k = 0; k < zeros; k++) value = value << 1 | (uint)Bit();
                return (1L << zeros) - 1 + value;
            }
            int profile = nal[1];
            Ue();   // seq_parameter_set_id
            if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                if (Ue() == 3) Bit();   // chroma_format_idc, separate_colour_plane
                Ue(); Ue(); Bit();      // bit depths, qpprime_y_zero_transform_bypass
                if (Bit() == 1) return null;   // scaling matrices
            }
            Ue();   // log2_max_frame_num_minus4
            long poc = Ue();
            if (poc == 0) Ue();
            else if (poc == 1) return null;
            Ue(); Bit();      // max_num_ref_frames, gaps
            Ue(); Ue();       // size in macroblocks
            if (Bit() == 0) Bit();   // frame_mbs_only, mb_adaptive
            Bit();            // direct_8x8_inference
            if (Bit() == 1) { Ue(); Ue(); Ue(); Ue(); }   // cropping
            Bit();            // vui_parameters_present
            return nal[0].ToString() + nal[1] + nal[2] + all[..pos];
        }
        catch (IndexOutOfRangeException) { return null; }
    }

    /// <summary>Hands the encoded head's frames over in order.</summary>
    private static void CopyHead(string path, Action<IMFSample, long> write, CancellationToken cancel)
    {
        MfHelpers.Check(Mf.MFCreateSourceReaderFromURL(path, null, out var reader), "MFCreateSourceReaderFromURL(head copy)");
        try
        {
            reader.SetStreamSelection(Mf.ALL_STREAMS, false);
            reader.SetStreamSelection(Mf.FIRST_VIDEO_STREAM, true);
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                MfHelpers.Check(reader.ReadSample(Mf.FIRST_VIDEO_STREAM, 0, out _, out uint flags, out long time, out var sample), "ReadSample(head copy)");
                if (sample is not null)
                {
                    try { write(sample, time); }
                    finally { MfHelpers.Release(sample); }
                }
                if (((Mf.SourceReaderFlags)flags).HasFlag(Mf.SourceReaderFlags.EndOfStream)) break;
            }
        }
        finally { MfHelpers.Release(reader); }
    }

    private static byte[] Blob(IMFAttributes attrs, Guid key)
    {
        if (attrs.GetBlobSize(ref key, out uint size) < 0 || size == 0) return Array.Empty<byte>();
        var bytes = new byte[size];
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { MfHelpers.Check(attrs.GetBlob(ref key, handle.AddrOfPinnedObject(), size, out _), "GetBlob"); }
        finally { handle.Free(); }
        return bytes;
    }

    private static byte[] Bytes(IMFSample sample)
    {
        MfHelpers.Check(sample.ConvertToContiguousBuffer(out var buffer), "ConvertToContiguousBuffer(export)");
        try
        {
            MfHelpers.Check(buffer.Lock(out IntPtr data, out _, out uint length), "Lock(export)");
            try
            {
                var bytes = new byte[length];
                Marshal.Copy(data, bytes, 0, (int)length);
                return bytes;
            }
            finally { buffer.Unlock(); }
        }
        finally { MfHelpers.Release(buffer); }
    }

    /// <summary>Float to 16-bit, clipped, folded to at most <paramref name="outChannels"/>. Returns the byte count.</summary>
    private static int ToPcm16(float[] mix, int frames, int inChannels, int outChannels, byte[] destination)
    {
        int at = 0;
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < outChannels; c++)
            {
                float v = Math.Clamp(mix[f * inChannels + Math.Min(c, inChannels - 1)], -1f, 1f);
                short s = (short)(v * 32767f);
                destination[at++] = (byte)s;
                destination[at++] = (byte)(s >> 8);
            }
        }
        return at;
    }

    /// <summary>Under the records and replay folders: renders kept apart from the captures they come from.</summary>
    public const string RendersFolder = "Renders";

    /// <summary>A name in the Renders folder that does not overwrite anything: "clip (edited).mp4", then "(edited 2)"...</summary>
    public static string OutputPathFor(string source)
    {
        string folder = Path.GetDirectoryName(source)!;
        // A render of a render stays beside it rather than nesting another Renders folder.
        if (!Path.GetFileName(folder).Equals(RendersFolder, StringComparison.OrdinalIgnoreCase)) folder = Path.Combine(folder, RendersFolder);
        Directory.CreateDirectory(folder);
        string name = Path.GetFileNameWithoutExtension(source);
        for (int n = 1; ; n++)
        {
            string label = n == 1 ? Tr("{0} (edited)", name) : Tr("{0} (edited {1})", name, n);
            string path = Path.Combine(folder, label + ".mp4");
            if (!File.Exists(path)) return path;
        }
    }
}

/// <summary>
/// Small pictures along a clip for the editor's bar. Each one is taken at a keyframe, so it
/// costs a single decoded frame, on the CPU, away from the player's GPU decoder.
/// </summary>
internal static class ClipThumbnails
{
    public static void Generate(string path, ClipInfo info, int count, int height, Action<int, Bitmap> got, CancellationToken cancel)
    {
        height &= ~1;
        int width = Math.Max(2, (int)Math.Round(height * (double)info.Width / Math.Max(1, info.Height))) & ~1;

        MfHelpers.Check(Mf.MFCreateAttributes(out var attrs, 1), "MFCreateAttributes(thumbnails)");
        IMFSourceReader reader;
        try
        {
            // The advanced processor converts to RGB and scales down in one go.
            MfHelpers.SetU32(attrs, Mf.MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1);
            MfHelpers.Check(Mf.MFCreateSourceReaderFromURL(path, attrs, out reader), "MFCreateSourceReaderFromURL(thumbnails)");
        }
        finally { MfHelpers.Release(attrs); }
        try
        {
            reader.SetStreamSelection(Mf.ALL_STREAMS, false);
            reader.SetStreamSelection(Mf.FIRST_VIDEO_STREAM, true);
            MfHelpers.Check(Mf.MFCreateMediaType(out var type), "MFCreateMediaType(thumbnails)");
            try
            {
                MfHelpers.SetGuid(type, Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video);
                MfHelpers.SetGuid(type, Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_RGB32);
                MfHelpers.SetU64(type, Mf.MF_MT_FRAME_SIZE, MfHelpers.Pack((uint)width, (uint)height));
                MfHelpers.SetU32(type, Mf.MF_MT_DEFAULT_STRIDE, (uint)(width * 4));   // top-down rows
                MfHelpers.Check(reader.SetCurrentMediaType(Mf.FIRST_VIDEO_STREAM, IntPtr.Zero, type), "SetCurrentMediaType(thumbnails)");
            }
            finally { MfHelpers.Release(type); }

            for (int i = 0; i < count && !cancel.IsCancellationRequested; i++)
            {
                ClipInfo.Seek(reader, info.KeyframeAtOrBefore((long)((i + 0.5) * info.DurationHns / count)));
                IMFSample? sample = null;
                while (sample is null)
                {
                    MfHelpers.Check(reader.ReadSample(Mf.FIRST_VIDEO_STREAM, 0, out _, out uint flags, out _, out sample), "ReadSample(thumbnails)");
                    if (sample is null && ((Mf.SourceReaderFlags)flags).HasFlag(Mf.SourceReaderFlags.EndOfStream)) return;
                }
                try { got(i, ToBitmap(sample, width, height)); }
                finally { MfHelpers.Release(sample); }
            }
        }
        finally { MfHelpers.Release(reader); }
    }

    private static Bitmap ToBitmap(IMFSample sample, int width, int height)
    {
        MfHelpers.Check(sample.ConvertToContiguousBuffer(out var buffer), "ConvertToContiguousBuffer(thumbnails)");
        try
        {
            MfHelpers.Check(buffer.Lock(out IntPtr src, out _, out uint length), "Lock(thumbnails)");
            try
            {
                var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                var data = bmp.LockBits(new Rectangle(0, 0, width, height), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
                int rows = (int)Math.Min(height, length / (uint)(width * 4));
                var row = new byte[width * 4];
                for (int y = 0; y < rows; y++)
                {
                    Marshal.Copy(src + y * width * 4, row, 0, row.Length);
                    Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
                }
                bmp.UnlockBits(data);
                return bmp;
            }
            finally { buffer.Unlock(); }
        }
        finally { MfHelpers.Release(buffer); }
    }
}
