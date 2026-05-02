using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using MeltySynth;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;

/// <summary>
/// Represents a music track that can be played by the <see cref="MidiDynamicPlayer"/>.
/// Tracks can define transitions to other tracks, optionally via bridge segments.
/// </summary>
public class MusicTrack
{
    /// <summary>The display name of this track.</summary>
    public string Name { get; }

    /// <summary>The parsed MIDI file data.</summary>
    public MidiFile MidiFile { get; }

    /// <summary>Whether this track loops when it reaches the end.</summary>
    public bool Loop { get; set; }

    /// <summary>
    /// Named transitions from this track to other tracks.
    /// The game sets these up at load time (e.g. "combat" → combatTrack).
    /// </summary>
    public Dictionary<string, MusicTrack> Transitions { get; } = new();

    /// <summary>
    /// Optional bridge MIDI files to play between this track and a target track.
    /// Key is the target track's <see cref="Name"/>.
    /// </summary>
    public Dictionary<string, MidiFile> Bridges { get; } = new();

    public MusicTrack(string name, MidiFile midiFile, bool loop = false)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        MidiFile = midiFile ?? throw new ArgumentNullException(nameof(midiFile));
        Loop = loop;
    }

    public override string ToString() => Name;
}

/// <summary>
/// Specifies how the <see cref="MidiDynamicPlayer"/> transitions between tracks.
/// </summary>
public enum TransitionType
{
    /// <summary>Hard cut — stop current track, start next immediately.</summary>
    Immediate,

    /// <summary>Crossfade — ramp current track down and next track up over a duration.</summary>
    Crossfade,

    /// <summary>Chain — wait for current track to end, then seamlessly start next on the same deck.</summary>
    Chain,

    /// <summary>Bridge — play a composed transition segment between the current and next track.</summary>
    Bridge,
}

/// <summary>
/// A dynamic MIDI music player that supports seamless track chaining, crossfading,
/// and bridge transitions. Uses a dual-synthesizer "deck" architecture where two
/// independent Synthesizer+Sequencer stacks can render simultaneously and mix their output.
/// </summary>
public class MidiDynamicPlayer : IDisposable
{
    static readonly int DefaultSampleRate = 44100;
    static readonly int BufferLengthSamples = DefaultSampleRate / 10; // ~100ms per buffer

    // Audio output
    DynamicSoundEffectInstance dynamicSound;
    byte[] outputBuffer;

    // Dual-deck architecture: two independent synth+sequencer stacks
    Synthesizer synthA;
    MidiFileSequencer seqA;
    Synthesizer synthB;
    MidiFileSequencer seqB;

    // Mixing state
    float gainA = 1.0f;
    float gainB = 0.0f;
    bool isCrossfading;
    float crossfadeRate; // gain change per second

    // Temp float buffers for mixing during crossfade
    float[] tempLeftA;
    float[] tempRightA;
    float[] tempLeftB;
    float[] tempRightB;

    // Track state
    MusicTrack currentTrack;
    Queue<(MidiFile file, MusicTrack track, bool loop)> chainQueue = new();

    // Pending transition request (set by game thread, consumed by Update)
    MusicTrack pendingTrack;
    TransitionType pendingType;
    float pendingCrossfadeDuration;
    bool hasPendingTransition;

    int sampleRate;
    int bufferNumber;
    Stopwatch stopwatch = Stopwatch.StartNew();

    /// <summary>Recent diagnostic log entries. Read from Game1 to display.</summary>
    public List<string> DiagLog { get; } = new();
    const int MaxLogEntries = 50;

    void Log(string msg)
    {
        var entry = $"[{stopwatch.ElapsedMilliseconds,6}ms buf#{bufferNumber}] {msg}";
        Console.Error.WriteLine(entry);
        lock (DiagLog)
        {
            DiagLog.Add(entry);
            while (DiagLog.Count > MaxLogEntries)
                DiagLog.RemoveAt(0);
        }
    }

    // Flag to signal that OnTrackEnded should be called from Update()
    // (we can't call it from the audio thread directly as the game might do work there)
    volatile bool trackEndedPending;
    MusicTrack trackEndedTrack;

