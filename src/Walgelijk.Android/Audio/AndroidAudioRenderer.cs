using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Android.Media;
using AndroidAudioTrack = global::Android.Media.AudioTrack;

namespace Walgelijk.Android;

/// <summary>
/// Pure-C# stereo software mixer streaming to Android's <see cref="AudioTrack"/> (44.1 kHz PCM float).
/// Supports <see cref="FixedAudioData"/>, <see cref="StreamAudioData"/> (e.g. NVorbis OGG),
/// real-time pitch shifting (including active PlayOnce voices for slow-motion), and 2D spatial attenuation.
/// Uses pooled voices so rapid <see cref="PlayOnce"/> SFX allocate zero bytes per shot.
/// </summary>
public sealed class AndroidAudioRenderer : AudioRenderer
{
    private const int OutputSampleRate = 44100;
    private const int OutputChannels = 2;
    private const int MixFrames = 1024;
    private const int MaxVoices = 64;

    private readonly object sync = new();
    private readonly Dictionary<Sound, Voice> persistentVoices = new();
    private readonly List<Voice> temporaryVoices = new(MaxVoices);
    private readonly Stack<Voice> voicePool = new(MaxVoices);
    private readonly List<Sound> scratchRemoveSounds = new(16);
    private readonly Dictionary<FixedAudioData, float[]> fixedCache = new();
    private readonly ManualResetEventSlim outputActiveEvent = new(true);

    private AndroidAudioTrack? outputTrack;
    private Thread? mixerThread;
    private volatile bool running;
    private volatile bool outputSuspended;

    private float masterVolume = 1f;
    private float focusGain = 1f;
    private bool muted;
    private Vector3 listenerPosition;
    private (Vector3 Forward, Vector3 Up) listenerOrientation = (new Vector3(0, 0, -1), Vector3.UnitY);
    private AudioDistanceModel distanceModel = AudioDistanceModel.InverseSquare;

    public AndroidAudioRenderer()
    {
        StartOutput();
    }

