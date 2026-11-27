using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Assertions;

/// <summary>
/// Handles playback of PCM audio received as Base64-encoded strings.
/// Decoded chunks are queued and played gaplessly: pending samples are merged into one AudioClip and
/// scheduled on the DSP clock (AudioSource.PlayScheduled) back-to-back across two AudioSources, so
/// there is no frame-boundary gap between consecutive response deltas.
/// </summary>
public class PcmAudioPlayer : MonoBehaviour
{
    [SerializeField] private AudioSource audioSource;
    [SerializeField] private int sampleRate = 24000;

    // Decoded 24 kHz mono samples waiting to be scheduled.
    private readonly Queue<float[]> _clipQueue = new();
    private int _pendingSampleCount;

    private readonly AudioSource[] _sources = new AudioSource[2];
    private readonly double[] _sourceEndDsp = new double[2];
    private int _nextSourceIndex;
    private double _nextStartDsp;
    private double _scheduledEndDsp;

    // Small lead so the first scheduled clip is not started in the past (underrun or first chunk).
    private const double ScheduleLeadSec = 0.05;

    /// <summary>
    /// True while any source is playing, a scheduled clip has not finished on the DSP clock,
    /// or decoded chunks are waiting to be scheduled. Used by the microphone echo gate.
    /// </summary>
    public bool IsPlaying =>
        _clipQueue.Count > 0
        || AudioSettings.dspTime < _scheduledEndDsp
        || (_sources[0] != null && _sources[0].isPlaying)
        || (_sources[1] != null && _sources[1].isPlaying)
        || (audioSource != null && audioSource.isPlaying);

    #region Unity Lifecycle

    private void Awake()
    {
        EnsureSources();
    }

    private void Start()
    {
        Assert.IsNotNull(audioSource, "Audio source is required");
        EnsureSources();
    }

    private void Update()
    {
        if (_clipQueue.Count == 0 || !EnsureSources())
            return;

        double now = AudioSettings.dspTime;

        // Schedule onto a free source (one whose clip has finished on the DSP clock).
        for (int attempt = 0; attempt < _sources.Length && _clipQueue.Count > 0; attempt++)
        {
            int i = _nextSourceIndex;
            var src = _sources[i];
            if (now < _sourceEndDsp[i] || src.isPlaying)
                break; // the next source in rotation is still busy; keep strict ordering

            // Underrun (or first chunk): restart the timeline slightly in the future.
            if (_nextStartDsp < now + 0.01)
                _nextStartDsp = now + ScheduleLeadSec;

            var clip = BuildClipFromPending();
            if (clip == null)
                break;

            if (src.clip != null)
            {
                Destroy(src.clip);
                src.clip = null;
            }

            src.clip = clip;
            src.PlayScheduled(_nextStartDsp);

            double duration = (double)clip.samples / clip.frequency;
            _sourceEndDsp[i] = _nextStartDsp + duration;
            _nextStartDsp = _sourceEndDsp[i];
            _scheduledEndDsp = _nextStartDsp;
            _nextSourceIndex = 1 - i;
        }
    }

    private void OnDestroy()
    {
        StopImmediately();
    }

    #endregion

    #region Public Methods

    /// <summary>
    /// Converts Base64-encoded PCM audio into float samples
    /// and adds them to the playback queue.
    /// </summary>
    /// <param name="base64Audio">Base64-encoded PCM16 audio data.</param>
    public void EnqueueBase64Audio(string base64Audio)
    {
        // Decode Base64 string into raw bytes
        var bytes = System.Convert.FromBase64String(base64Audio);

        // Each PCM16 sample uses 2 bytes
        var sampleCount = bytes.Length / 2;
        if (sampleCount == 0) return;
        var samples = new float[sampleCount];

        for (var i = 0; i < sampleCount; i++)
        {
            var sample = (short)((bytes[i * 2 + 1] << 8) | bytes[i * 2]);
            samples[i] = sample / 32768f;
        }

        _clipQueue.Enqueue(samples);
        _pendingSampleCount += sampleCount;
    }

    /// <summary>
    /// Stops playback immediately and clears any queued audio.
    /// </summary>
    public void StopImmediately()
    {
        _clipQueue.Clear();
        _pendingSampleCount = 0;

        for (int i = 0; i < _sources.Length; i++)
        {
            var src = _sources[i];
            _sourceEndDsp[i] = 0;
            if (src == null) continue;
            src.Stop();
            if (src.clip != null)
            {
                Destroy(src.clip);
                src.clip = null;
            }
        }

        if (audioSource != null)
        {
            audioSource.Stop();
            if (audioSource.clip != null)
            {
                Destroy(audioSource.clip);
                audioSource.clip = null;
            }
        }

        _nextStartDsp = 0;
        _scheduledEndDsp = 0;
        _nextSourceIndex = 0;
    }

    #endregion

    #region Helpers

    private AudioClip BuildClipFromPending()
    {
        if (_pendingSampleCount <= 0)
        {
            _clipQueue.Clear();
            return null;
        }

        var merged = new float[_pendingSampleCount];
        int offset = 0;
        while (_clipQueue.Count > 0)
        {
            var chunk = _clipQueue.Dequeue();
            System.Array.Copy(chunk, 0, merged, offset, chunk.Length);
            offset += chunk.Length;
        }
        _pendingSampleCount = 0;

        var clip = AudioClip.Create("AIConversationalClip", merged.Length, 1, sampleRate, false);
        clip.SetData(merged, 0);
        return clip;
    }

    /// <summary>
    /// The serialized audioSource is source 0; a sibling AudioSource with the same settings is
    /// created on the same GameObject as source 1 for back-to-back scheduling.
    /// </summary>
    private bool EnsureSources()
    {
        if (audioSource == null)
            return false;

        if (_sources[0] != audioSource)
            _sources[0] = audioSource;

        if (_sources[1] == null)
        {
            var second = audioSource.gameObject.AddComponent<AudioSource>();
            CopySettings(audioSource, second);
            _sources[1] = second;
        }

        return true;
    }

    private static void CopySettings(AudioSource from, AudioSource to)
    {
        to.playOnAwake = false;
        to.loop = false;
        to.outputAudioMixerGroup = from.outputAudioMixerGroup;
        to.mute = from.mute;
        to.bypassEffects = from.bypassEffects;
        to.bypassListenerEffects = from.bypassListenerEffects;
        to.bypassReverbZones = from.bypassReverbZones;
        to.priority = from.priority;
        to.volume = from.volume;
        to.pitch = from.pitch;
        to.panStereo = from.panStereo;
        to.spatialBlend = from.spatialBlend;
        to.reverbZoneMix = from.reverbZoneMix;
        to.dopplerLevel = from.dopplerLevel;
        to.spread = from.spread;
        to.rolloffMode = from.rolloffMode;
        to.minDistance = from.minDistance;
        to.maxDistance = from.maxDistance;
        to.spatialize = from.spatialize;
    }

    #endregion
}