    /// <summary>
    /// Called from <see cref="Update"/> when the active deck reaches the end of its sequence
    /// and the chain queue is empty. Use this to auto-queue the next track (e.g., random segment selection).
    /// </summary>
    public Action<MidiDynamicPlayer, MusicTrack> OnTrackEnded;

    /// <summary>
    /// Called from <see cref="Update"/> when the chain queue drops to <see cref="QueueLowThreshold"/> or below.
    /// Use this to pre-fill the queue before the current track finishes, ensuring gapless playback
    /// without needing <see cref="OnSelectNextTrack"/>.
    /// </summary>
    public Action<MidiDynamicPlayer, MusicTrack> OnQueueLow;

    /// <summary>
    /// The queue count at or below which <see cref="OnQueueLow"/> fires. Default is 1,
    /// meaning the callback fires when only the currently-playing track remains (nothing queued after it).
    /// </summary>
    public int QueueLowThreshold { get; set; } = 1;

    /// <summary>
    /// Called from the audio thread when the chain queue is empty and a track just ended.
    /// Must return the next <see cref="MusicTrack"/> to play immediately, or null to stop.
    /// This is called on the audio thread — keep it fast and simple (just pick a track).
    /// This is the last-resort fallback if the queue is empty; prefer <see cref="OnQueueLow"/> to pre-fill.
    /// </summary>
    public Func<MusicTrack, MusicTrack> OnSelectNextTrack;

    /// <summary>
    /// Initializes a new instance of the <see cref="MidiDynamicPlayer"/>.
    /// </summary>
    /// <param name="soundFont">The SoundFont to use. Shared between both decks.</param>
    /// <param name="sampleRate">Audio sample rate (default 44100).</param>
    public MidiDynamicPlayer(SoundFont soundFont, int sampleRate = 44100)
    {
        if (soundFont == null) throw new ArgumentNullException(nameof(soundFont));

        this.sampleRate = sampleRate;
        int bufferLength = sampleRate / 10;

        var settings = new SynthesizerSettings(sampleRate);
        synthA = new Synthesizer(soundFont, settings);
        seqA = new MidiFileSequencer(synthA);
        synthB = new Synthesizer(soundFont, settings);
        seqB = new MidiFileSequencer(synthB);

        dynamicSound = new DynamicSoundEffectInstance(sampleRate, AudioChannels.Stereo);
        outputBuffer = new byte[4 * bufferLength]; // stereo int16 = 4 bytes per sample frame

        tempLeftA = new float[bufferLength];
        tempRightA = new float[bufferLength];
        tempLeftB = new float[bufferLength];
        tempRightB = new float[bufferLength];

        dynamicSound.BufferNeeded += (s, e) => SubmitBuffer();
    }

    /// <summary>
    /// Creates a <see cref="MusicTrack"/> from a MIDI file path and registers it.
    /// </summary>
    public MusicTrack AddTrack(string name, string midiFilePath, bool loop = false)
    {
        var midiFile = new MidiFile(midiFilePath);
        return new MusicTrack(name, midiFile, loop);
    }

    /// <summary>
    /// Creates a <see cref="MusicTrack"/> from an existing <see cref="MidiFile"/>.
    /// </summary>
    public MusicTrack AddTrack(string name, MidiFile midiFile, bool loop = false)
    {
        return new MusicTrack(name, midiFile, loop);
    }

    /// <summary>
    /// Registers a bridge MIDI file to play when transitioning from one track to another.
    /// </summary>
    public void SetBridge(MusicTrack from, MusicTrack to, MidiFile bridgeFile)
    {
        from.Bridges[to.Name] = bridgeFile;
    }

    /// <summary>
    /// Registers a named transition from one track to another.
    /// The game can later call <see cref="TransitionTo(string, TransitionType, float)"/> with the tag.
    /// </summary>
    public void SetTransition(MusicTrack from, string tag, MusicTrack to)
    {
        from.Transitions[tag] = to;
    }