    private void StartOutput()
    {
        try
        {
            int minBytes = AndroidAudioTrack.GetMinBufferSize(OutputSampleRate, ChannelOut.Stereo, Encoding.PcmFloat);
            int bufBytes = Math.Max(minBytes, MixFrames * OutputChannels * sizeof(float) * 2);

            var attrs = new AudioAttributes.Builder()!
                .SetUsage(AudioUsageKind.Game)!
                .SetContentType(AudioContentType.Sonification)!
                .Build()!;

            var format = new AudioFormat.Builder()!
                .SetSampleRate(OutputSampleRate)!
                .SetChannelMask(ChannelOut.Stereo)!
                .SetEncoding(Encoding.PcmFloat)!
                .Build()!;

            outputTrack = new AndroidAudioTrack.Builder()
                .SetAudioAttributes(attrs)
                .SetAudioFormat(format)
                .SetBufferSizeInBytes(bufBytes)
                .SetTransferMode(AudioTrackMode.Stream)
                .Build();

            outputTrack.Play();
            running = true;
            outputSuspended = false;
            outputActiveEvent.Set();

            mixerThread = new Thread(MixerLoop)
            {
                Name = "Walgelijk.Android.AudioMixer",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            mixerThread.Start();
        }
        catch (Exception ex)
        {
            Logger.Error($"AndroidAudioRenderer failed to start AudioTrack: {ex}", nameof(AndroidAudioRenderer));
            outputTrack?.Dispose();
            outputTrack = null;
            running = false;
        }
    }

    /// <summary>
    /// Suspends hardware <see cref="AudioTrack"/> output when the activity is backgrounded or loses audio focus.
    /// Prevents background CPU burn and audio glitches.
    /// </summary>
    public void SuspendOutput()
    {
        outputSuspended = true;
        outputActiveEvent.Reset();
        var track = outputTrack;
        if (track != null)
        {
            try
            {
                if (track.PlayState == PlayState.Playing)
                {
                    track.Pause();
                    track.Flush();
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Resumes hardware <see cref="AudioTrack"/> output when the activity returns to the foreground or regains audio focus.
    /// </summary>
    public void ResumeOutput()
    {
        outputSuspended = false;
        var track = outputTrack;
        if (track != null)
        {
            try
            {
                if (track.PlayState != PlayState.Playing)
                    track.Play();
            }
            catch { }
        }
        outputActiveEvent.Set();
    }

    /// <summary>
    /// Sets transient audio focus ducking multiplier (e.g. 0.25f while ducked, 1.0f normally).
    /// </summary>
    public void SetFocusGain(float gain)
    {
        focusGain = Math.Clamp(gain, 0f, 1f);
    }

    private void MixerLoop()
    {
        float[] mixBuf = new float[MixFrames * OutputChannels];

        while (running)
        {
            if (outputSuspended)
            {
                outputActiveEvent.Wait(250);
                continue;
            }

            Array.Clear(mixBuf, 0, mixBuf.Length);

            float effectiveMaster = muted ? 0f : masterVolume * focusGain;

            lock (sync)
            {
                if (effectiveMaster > 0.0001f)
                {
                    foreach (var v in persistentVoices.Values)
                        MixVoice(v, mixBuf, MixFrames);

                    for (int i = temporaryVoices.Count - 1; i >= 0; i--)
                    {
                        var v = temporaryVoices[i];
                        MixVoice(v, mixBuf, MixFrames);
                        if (v.Finished)
                        {
                            temporaryVoices.RemoveAt(i);
                            ReturnVoiceToPoolLocked(v);
                        }
                    }
                }
            }

            // Apply master volume & soft clip
            for (int i = 0; i < mixBuf.Length; i++)
                mixBuf[i] = Math.Clamp(mixBuf[i] * effectiveMaster, -1f, 1f);

            var track = outputTrack;
            if (track == null || !running) break;
            if (outputSuspended) continue;

            try
            {
                int written = track.Write(mixBuf, 0, mixBuf.Length, WriteMode.Blocking);
                if (written < 0)
                    Thread.Sleep(10);
            }
            catch
            {
                Thread.Sleep(16);
            }
        }
    }

    private void MixVoice(Voice v, float[] mixBuf, int frames)
    {
        if (v.Paused || v.Finished || v.Sound == null) return;

        var track = v.TrackOverride ?? v.Sound.Track;
        if (track != null && track.Muted) return;

        float trackVol = track?.Volume ?? 1f;
        float trackPitch = track?.Pitch ?? 1f;

        float gain = v.Volume * v.Sound.Volume * trackVol;
        if (gain <= 0.0001f)
        {
            AdvanceSilentVoice(v, frames, v.Pitch * v.Sound.Pitch * trackPitch);
            return;
        }

        // 2D spatial attenuation & stereo pan
        float pan = 0f;
        if (v.HasPosition && v.Sound.SpatialParams.HasValue)
        {
            var sp = v.Sound.SpatialParams.Value;
            Vector3 delta = (v.WorldPosition - listenerPosition) * SpatialMultiplier;
            float dist = delta.Length();
            float atten = ComputeAttenuation(dist, sp);
            gain *= atten;
            if (sp.ReferenceDistance > 0.001f)
                pan = Math.Clamp(delta.X / (sp.ReferenceDistance * 4f), -0.85f, 0.85f);
        }

        float gainL = gain * MathF.Sqrt(0.5f * (1f - pan));
        float gainR = gain * MathF.Sqrt(0.5f * (1f + pan));

        float effectivePitch = Math.Clamp(v.Pitch * v.Sound.Pitch * trackPitch, 0.05f, 8f);
        double rateStep = effectivePitch * (v.SampleRate / (double)OutputSampleRate);

        if (v.FixedSamples != null)
        {
            MixFixedVoice(v, mixBuf, frames, rateStep, gainL, gainR);
        }
        else if (v.Stream != null)
        {
            MixStreamVoice(v, mixBuf, frames, rateStep, gainL, gainR);
        }
    }

    private static void AdvanceSilentVoice(Voice v, int frames, float pitch)
    {
        double step = Math.Clamp(pitch, 0.05f, 8f) * (v.SampleRate / (double)OutputSampleRate);
        if (v.FixedSamples != null)
        {
            int totalFrames = v.FixedSamples.Length / Math.Max(1, v.Channels);
            v.FramePosition += step * frames;
            if (v.FramePosition >= totalFrames)
            {
                if (v.Looping) v.FramePosition %= Math.Max(1, totalFrames);
                else { v.Finished = true; if (v.Sound != null) v.Sound.State = SoundState.Stopped; }
            }
        }
    }

    private static void MixFixedVoice(Voice v, float[] mixBuf, int frames, double rateStep, float gainL, float gainR)
    {
        float[] src = v.FixedSamples!;
        int ch = Math.Max(1, v.Channels);
        int totalFrames = src.Length / ch;
        if (totalFrames <= 0)
        {
            v.Finished = true;
            return;
        }

        bool recordRecent = !v.IsTemporary;
        double pos = v.FramePosition;
        for (int i = 0; i < frames; i++)
        {
            int idx0 = (int)pos;
            if (idx0 >= totalFrames)
            {
                if (v.Looping)
                {
                    pos %= totalFrames;
                    idx0 = (int)pos;
                }
                else
                {
                    v.Finished = true;
                    if (!v.IsTemporary && v.Sound != null) v.Sound.State = SoundState.Stopped;
                    break;
                }
            }

            int idx1 = idx0 + 1;
            if (idx1 >= totalFrames)
                idx1 = v.Looping ? 0 : totalFrames - 1;

            float frac = (float)(pos - idx0);
            float sL, sR;
            if (ch == 1)
            {
                sL = sR = src[idx0] + (src[idx1] - src[idx0]) * frac;
            }
            else
            {
                int b0 = idx0 * ch;
                int b1 = idx1 * ch;
                sL = src[b0] + (src[b1] - src[b0]) * frac;
                sR = src[b0 + 1] + (src[b1 + 1] - src[b0 + 1]) * frac;
            }

            mixBuf[i * 2] += sL * gainL;
            mixBuf[i * 2 + 1] += sR * gainR;
            if (recordRecent)
                v.RecordRecentSample((sL + sR) * 0.5f);

            pos += rateStep;
        }
        v.FramePosition = pos;
    }

    private static void MixStreamVoice(Voice v, float[] mixBuf, int frames, double rateStep, float gainL, float gainR)
    {
        var stream = v.Stream!;
        float[] scratch = v.EnsureStreamScratch();
        int ch = Math.Max(1, v.Channels);
        bool recordRecent = !v.IsTemporary;

        for (int i = 0; i < frames; i++)
        {
            while (v.StreamCursor >= v.StreamBufferFrames)
            {
                v.StreamCursor -= v.StreamBufferFrames;
                int readSamples = stream.ReadSamples(scratch);
                if (readSamples <= 0)
                {
                    if (v.Looping)
                    {
                        stream.Position = 0;
                        readSamples = stream.ReadSamples(scratch);
                    }
                    if (readSamples <= 0)
                    {
                        v.Finished = true;
                        v.StreamBufferFrames = 0;
                        if (!v.IsTemporary && v.Sound != null) v.Sound.State = SoundState.Stopped;
                        return;
                    }
                }
                v.StreamBufferFrames = readSamples / ch;
                v.StreamTotalFramesRead += v.StreamBufferFrames;
            }

            int idx = (int)v.StreamCursor;
            float sL, sR;
            if (ch == 1)
            {
                sL = sR = scratch[idx];
            }
            else
            {
                sL = scratch[idx * ch];
                sR = scratch[idx * ch + 1];
            }

            mixBuf[i * 2] += sL * gainL;
            mixBuf[i * 2 + 1] += sR * gainR;
            if (recordRecent)
                v.RecordRecentSample((sL + sR) * 0.5f);

            v.StreamCursor += rateStep;
        }
    }

    private float ComputeAttenuation(float dist, SpatialParams sp)
    {
        float refDist = MathF.Max(0.001f, sp.ReferenceDistance);
        float maxDist = MathF.Max(refDist, sp.MaxDistance);
        float d = Math.Clamp(dist, refDist, maxDist);

        if (distanceModel == AudioDistanceModel.Linear)
        {
            float denom = MathF.Max(0.001f, maxDist - refDist);
            return Math.Clamp(1f - sp.RolloffFactor * (d - refDist) / denom, 0f, 1f);
        }

        return refDist / (refDist + sp.RolloffFactor * (d - refDist));
    }

    private float[]? GetFixedSamples(FixedAudioData fixedData)
    {
        if (fixedCache.TryGetValue(fixedData, out var cached))
            return cached;

        var mem = fixedData.GetData();
        if (!mem.HasValue || mem.Value.Length == 0)
            return null;

        float[] copy = mem.Value.ToArray();
        fixedCache[fixedData] = copy;
        if (fixedData.DisposeLocalCopyAfterUpload)
            fixedData.DisposeLocalCopy();
        return copy;
    }

    private Voice RentVoiceLocked()
    {
        return voicePool.Count > 0 ? voicePool.Pop() : new Voice();
    }

    private void ReturnVoiceToPoolLocked(Voice v)
    {
        v.Clear();
        if (voicePool.Count < MaxVoices)
            voicePool.Push(v);
    }

    private Voice? CreateVoiceLocked(Sound sound, float volume, float pitch, AudioTrack? trackOverride, bool temporary, Vector3? worldPos)
    {
        if (sound?.Data == null) return null;

        if (sound.Data is FixedAudioData fixedData)
        {
            var samples = GetFixedSamples(fixedData);
            if (samples == null) return null;
            var v = RentVoiceLocked();
            v.InitFixed(sound, samples, fixedData.SampleRate, fixedData.ChannelCount, volume, pitch, trackOverride, temporary, worldPos);
            return v;
        }

        if (sound.Data is StreamAudioData streamData)
        {
            var stream = streamData.InputSourceFactory();
            var v = RentVoiceLocked();
            v.InitStream(sound, stream, streamData.SampleRate, streamData.ChannelCount, volume, pitch, trackOverride, temporary, worldPos);
            return v;
        }

        return null;
    }

    public override float Volume
    {
        get => masterVolume;
        set => masterVolume = Math.Clamp(value, 0f, 4f);
    }

    public override bool Muted
    {
        get => muted;
        set => muted = value;
    }

    public override Vector3 ListenerPosition
    {
        get => listenerPosition;
        set => listenerPosition = value;
    }

    public override (Vector3 Forward, Vector3 Up) ListenerOrientation
    {
        get => listenerOrientation;
        set => listenerOrientation = value;
    }

    public override AudioDistanceModel DistanceModel
    {
        get => distanceModel;
        set => distanceModel = value;
    }

    public override void SetAudioDevice(string device) { }
    public override string GetCurrentAudioDevice() => "Android AudioTrack";
    public override IEnumerable<string> EnumerateAvailableAudioDevices() => ["Android AudioTrack"];

    public override bool IsPlaying(Sound sound)
    {
        if (sound == null) return false;
        lock (sync)
            return persistentVoices.TryGetValue(sound, out var v) && !v.Paused && !v.Finished;
    }

    public override void Play(Sound sound, float volume = 1f)
    {
        PlayInternal(sound, volume, null);
    }

    public override void Play(Sound sound, Vector3 worldPosition, float volume = 1f)
    {
        PlayInternal(sound, volume, worldPosition);
    }

    private void PlayInternal(Sound sound, float volume, Vector3? worldPos)
    {
        if (sound == null) return;
        lock (sync)
        {
            if (persistentVoices.TryGetValue(sound, out var existing))
            {
                existing.Volume = volume;
                if (worldPos.HasValue)
                {
                    existing.WorldPosition = worldPos.Value;
                    existing.HasPosition = true;
                }
                if (existing.Finished)
                {
                    existing.ResetPosition();
                    existing.Finished = false;
                }
                existing.Paused = false;
                sound.State = SoundState.Playing;
                return;
            }

            var v = CreateVoiceLocked(sound, volume, 1f, null, temporary: false, worldPos);
            if (v == null) return;
            persistentVoices[sound] = v;
            sound.State = SoundState.Playing;
        }
    }

    public override void PlayOnce(Sound sound, float volume = 1f, float pitch = 1f, AudioTrack? track = null)
    {
        PlayOnceInternal(sound, null, volume, pitch, track);
    }

    public override void PlayOnce(Sound sound, Vector3 worldPosition, float volume = 1f, float pitch = 1f, AudioTrack? track = null)
    {
        PlayOnceInternal(sound, worldPosition, volume, pitch, track);
    }

    private void PlayOnceInternal(Sound sound, Vector3? worldPos, float volume, float pitch, AudioTrack? track)
    {
        if (sound == null) return;
        lock (sync)
        {
            if (temporaryVoices.Count >= MaxVoices)
            {
                var oldest = temporaryVoices[0];
                temporaryVoices.RemoveAt(0);
                ReturnVoiceToPoolLocked(oldest);
            }
            var v = CreateVoiceLocked(sound, volume, pitch, track, temporary: true, worldPos);
            if (v != null)
                temporaryVoices.Add(v);
        }
    }

    public override int GetCurrentSamples(Sound sound, Span<float> arr)
    {
        if (sound == null) return 0;
        lock (sync)
        {
            if (!persistentVoices.TryGetValue(sound, out var v))
                return 0;
            return v.CopyRecentSamples(arr);
        }
    }

    public override void SetPosition(Sound sound, Vector3 worldPosition)
    {
        if (sound == null) return;
        lock (sync)
        {
            if (persistentVoices.TryGetValue(sound, out var v))
            {
                v.WorldPosition = worldPosition;
                v.HasPosition = true;
            }
        }
    }

    public override void Stop(Sound sound)
    {
        if (sound == null) return;
        lock (sync)
        {
            if (persistentVoices.Remove(sound, out var v))
                ReturnVoiceToPoolLocked(v);
            sound.State = SoundState.Stopped;
        }
    }

    public override void Pause(Sound sound)
    {
        if (sound == null) return;
        lock (sync)
        {
            if (persistentVoices.TryGetValue(sound, out var v))
            {
                v.Paused = true;
                sound.State = SoundState.Paused;
            }
        }
    }

    public override void PauseAll()
    {
        lock (sync)
        {
            foreach (var v in persistentVoices.Values) { v.Paused = true; if (v.Sound != null) v.Sound.State = SoundState.Paused; }
            for (int i = 0; i < temporaryVoices.Count; i++) temporaryVoices[i].Paused = true;
        }
    }

    public override void PauseAll(AudioTrack track)
    {
        lock (sync)
        {
            foreach (var v in persistentVoices.Values)
                if ((v.TrackOverride ?? v.Sound?.Track) == track) { v.Paused = true; if (v.Sound != null) v.Sound.State = SoundState.Paused; }
            for (int i = 0; i < temporaryVoices.Count; i++)
                if ((temporaryVoices[i].TrackOverride ?? temporaryVoices[i].Sound?.Track) == track) temporaryVoices[i].Paused = true;
        }
    }

    public override void ResumeAll()
    {
        lock (sync)
        {
            foreach (var v in persistentVoices.Values)
                if (!v.Finished) { v.Paused = false; if (v.Sound != null) v.Sound.State = SoundState.Playing; }
            for (int i = 0; i < temporaryVoices.Count; i++)
                temporaryVoices[i].Paused = false;
        }
    }

    public override void ResumeAll(AudioTrack track)
    {
        lock (sync)
        {
            foreach (var v in persistentVoices.Values)
                if ((v.TrackOverride ?? v.Sound?.Track) == track && !v.Finished) { v.Paused = false; if (v.Sound != null) v.Sound.State = SoundState.Playing; }
            for (int i = 0; i < temporaryVoices.Count; i++)
                if ((temporaryVoices[i].TrackOverride ?? temporaryVoices[i].Sound?.Track) == track) temporaryVoices[i].Paused = false;
        }
    }

    public override void StopAll()
    {
        lock (sync)
        {
            foreach (var v in persistentVoices.Values)
            {
                if (v.Sound != null) v.Sound.State = SoundState.Stopped;
                ReturnVoiceToPoolLocked(v);
            }
            persistentVoices.Clear();
            for (int i = 0; i < temporaryVoices.Count; i++)
                ReturnVoiceToPoolLocked(temporaryVoices[i]);
            temporaryVoices.Clear();
        }
    }

    public override void StopAll(AudioTrack track)
    {
        lock (sync)
        {
            scratchRemoveSounds.Clear();
            foreach (var kv in persistentVoices)
            {
                if ((kv.Value.TrackOverride ?? kv.Key.Track) == track)
                {
                    kv.Key.State = SoundState.Stopped;
                    ReturnVoiceToPoolLocked(kv.Value);
                    scratchRemoveSounds.Add(kv.Key);
                }
            }
            for (int i = 0; i < scratchRemoveSounds.Count; i++)
                persistentVoices.Remove(scratchRemoveSounds[i]);
            scratchRemoveSounds.Clear();

            for (int i = temporaryVoices.Count - 1; i >= 0; i--)
            {
                var v = temporaryVoices[i];
                if ((v.TrackOverride ?? v.Sound?.Track) == track)
                {
                    temporaryVoices.RemoveAt(i);
                    ReturnVoiceToPoolLocked(v);
                }
            }
        }
    }

    public override void SetTime(Sound sound, float seconds)
    {
        if (sound == null) return;
        lock (sync)
        {
            if (!persistentVoices.TryGetValue(sound, out var v)) return;
            seconds = MathF.Max(0f, seconds);
            if (v.FixedSamples != null)
            {
                v.FramePosition = seconds * v.SampleRate;
            }
            else if (v.Stream != null)
            {
                v.Stream.TimePosition = TimeSpan.FromSeconds(seconds);
                v.StreamBufferFrames = 0;
                v.StreamCursor = 0;
            }
        }
    }

    public override float GetTime(Sound sound)
    {
        if (sound == null) return 0f;
        lock (sync)
        {
            if (!persistentVoices.TryGetValue(sound, out var v)) return 0f;
            if (v.FixedSamples != null)
                return (float)(v.FramePosition / Math.Max(1, v.SampleRate));
            if (v.Stream != null)
                return (float)v.Stream.TimePosition.TotalSeconds;
            return 0f;
        }
    }

    public override void Process(float dt) { }
    public override void UpdateTracks() { }

    public override void DisposeOf(AudioData audioData)
    {
        if (audioData is FixedAudioData fd)
        {
            lock (sync)
                fixedCache.Remove(fd);
        }
    }

    public override void DisposeOf(Sound sound)
    {
        Stop(sound);
    }

    public override void Release()
    {
        running = false;
        outputSuspended = false;
        outputActiveEvent.Set();
        try { mixerThread?.Join(500); } catch { }
        StopAll();
        try
        {
            outputTrack?.Stop();
            outputTrack?.Release();
            outputTrack?.Dispose();
        }
        catch { }
        outputTrack = null;
        outputActiveEvent.Dispose();
    }

    private sealed class Voice
    {
        public Sound? Sound;
        public float[]? FixedSamples;
        public IAudioStream? Stream;
        private float[]? streamScratch;
        public int StreamBufferFrames;
        public double StreamCursor;
        public long StreamTotalFramesRead;

        public int SampleRate;
        public int Channels;
        public bool IsTemporary;
        public AudioTrack? TrackOverride;

        public float Volume;
        public float Pitch;
        public bool Looping => !IsTemporary && Sound != null && Sound.Looping;
        public bool Paused;
        public bool Finished;
        public double FramePosition;

        public bool HasPosition;
        public Vector3 WorldPosition;

        private float[]? recentSamples;
        private int recentWriteIndex;

        public float[] EnsureStreamScratch() => streamScratch ??= new float[2048];

        public void InitFixed(Sound sound, float[] samples, int sampleRate, int channels, float volume, float pitch, AudioTrack? trackOverride, bool temporary, Vector3? pos)
        {
            Sound = sound;
            FixedSamples = samples;
            Stream = null;
            SampleRate = sampleRate;
            Channels = channels;
            Volume = volume;
            Pitch = pitch;
            TrackOverride = trackOverride;
            IsTemporary = temporary;
            Paused = false;
            Finished = false;
            FramePosition = 0;
            StreamBufferFrames = 0;
            StreamCursor = 0;
            StreamTotalFramesRead = 0;
            HasPosition = pos.HasValue;
            WorldPosition = pos ?? default;
            recentWriteIndex = 0;
            if (!temporary && recentSamples == null)
                recentSamples = new float[1024];
        }

        public void InitStream(Sound sound, IAudioStream stream, int sampleRate, int channels, float volume, float pitch, AudioTrack? trackOverride, bool temporary, Vector3? pos)
        {
            Sound = sound;
            FixedSamples = null;
            Stream = stream;
            SampleRate = sampleRate;
            Channels = channels;
            Volume = volume;
            Pitch = pitch;
            TrackOverride = trackOverride;
            IsTemporary = temporary;
            Paused = false;
            Finished = false;
            FramePosition = 0;
            StreamBufferFrames = 0;
            StreamCursor = 0;
            StreamTotalFramesRead = 0;
            HasPosition = pos.HasValue;
            WorldPosition = pos ?? default;
            recentWriteIndex = 0;
            if (!temporary && recentSamples == null)
                recentSamples = new float[1024];
        }

        public void Clear()
        {
            DisposeStream();
            Sound = null;
            FixedSamples = null;
            TrackOverride = null;
            Finished = true;
            Paused = false;
            HasPosition = false;
        }

        public void ResetPosition()
        {
            FramePosition = 0;
            if (Stream != null)
            {
                Stream.Position = 0;
                StreamBufferFrames = 0;
                StreamCursor = 0;
            }
        }

        public void RecordRecentSample(float sample)
        {
            if (recentSamples == null) return;
            recentSamples[recentWriteIndex] = sample;
            recentWriteIndex = (recentWriteIndex + 1) % recentSamples.Length;
        }

        public int CopyRecentSamples(Span<float> dest)
        {
            if (recentSamples == null) return 0;
            int count = Math.Min(dest.Length, recentSamples.Length);
            int start = (recentWriteIndex - count + recentSamples.Length) % recentSamples.Length;
            for (int i = 0; i < count; i++)
                dest[i] = recentSamples[(start + i) % recentSamples.Length];
            return count;
        }

        public void DisposeStream()
        {
            if (Stream is IDisposable disp)
            {
                try { disp.Dispose(); } catch { }
            }
            Stream = null;
        }
    }
}