    /// <summary>
    /// Starts playing a track immediately from the beginning.
    /// </summary>
    public void Play(MusicTrack track)
    {
        Log($"Play({track.Name}) called");
        currentTrack = track;
        chainQueue.Clear();
        isCrossfading = false;
        gainA = 1.0f;
        gainB = 0.0f;
        hasPendingTransition = false;

        seqA.Play(track.MidiFile, track.Loop);
        seqA.ProcessSetupEvents();

        if (dynamicSound.State != SoundState.Playing)
        {
            SubmitBuffer();
            dynamicSound.Play();
        }
    }

    /// <summary>
    /// Stops all playback.
    /// </summary>
    public void Stop()
    {
        seqA.Stop();
        seqB.Stop();
        isCrossfading = false;
        chainQueue.Clear();
        hasPendingTransition = false;
        currentTrack = null;
        dynamicSound.Stop();
    }

    /// <summary>
    /// Requests a transition to the specified track. The transition is executed
    /// on the next <see cref="Update"/> call.
    /// </summary>
    /// <param name="track">The target track.</param>
    /// <param name="type">The transition type.</param>
    /// <param name="crossfadeDuration">Duration in seconds for crossfade transitions.</param>
    public void TransitionTo(MusicTrack track, TransitionType type = TransitionType.Crossfade, float crossfadeDuration = 1.0f)
    {
        pendingTrack = track;
        pendingType = type;
        pendingCrossfadeDuration = crossfadeDuration;
        hasPendingTransition = true;
    }

    /// <summary>
    /// Requests a transition using a named tag defined on the current track.
    /// </summary>
    public void TransitionTo(string tag, TransitionType type = TransitionType.Crossfade, float crossfadeDuration = 1.0f)
    {
        if (currentTrack == null) return;
        if (!currentTrack.Transitions.TryGetValue(tag, out var target)) return;
        TransitionTo(target, type, crossfadeDuration);
    }

    /// <summary>
    /// Queues a track to play after the current track (and any already queued tracks) finish.
    /// Uses gapless chaining on the same deck.
    /// </summary>
    public void QueueNext(MusicTrack track)
    {
        chainQueue.Enqueue((track.MidiFile, track, track.Loop));
    }

    /// <summary>
    /// Clears all queued tracks without affecting the currently playing track.
    /// </summary>
    public void ClearQueue()
    {
        chainQueue.Clear();
    }

    /// <summary>
    /// Called from the game's Update loop. Manages transition state, crossfade progress,
    /// and end-of-sequence detection.
    /// </summary>
    public void Update(GameTime gameTime)
    {
        float deltaTime = (float)gameTime.ElapsedGameTime.TotalSeconds;

        // Process any pending transition request
        if (hasPendingTransition)
        {
            hasPendingTransition = false;
            ExecuteTransition(pendingTrack, pendingType, pendingCrossfadeDuration);
        }

        // Update crossfade progress
        if (isCrossfading)
        {
            gainA = Math.Max(0f, gainA - crossfadeRate * deltaTime);
            gainB = Math.Min(1f, gainB + crossfadeRate * deltaTime);

            if (gainA <= 0f)
            {
                // Crossfade complete — swap decks
                (synthA, synthB) = (synthB, synthA);
                (seqA, seqB) = (seqB, seqA);
                gainA = 1.0f;
                gainB = 0.0f;
                isCrossfading = false;
                synthB.Reset();
            }
        }

        // Check for end-of-sequence on the active deck to trigger chain
        // (handled in SubmitBuffer for gapless; here we just fire the callback)
        if (trackEndedPending)
        {
            trackEndedPending = false;
            var endedTrack = trackEndedTrack;
            OnTrackEnded?.Invoke(this, endedTrack);
        }

        // Fire OnQueueLow if the queue needs refilling (while content is still playing)
        if (!isCrossfading && currentTrack != null && !seqA.EndOfContent
            && chainQueue.Count <= QueueLowThreshold)
        {
            OnQueueLow?.Invoke(this, currentTrack);
        }
    }

    void ExecuteTransition(MusicTrack target, TransitionType type, float crossfadeDuration)
    {
        switch (type)
        {
            case TransitionType.Immediate:
                chainQueue.Clear();
                isCrossfading = false;
                gainA = 1.0f;
                gainB = 0.0f;
                currentTrack = target;
                seqA.Play(target.MidiFile, target.Loop);
                seqA.ProcessSetupEvents();
                break;

            case TransitionType.Crossfade:
                if (crossfadeDuration <= 0f) crossfadeDuration = 0.01f;
                chainQueue.Clear();
                seqB.Play(target.MidiFile, target.Loop);
                seqB.ProcessSetupEvents();
                gainA = 1.0f;
                gainB = 0.0f;
                crossfadeRate = 1.0f / crossfadeDuration;
                isCrossfading = true;
                currentTrack = target;
                break;

            case TransitionType.Chain:
                chainQueue.Clear();
                chainQueue.Enqueue((target.MidiFile, target, target.Loop));
                // If the current track is looping, stop looping so it finishes
                if (seqA.MidiFile != null)
                {
                    seqA.Play(seqA.MidiFile, loop: false);
                }
                break;

            case TransitionType.Bridge:
                chainQueue.Clear();
                // Look for a bridge from current track to target
                if (currentTrack != null &&
                    currentTrack.Bridges.TryGetValue(target.Name, out var bridgeFile))
                {
                    // Queue: bridge (non-looping) → target
                    chainQueue.Enqueue((bridgeFile, currentTrack, false));
                    chainQueue.Enqueue((target.MidiFile, target, target.Loop));
                    // Stop looping the current track so it ends
                    if (seqA.MidiFile != null)
                    {
                        seqA.Play(seqA.MidiFile, loop: false);
                    }
                }
                else
                {
                    // No bridge found — fall back to crossfade
                    ExecuteTransition(target, TransitionType.Crossfade, crossfadeDuration);
                }
                break;
        }
    }

    void SubmitBuffer()
    {
        bufferNumber++;
        int sampleCount = outputBuffer.Length / 4; // stereo int16 frames
        var output = MemoryMarshal.Cast<byte, short>(outputBuffer);

        if (isCrossfading)
        {
            // Render both decks into temp float buffers, mix with current gains
            var leftA = tempLeftA.AsSpan(0, sampleCount);
            var rightA = tempRightA.AsSpan(0, sampleCount);
            var leftB = tempLeftB.AsSpan(0, sampleCount);
            var rightB = tempRightB.AsSpan(0, sampleCount);

            seqA.Render(leftA, rightA);
            seqB.Render(leftB, rightB);

            float gA = gainA;
            float gB = gainB;
            int pos = 0;
            for (int i = 0; i < sampleCount; i++)
            {
                float mixedLeft = leftA[i] * gA + leftB[i] * gB;
                float mixedRight = rightA[i] * gA + rightB[i] * gB;

                int sampleLeft = (int)(32768f * mixedLeft);
                if (sampleLeft < short.MinValue) sampleLeft = short.MinValue;
                else if (sampleLeft > short.MaxValue) sampleLeft = short.MaxValue;

                int sampleRight = (int)(32768f * mixedRight);
                if (sampleRight < short.MinValue) sampleRight = short.MinValue;
                else if (sampleRight > short.MaxValue) sampleRight = short.MaxValue;

                output[pos++] = (short)sampleLeft;
                output[pos++] = (short)sampleRight;
            }
        }
        else
        {
            // Render block-by-block so we can detect EndOfSequence mid-buffer
            // and chain to the next track without any gap
            var leftA = tempLeftA.AsSpan(0, sampleCount);
            var rightA = tempRightA.AsSpan(0, sampleCount);
            int wrote = 0;
            int blockSize = synthA.BlockSize; // typically 64 samples

            while (wrote < sampleCount)
            {
                // Before rendering: check if all musical content has been dispatched
                if (seqA.EndOfContent && currentTrack != null)
                {
                    Log($"EndOfContent=true at sample {wrote}/{sampleCount}, track={currentTrack.Name}, pos={seqA.Position.TotalSeconds:F3}s, queueCount={chainQueue.Count}, EndOfSeq={seqA.EndOfSequence}, pending={dynamicSound.PendingBufferCount}");

                    // If queue is empty, ask for a refill right now (same thread, safe to call)
                    if (chainQueue.Count == 0)
                    {
                        Log($"  Queue empty! Calling OnQueueLow synchronously...");
                        OnQueueLow?.Invoke(this, currentTrack);
                        Log($"  After OnQueueLow: queueCount={chainQueue.Count}");
                    }

                    if (chainQueue.Count > 0)
                    {
                        var (nextFile, nextTrack, nextLoop) = chainQueue.Dequeue();
                        Log($"  CHAIN → {nextTrack.Name} (remaining queue={chainQueue.Count})");
                        currentTrack = nextTrack;
                        seqA.PlayWithoutReset(nextFile, nextLoop);
                        seqA.ProcessSetupEvents();
                    }
                    else if (OnSelectNextTrack != null)
                    {
                        var next = OnSelectNextTrack(currentTrack);
                        if (next != null)
                        {
                            Log($"  OnSelectNextTrack → {next.Name}");
                            currentTrack = next;
                            seqA.PlayWithoutReset(next.MidiFile, next.Loop);
                            seqA.ProcessSetupEvents();
                        }
                        else if (!trackEndedPending)
                        {
                            Log($"  OnSelectNextTrack returned null — track ended");
                            trackEndedTrack = currentTrack;
                            trackEndedPending = true;
                        }
                    }
                    else if (!trackEndedPending)
                    {
                        Log($"  No queue, no fallback — SILENCE will follow!");
                        trackEndedTrack = currentTrack;
                        trackEndedPending = true;
                    }
                }

                int remaining = sampleCount - wrote;
                int chunkSize = Math.Min(remaining, blockSize);
                seqA.Render(leftA.Slice(wrote, chunkSize), rightA.Slice(wrote, chunkSize));
                wrote += chunkSize;
            }

            // Detect silence in the rendered buffer
            int silentSamples = 0;
            int firstSilentAt = -1;
            for (int i = sampleCount - 1; i >= 0; i--)
            {
                if (Math.Abs(leftA[i]) < 0.0001f && Math.Abs(rightA[i]) < 0.0001f)
                {
                    silentSamples++;
                    firstSilentAt = i;
                }
                else break;
            }
            if (silentSamples > 64) // more than 1 block of trailing silence
            {
                Log($"SILENCE: {silentSamples} trailing silent samples ({silentSamples * 1000.0 / sampleRate:F1}ms) starting at sample {firstSilentAt}, track={currentTrack?.Name}");
            }

            // Convert float → int16 interleaved
            int pos = 0;
            for (int i = 0; i < sampleCount; i++)
            {
                int sL = (int)(32768f * leftA[i]);
                if (sL < short.MinValue) sL = short.MinValue;
                else if (sL > short.MaxValue) sL = short.MaxValue;

                int sR = (int)(32768f * rightA[i]);
                if (sR < short.MinValue) sR = short.MinValue;
                else if (sR > short.MaxValue) sR = short.MaxValue;

                output[pos++] = (short)sL;
                output[pos++] = (short)sR;
            }
        }

        dynamicSound.SubmitBuffer(outputBuffer, 0, outputBuffer.Length);
    }

    /// <summary>The currently active track (or the track being transitioned to).</summary>
    public MusicTrack CurrentTrack => currentTrack;

    /// <summary>Whether audio is currently playing.</summary>
    public bool IsPlaying => dynamicSound.State == SoundState.Playing;

    /// <summary>Whether a crossfade is currently in progress.</summary>
    public bool IsCrossfading => isCrossfading;

    /// <summary>Number of tracks currently waiting in the chain queue.</summary>
    public int QueueCount => chainQueue.Count;

    /// <summary>Current playback position within the active track.</summary>
    public TimeSpan Position => seqA.Position;

    /// <summary>Length of the currently playing MIDI file.</summary>
    public TimeSpan TrackLength => seqA.MidiFile?.Length ?? TimeSpan.Zero;

    /// <summary>Returns the names of tracks currently in the chain queue.</summary>
    public IReadOnlyList<string> QueuedTrackNames
    {
        get
        {
            var names = new List<string>();
            foreach (var (_, track, _) in chainQueue)
                names.Add(track.Name);
            return names;
        }
    }

    public void Dispose()
    {
        if (dynamicSound != null)
        {
            dynamicSound.Dispose();
            dynamicSound = null;
        }
    }
}